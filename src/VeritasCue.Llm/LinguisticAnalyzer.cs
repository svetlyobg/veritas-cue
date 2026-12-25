using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;

namespace VeritasCue.Llm;

/// <summary>
/// Orchestrates Stage 6 linguistic analysis: Pass A (per-window cues), Pass B (factual claims),
/// and Pass C (contradictions), with Ollama health-check + lexicon fallback (SPEC §5 &amp; §6.7).
/// </summary>
public sealed class LinguisticAnalyzer : ILinguisticAnalyzer
{
    public const string InvalidJsonRetryPrompt =
        "Your previous reply was not valid JSON for the schema. Return only JSON.";

    public const int ContradictionBlockSize = 150;
    public const int ContradictionBlockOverlap = 50;

    private readonly ILlmClient _client;
    private readonly PromptLibrary _promptLibrary;
    private readonly LlmOptions _options;
    private readonly Action<string>? _warnLog;

    public ValidatorDropStats LastDropStats { get; private set; } = new();

    public LinguisticAnalyzer(
        ILlmClient client,
        PromptLibrary promptLibrary,
        IOptions<LlmOptions> options,
        Action<string>? warnLog = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _promptLibrary = promptLibrary ?? throw new ArgumentNullException(nameof(promptLibrary));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _warnLog = warnLog;
    }

    public async Task<LinguisticAnalysis> AnalyzeAsync(
        Transcript transcript,
        AnalysisSettings settings,
        DiarizationResult? diarization = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(settings);

        string provider = settings.Llm?.Provider ?? _options.Provider;
        string model = settings.Llm?.Model ?? _options.Model;
        IReadOnlyList<TimeRange>? manualSubjectRanges = settings.SubjectRanges is { Count: > 0 }
            ? settings.SubjectRanges
            : null;
        string? subjectSpeaker = manualSubjectRanges is not null
            ? null
            : ResolveSubjectSpeaker(settings, diarization);
        IReadOnlyList<string> speakerList = ResolveSpeakerList(transcript, diarization, subjectSpeaker);

        if (!settings.EnableLlm || transcript.Segments.Count == 0)
        {
            progress?.Report(1.0);
            return new LinguisticAnalysis(
                SchemaVersion: VeritasJson.SchemaVersion,
                Provider: provider,
                Model: model,
                Completed: false,
                Quality: [],
                Claims: [],
                Cues: []);
        }

        // Pre-flight Ollama health check (SPEC §6.7)
        if (_client is OllamaClient ollamaClient)
        {
            OllamaHealthStatus health = await ollamaClient.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
            if (!health.IsReachable || !health.ModelAvailable)
            {
                _warnLog?.Invoke(health.Message);
                IReadOnlyList<Cue> fallbackCues = LexiconPrefilter.DetectFallbackCues(transcript, subjectSpeaker);
                if (manualSubjectRanges is not null)
                {
                    fallbackCues = fallbackCues
                        .Where(c => BaselineService.IsInRanges(0.5 * (c.StartSec + c.EndSec), manualSubjectRanges))
                        .ToList();
                }

                progress?.Report(1.0);
                return new LinguisticAnalysis(
                    SchemaVersion: VeritasJson.SchemaVersion,
                    Provider: provider,
                    Model: model,
                    Completed: false,
                    Quality: [QualityFlag.LlmUnavailable],
                    Claims: [],
                    Cues: fallbackCues);
            }
        }

        IReadOnlyList<TranscriptWindow> windows = TranscriptWindowBuilder.BuildWindows(transcript);
        if (windows.Count == 0)
        {
            progress?.Report(1.0);
            return new LinguisticAnalysis(
                VeritasJson.SchemaVersion,
                provider,
                model,
                Completed: true,
                Quality: [QualityFlag.Ok],
                Claims: [],
                Cues: []);
        }

        string passASystem = _promptLibrary.GetPassASystemPrompt();
        string passASchema = _promptLibrary.GetPassASchema();
        string passBSystem = _promptLibrary.GetPassBSystemPrompt();
        string passBSchema = _promptLibrary.GetPassBSchema();
        string passCSystem = _promptLibrary.GetPassCSystemPrompt();
        string passCSchema = _promptLibrary.GetPassCSchema();

        int totalSteps = (windows.Count * 2) + 1; // Pass A + Pass B + Pass C
        int completedSteps = 0;

        var dropStats = new ValidatorDropStats();
        LastDropStats = dropStats;

        var allCues = new List<Cue>();
        int failedPassAWindows = 0;

        // Pass A: per-window linguistic cues
        foreach (TranscriptWindow window in windows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string userMsg = TranscriptWindowBuilder.FormatPassAUserMessage(
                window,
                settings.LanguageMode,
                transcript.DetectedLanguage,
                subjectSpeaker,
                speakerList);

            ValidationOutcome<Cue> outcome = await ExecuteWithJsonRetryAsync(
                passASystem,
                userMsg,
                passASchema,
                raw => LlmResponseValidator.ValidatePassA(raw, window.AnalyzedSegments, settings.Thresholds, subjectSpeaker, _warnLog),
                cancellationToken).ConfigureAwait(false);

            if (outcome.DropStats is not null)
            {
                dropStats.MergeFrom(outcome.DropStats);
            }

            if (!outcome.IsValidJson)
            {
                failedPassAWindows++;
            }
            else
            {
                allCues.AddRange(outcome.Items);
            }

            completedSteps++;
            progress?.Report(completedSteps / (double)totalSteps);
        }

        // Pass B: atomic factual claims
        var allClaims = new List<Claim>();
        int nextClaimNum = 0;
        foreach (TranscriptWindow window in windows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string userMsg = TranscriptWindowBuilder.FormatPassBUserMessage(window, subjectSpeaker);
            ValidationOutcome<Claim> outcome = await ExecuteWithJsonRetryAsync(
                passBSystem,
                userMsg,
                passBSchema,
                raw => LlmResponseValidator.ValidatePassB(raw, window.AnalyzedSegments, ref nextClaimNum, subjectSpeaker),
                cancellationToken).ConfigureAwait(false);

            if (outcome.IsValidJson)
            {
                allClaims.AddRange(outcome.Items);
            }

            completedSteps++;
            progress?.Report(completedSteps / (double)totalSteps);
        }

        // Pass C: contradiction check across claims
        if (allClaims.Count >= 2)
        {
            Dictionary<string, Claim> claimsById = allClaims.ToDictionary(c => c.Id, StringComparer.Ordinal);
            Dictionary<string, TranscriptSegment> segmentsById = transcript.Segments
                .ToDictionary(s => s.Id, StringComparer.Ordinal);

            foreach (List<Claim> block in PartitionClaims(allClaims))
            {
                cancellationToken.ThrowIfCancellationRequested();

                string userMsg = FormatClaimsForPassC(block, segmentsById);
                ValidationOutcome<Cue> outcome = await ExecuteWithJsonRetryAsync(
                    passCSystem,
                    userMsg,
                    passCSchema,
                    raw => LlmResponseValidator.ValidatePassC(raw, claimsById, segmentsById, settings.Thresholds, subjectSpeaker, _warnLog),
                    cancellationToken).ConfigureAwait(false);

                if (outcome.DropStats is not null)
                {
                    dropStats.MergeFrom(outcome.DropStats);
                }

                if (outcome.IsValidJson)
                {
                    allCues.AddRange(outcome.Items);
                }
            }
        }

        progress?.Report(1.0);

        // Assign sequential lm0001.. IDs sorted by StartSec
        IEnumerable<Cue> filteredCues = manualSubjectRanges is not null
            ? allCues.Where(c => BaselineService.IsInRanges(0.5 * (c.StartSec + c.EndSec), manualSubjectRanges))
            : allCues;
        List<Cue> orderedCues = filteredCues
            .OrderBy(c => c.StartSec)
            .ThenBy(c => c.Category)
            .Select((c, idx) => c with { Id = string.Create(CultureInfo.InvariantCulture, $"lm{idx + 1:0000}") })
            .ToList();

        bool tooManyFailures = failedPassAWindows > (0.30 * windows.Count);
        IReadOnlyList<QualityFlag> quality = tooManyFailures
            ? [QualityFlag.LlmUnavailable]
            : [QualityFlag.Ok];

        return new LinguisticAnalysis(
            SchemaVersion: VeritasJson.SchemaVersion,
            Provider: provider,
            Model: model,
            Completed: !tooManyFailures,
            Quality: quality,
            Claims: allClaims,
            Cues: orderedCues);
    }

    /// <summary>
    /// Runs Pass A only on a single transcript (used by <c>vcue eval</c>).
    /// </summary>
    public async Task<IReadOnlyList<Cue>> RunPassAOnlyAsync(
        Transcript transcript,
        AnalysisSettings settings,
        string? subjectSpeaker = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(settings);

        IReadOnlyList<TranscriptWindow> windows = TranscriptWindowBuilder.BuildWindows(transcript);
        string passASystem = _promptLibrary.GetPassASystemPrompt();
        string passASchema = _promptLibrary.GetPassASchema();
        IReadOnlyList<string> speakers = ResolveSpeakerList(transcript, diarization: null, subjectSpeaker);

        var cues = new List<Cue>();
        foreach (TranscriptWindow window in windows)
        {
            string userMsg = TranscriptWindowBuilder.FormatPassAUserMessage(
                window,
                settings.LanguageMode,
                transcript.DetectedLanguage,
                subjectSpeaker,
                speakers);

            ValidationOutcome<Cue> outcome = await ExecuteWithJsonRetryAsync(
                passASystem,
                userMsg,
                passASchema,
                raw => LlmResponseValidator.ValidatePassA(raw, window.AnalyzedSegments, settings.Thresholds, subjectSpeaker, _warnLog),
                cancellationToken).ConfigureAwait(false);

            if (outcome.IsValidJson)
            {
                cues.AddRange(outcome.Items);
            }
        }

        return cues;
    }

    /// <summary>
    /// Runs Pass B (claim extraction) + Pass C (contradiction check) on a transcript (used by <c>vcue eval</c>).
    /// </summary>
    public async Task<(IReadOnlyList<Claim> Claims, IReadOnlyList<Cue> Contradictions, int WindowCount)> RunPassBCOnlyAsync(
        Transcript transcript,
        AnalysisSettings settings,
        string? subjectSpeaker = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(settings);

        IReadOnlyList<TranscriptWindow> windows = TranscriptWindowBuilder.BuildWindows(transcript);
        string passBSystem = _promptLibrary.GetPassBSystemPrompt();
        string passBSchema = _promptLibrary.GetPassBSchema();
        string passCSystem = _promptLibrary.GetPassCSystemPrompt();
        string passCSchema = _promptLibrary.GetPassCSchema();

        var allClaims = new List<Claim>();
        int nextClaimNum = 0;

        foreach (TranscriptWindow window in windows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string userMsg = TranscriptWindowBuilder.FormatPassBUserMessage(window, subjectSpeaker);
            ValidationOutcome<Claim> outcome = await ExecuteWithJsonRetryAsync(
                passBSystem,
                userMsg,
                passBSchema,
                raw => LlmResponseValidator.ValidatePassB(raw, window.AnalyzedSegments, ref nextClaimNum, subjectSpeaker),
                cancellationToken).ConfigureAwait(false);

            if (outcome.IsValidJson)
            {
                allClaims.AddRange(outcome.Items);
            }
        }

        var contradictions = new List<Cue>();
        if (allClaims.Count >= 2)
        {
            Dictionary<string, Claim> claimsById = allClaims.ToDictionary(c => c.Id, StringComparer.Ordinal);
            Dictionary<string, TranscriptSegment> segmentsById = transcript.Segments
                .ToDictionary(s => s.Id, StringComparer.Ordinal);

            foreach (List<Claim> block in PartitionClaims(allClaims))
            {
                cancellationToken.ThrowIfCancellationRequested();

                string userMsg = FormatClaimsForPassC(block, segmentsById);
                ValidationOutcome<Cue> outcome = await ExecuteWithJsonRetryAsync(
                    passCSystem,
                    userMsg,
                    passCSchema,
                    raw => LlmResponseValidator.ValidatePassC(raw, claimsById, segmentsById, settings.Thresholds, subjectSpeaker, _warnLog),
                    cancellationToken).ConfigureAwait(false);

                if (outcome.IsValidJson)
                {
                    contradictions.AddRange(outcome.Items);
                }
            }
        }

        return (allClaims, contradictions, windows.Count);
    }

    private async Task<ValidationOutcome<T>> ExecuteWithJsonRetryAsync<T>(
        string systemPrompt,
        string userMessage,
        string jsonSchema,
        Func<string, ValidationOutcome<T>> validator,
        CancellationToken cancellationToken)
    {
        try
        {
            string raw1 = await _client.CompleteJsonAsync(systemPrompt, userMessage, jsonSchema, cancellationToken)
                .ConfigureAwait(false);
            ValidationOutcome<T> first = validator(raw1);
            if (first.IsValidJson)
            {
                return first;
            }

            // SPEC §5.5 Rule 1: retry once on invalid JSON
            string retryUser = $"{userMessage}\n\n{InvalidJsonRetryPrompt}";
            string raw2 = await _client.CompleteJsonAsync(systemPrompt, retryUser, jsonSchema, cancellationToken)
                .ConfigureAwait(false);
            return validator(raw2);
        }
        catch (LlmUnavailableException ex)
        {
            _warnLog?.Invoke(ex.UserMessage);
            return new ValidationOutcome<T>(IsValidJson: false, [], 0);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _warnLog?.Invoke("LLM request timed out.");
            return new ValidationOutcome<T>(IsValidJson: false, [], 0);
        }
    }

    internal static List<List<Claim>> PartitionClaims(IReadOnlyList<Claim> claims)
    {
        if (claims.Count <= ContradictionBlockSize)
        {
            return [[.. claims]];
        }

        var blocks = new List<List<Claim>>();
        int step = ContradictionBlockSize - ContradictionBlockOverlap;
        for (int start = 0; start < claims.Count; start += step)
        {
            int count = Math.Min(ContradictionBlockSize, claims.Count - start);
            blocks.Add(claims.Skip(start).Take(count).ToList());
            if (start + count >= claims.Count)
            {
                break;
            }
        }

        return blocks;
    }

    private static string FormatClaimsForPassC(
        IReadOnlyList<Claim> claims,
        IReadOnlyDictionary<string, TranscriptSegment> segmentsById)
    {
        var sb = new StringBuilder(claims.Count * 96);
        foreach (Claim c in claims)
        {
            string ts = segmentsById.TryGetValue(c.SegmentId, out TranscriptSegment? seg)
                ? string.Create(CultureInfo.InvariantCulture, $"[{seg.StartSec:0.0}-{seg.EndSec:0.0}s]")
                : "[0.0-0.0s]";
            sb.Append(c.Id).Append(' ').Append(ts).Append(" (").Append(c.SegmentId).Append("): ")
                .Append(c.Text).Append('\n');
        }

        return sb.ToString();
    }

    private static string? ResolveSubjectSpeaker(AnalysisSettings settings, DiarizationResult? diarization)
    {
        if (!string.IsNullOrWhiteSpace(settings.SubjectSpeaker))
        {
            return settings.SubjectSpeaker;
        }

        if (diarization is { Enabled: true } && !string.IsNullOrWhiteSpace(diarization.SubjectSpeaker))
        {
            return diarization.SubjectSpeaker;
        }

        return null;
    }

    private static IReadOnlyList<string> ResolveSpeakerList(
        Transcript transcript,
        DiarizationResult? diarization,
        string? subjectSpeaker)
    {
        if (diarization is { Enabled: true, Speakers.Count: > 0 })
        {
            return diarization.Speakers.Select(s => s.Id).ToList();
        }

        List<string> fromSegments = transcript.Segments
            .Where(s => !string.IsNullOrWhiteSpace(s.Speaker))
            .Select(s => s.Speaker!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (fromSegments.Count > 0)
        {
            return fromSegments;
        }

        return string.IsNullOrWhiteSpace(subjectSpeaker) ? ["S1"] : [subjectSpeaker];
    }
}
