using System.Diagnostics;
using Microsoft.Extensions.Options;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Common;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Settings;
using VeritasCue.Core.Text;
using Whisper.net;

namespace VeritasCue.Transcription;

public sealed record TranscriptionDiagnostics(
    int TotalSegments,
    int TotalRawTokens,
    int RawTokensWithReplacementChar,
    int Utf8FallbackSegments,
    double AudioDurationSec,
    double ElapsedSec,
    string LoadedRuntime = "CPU",
    string? FallbackNote = null)
{
    public double RealTimeFactor => AudioDurationSec > 0 ? ElapsedSec / AudioDurationSec : 0.0;
}

public sealed class WhisperTranscriber : ITranscriber
{
    public const string BulgarianInitialPrompt = "Добър ден. Това е интервю на български език.";

    private readonly WhisperFactoryProvider _factoryProvider;
    private readonly IToolLocator _toolLocator;
    private readonly WhisperOptions _options;
    private readonly SemaphoreSlim _transcribeGate = new(1, 1);

    public TranscriptionDiagnostics? LastDiagnostics { get; private set; }

    public int EffectiveThreadCount => ResolveThreadCount();

    public WhisperTranscriber(
        WhisperFactoryProvider factoryProvider,
        IToolLocator toolLocator,
        IOptions<WhisperOptions>? options = null)
    {
        _factoryProvider = factoryProvider;
        _toolLocator = toolLocator;
        _options = options?.Value ?? new WhisperOptions();
    }

    public async Task<Transcript> TranscribeAsync(
        string wavPath,
        AnalysisSettings settings,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);
        ArgumentNullException.ThrowIfNull(settings);

        await _transcribeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string modelPath = ResolveModelPath(settings.WhisperModel);
            WhisperFactory factory = _factoryProvider.GetFactory(modelPath);
            float[] samples = WavPcmReader.ReadMono16kFloatSamples(wavPath);
            cancellationToken.ThrowIfCancellationRequested();

            if (samples.Length == 0)
            {
                return new Transcript(
                    SchemaVersion: VeritasJson.SchemaVersion,
                    DetectedLanguage: LanguageCode.Unknown,
                    LanguageShare: new Dictionary<LanguageCode, double>(),
                    CodeSwitchingDetected: false,
                    ModelName: Path.GetFileName(modelPath),
                    Segments: []);
            }

            int threads = ResolveThreadCount();
            var segments = new List<TranscriptSegment>();
            var counters = new DiagnosticsCounters();
            var sw = Stopwatch.StartNew();

            try
            {
                if (settings.LanguageMode == LanguageMode.AutoCodeSwitch)
                {
                    await TranscribeCodeSwitchingAsync(factory, samples, threads, segments, counters, progress, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    LanguageCode targetLanguage = await ResolveSingleLanguageAsync(factory, samples, settings.LanguageMode, threads, cancellationToken)
                        .ConfigureAwait(false);

                    await TranscribeSpanAsync(
                        factory,
                        samples,
                        offsetSec: 0.0,
                        targetLanguage,
                        threads,
                        segments,
                        counters,
                        progress,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Recreate WhisperFactory on the next run so any interrupted native state is cleanly discarded.
                _factoryProvider.Invalidate(modelPath);
                throw;
            }

            sw.Stop();
            LastDiagnostics = new TranscriptionDiagnostics(
                TotalSegments: segments.Count,
                TotalRawTokens: counters.TotalRawTokens,
                RawTokensWithReplacementChar: counters.RawTokensWithReplacementChar,
                Utf8FallbackSegments: counters.Utf8FallbackSegments,
                AudioDurationSec: samples.Length / (double)WavPcmReader.ExpectedSampleRate,
                ElapsedSec: sw.Elapsed.TotalSeconds,
                LoadedRuntime: _factoryProvider.LoadedRuntimeLabel,
                FallbackNote: _factoryProvider.LastFallbackNote);

            (LanguageCode primaryLang, IReadOnlyDictionary<LanguageCode, double> share, bool codeSwitching) =
                ComputeLanguageStats(segments);

            IReadOnlyList<string>? qualityNotes = !string.IsNullOrWhiteSpace(_factoryProvider.LastFallbackNote)
                ? [_factoryProvider.LastFallbackNote]
                : null;

            progress?.Report(1.0);
            return new Transcript(
                SchemaVersion: VeritasJson.SchemaVersion,
                DetectedLanguage: primaryLang,
                LanguageShare: share,
                CodeSwitchingDetected: codeSwitching,
                ModelName: Path.GetFileName(modelPath),
                Segments: segments,
                QualityNotes: qualityNotes);
        }
        finally
        {
            _transcribeGate.Release();
        }
    }

    private async Task TranscribeCodeSwitchingAsync(
        WhisperFactory factory,
        float[] samples,
        int threads,
        List<TranscriptSegment> segments,
        DiagnosticsCounters counters,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AudioChunk> chunks = LanguageDetector.SplitIntoPauseChunks(samples);
        if (chunks.Count == 0)
        {
            return;
        }

        // Reuse one lightweight detector processor across all chunks
        using WhisperProcessor detector = factory.CreateBuilder()
            .WithLanguageDetection()
            .WithThreads(threads)
            .Build();

        double totalSamples = samples.Length;
        double processedSamples = 0;

        for (int i = 0; i < chunks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AudioChunk chunk = chunks[i];
            ReadOnlyMemory<float> chunkMemory = samples.AsMemory(chunk.StartSample, chunk.LengthSamples);

            (LanguageCode chunkLang, _) = LanguageDetector.DetectBgOrEn(detector, chunkMemory.Span);
            if (chunkLang == LanguageCode.Unknown)
            {
                chunkLang = LanguageCode.Bg;
            }

            double chunkBaseFraction = processedSamples / totalSamples;
            double chunkWeight = chunk.LengthSamples / totalSamples;
            IProgress<double>? chunkProgress = progress is null
                ? null
                : new Progress<double>(f => progress.Report(Math.Clamp(chunkBaseFraction + (f * chunkWeight), 0.0, 1.0)));

            await TranscribeSpanAsync(
                factory,
                chunkMemory,
                chunk.StartSec,
                chunkLang,
                threads,
                segments,
                counters,
                chunkProgress,
                cancellationToken).ConfigureAwait(false);

            processedSamples += chunk.LengthSamples;
        }
    }

    private static Task<LanguageCode> ResolveSingleLanguageAsync(
        WhisperFactory factory,
        float[] samples,
        LanguageMode mode,
        int threads,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (mode == LanguageMode.Bg)
        {
            return Task.FromResult(LanguageCode.Bg);
        }

        if (mode == LanguageMode.En)
        {
            return Task.FromResult(LanguageCode.En);
        }

        using WhisperProcessor detector = factory.CreateBuilder()
            .WithLanguageDetection()
            .WithThreads(threads)
            .Build();

        cancellationToken.ThrowIfCancellationRequested();
        (LanguageCode detected, _) = LanguageDetector.DetectBgOrEn(detector, samples);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(detected == LanguageCode.Unknown ? LanguageCode.Bg : detected);
    }

    private static async Task TranscribeSpanAsync(
        WhisperFactory factory,
        ReadOnlyMemory<float> audioSamples,
        double offsetSec,
        LanguageCode language,
        int threads,
        List<TranscriptSegment> outputSegments,
        DiagnosticsCounters counters,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        WhisperProcessorBuilder builder = factory.CreateBuilder()
            .WithLanguage(LanguageDetector.ToWhisperCode(language))
            .WithTokenTimestamps()
            .WithProbabilities()
            .WithThreads(threads);

        if (language == LanguageCode.Bg)
        {
            builder = builder.WithPrompt(BulgarianInitialPrompt);
        }

        if (progress is not null)
        {
            builder = builder.WithProgressHandler(pct => progress.Report(Math.Clamp(pct / 100.0, 0.0, 1.0)));
        }

        await using WhisperProcessor processor = builder.Build();

        try
        {
            await foreach (SegmentData seg in processor.ProcessAsync(audioSamples, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string normalizedText = TextNormalizer.NormalizeNfc(seg.Text).Trim();
                if (string.IsNullOrWhiteSpace(normalizedText))
                {
                    continue;
                }

                double startSec = Math.Round(offsetSec + seg.Start.TotalSeconds, 3);
                double endSec = Math.Round(offsetSec + Math.Max(seg.Start.TotalSeconds, seg.End.TotalSeconds), 3);
                string segmentId = $"s{outputSegments.Count + 1:D4}";

                // Override segment language by script ratio when > 70% Cyrillic or Latin (SPEC §6.5)
                LanguageCode scriptLang = LanguageHeuristics.DetectByScriptRatio(normalizedText);
                LanguageCode finalLang = scriptLang != LanguageCode.Unknown ? scriptLang : language;

                TokenSlice[]? tokenSlices = seg.Tokens is { Length: > 0 }
                    ? seg.Tokens.Select(t => new TokenSlice(
                        Text: t.Text ?? string.Empty,
                        StartSec: offsetSec + (t.Start * 0.01),
                        EndSec: offsetSec + (t.End * 0.01),
                        Probability: t.Probability)).ToArray()
                    : null;

                if (tokenSlices is not null)
                {
                    counters.TotalRawTokens += tokenSlices.Length;
                    foreach (TokenSlice tok in tokenSlices)
                    {
                        if (tok.Text.Contains(WordAssembler.ReplacementChar))
                        {
                            counters.RawTokensWithReplacementChar++;
                        }
                    }
                }

                WordAssemblyResult wordResult = WordAssembler.Assemble(
                    segmentId,
                    normalizedText,
                    startSec,
                    endSec,
                    seg.Probability,
                    tokenSlices);

                if (wordResult.UsedUtf8Fallback)
                {
                    counters.Utf8FallbackSegments++;
                }

                outputSegments.Add(new TranscriptSegment(
                    Id: segmentId,
                    StartSec: startSec,
                    EndSec: endSec,
                    Text: normalizedText,
                    Language: finalLang,
                    AvgProbability: seg.Probability,
                    NoSpeechProbability: seg.NoSpeechProbability,
                    Words: wordResult.Words));
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private string ResolveModelPath(string whisperModel)
    {
        if (Path.IsPathRooted(whisperModel))
        {
            return _toolLocator.FindModel(whisperModel);
        }

        string? found = _toolLocator.TryFindModel(Path.Combine("whisper", whisperModel))
                        ?? _toolLocator.TryFindModel(whisperModel);

        return found ?? _toolLocator.FindModel(Path.Combine("whisper", whisperModel));
    }

    private int ResolveThreadCount()
    {
        return PhysicalCoreDetector.ResolveWhisperThreads(_options.Threads);
    }

    private static (LanguageCode Primary, IReadOnlyDictionary<LanguageCode, double> Share, bool CodeSwitching)
        ComputeLanguageStats(IReadOnlyList<TranscriptSegment> segments)
    {
        if (segments.Count == 0)
        {
            return (LanguageCode.Unknown, new Dictionary<LanguageCode, double>(), false);
        }

        var secByLang = new Dictionary<LanguageCode, double>();
        double totalSec = 0;

        foreach (TranscriptSegment seg in segments)
        {
            double dur = Math.Max(0.05, seg.EndSec - seg.StartSec);
            secByLang[seg.Language] = secByLang.GetValueOrDefault(seg.Language) + dur;
            totalSec += dur;
        }

        var share = new Dictionary<LanguageCode, double>();
        foreach (KeyValuePair<LanguageCode, double> kv in secByLang)
        {
            share[kv.Key] = Math.Round(kv.Value / totalSec, 4);
        }

        LanguageCode primary = secByLang
            .OrderByDescending(kv => kv.Value)
            .First().Key;

        double bgShare = share.GetValueOrDefault(LanguageCode.Bg);
        double enShare = share.GetValueOrDefault(LanguageCode.En);
        bool codeSwitching = bgShare >= 0.05 && enShare >= 0.05;

        return (primary, share, codeSwitching);
    }

    private sealed class DiagnosticsCounters
    {
        public int TotalRawTokens;
        public int RawTokensWithReplacementChar;
        public int Utf8FallbackSegments;
    }
}
