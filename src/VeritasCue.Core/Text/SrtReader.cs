using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VeritasCue.Core.Diarization;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;

namespace VeritasCue.Core.Text;

public sealed record SrtParseResult(
    Transcript Transcript,
    IReadOnlyDictionary<string, string?> SpeakerLabels,
    bool HasSpeakerHints);

/// <summary>
/// Parses standard SubRip (<c>.srt</c>) files into a <see cref="Transcript"/> (SPEC §7 M7.5 item 7).
/// Sets <see cref="Transcript.ModelName"/> to <c>"srt-import"</c>, assigns proportional character-count
/// word timestamps, and detects language per segment.
/// </summary>
public static class SrtReader
{
    public const string ImportedModelName = "srt-import";

    public const string ImportedSrtLimitation =
        "Transcript imported from SRT; word timings are approximate, word-level timing cues disabled";

    public static bool IsSrtImport(Transcript? transcript) =>
        transcript is not null &&
        string.Equals(transcript.ModelName, ImportedModelName, StringComparison.Ordinal);

    /// <summary>
    /// Returns the original SRT cue ID before any speaker-attribution split suffix
    /// (e.g. <c>"s0001a"</c> or <c>"s0001_2"</c> -&gt; <c>"s0001"</c>).
    /// </summary>
    public static string GetBaseCueId(string segmentId)
    {
        if (string.IsNullOrEmpty(segmentId) || segmentId.Length < 2 || (segmentId[0] != 's' && segmentId[0] != 'S'))
        {
            return segmentId;
        }

        int i = 1;
        while (i < segmentId.Length && char.IsAsciiDigit(segmentId[i]))
        {
            i++;
        }

        return i > 1 ? segmentId[..i] : segmentId;
    }

    private static readonly Regex TimestampLineRegex = new(
        @"^\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})",
        RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex LeadingSpeakerLabelRegex = new(@"^([^:\r\n]{1,32}):\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex SpeakerIdRegex = new(@"^S(\d+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly char[] PunctuationChars = ['.', '!', '?', ',', ';', ':', '…'];
    private static readonly HashSet<string> DisallowedHeadingPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Note",
        "Notes",
        "Important",
        "Warning",
        "Tip",
        "Info",
        "Speaker",
        "Music",
        "Sound",
        "SFX",
        "Audio",
        "Caption",
        "Title",
        "Subtitle",
        "Scene",
        "Chapter",
        "Важно",
        "Забележка",
        "Бележка",
        "Внимание",
        "Музика",
        "Звук",
        "Говорител",
        "Заглавие",
        "Сцена",
    };

    public static async Task<Transcript> ReadFileAsync(
        string srtPath,
        LanguageMode languageMode = LanguageMode.AutoCodeSwitch,
        CancellationToken cancellationToken = default)
    {
        SrtParseResult result = await ReadFileWithSpeakersAsync(
            srtPath,
            languageMode,
            knownSpeakerLabels: null,
            cancellationToken).ConfigureAwait(false);
        return result.Transcript;
    }

    public static async Task<SrtParseResult> ReadFileWithSpeakersAsync(
        string srtPath,
        LanguageMode languageMode = LanguageMode.AutoCodeSwitch,
        IReadOnlyDictionary<string, string?>? knownSpeakerLabels = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(srtPath);
        if (!File.Exists(srtPath))
        {
            throw new MediaInvalidException($"SRT subtitle file not found: '{srtPath}'.");
        }

        string content = await File.ReadAllTextAsync(srtPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        return ParseWithSpeakers(content, languageMode, knownSpeakerLabels);
    }

    public static Transcript Parse(string srtContent, LanguageMode languageMode = LanguageMode.AutoCodeSwitch)
    {
        return ParseWithSpeakers(srtContent, languageMode, knownSpeakerLabels: null).Transcript;
    }

    public static SrtParseResult ParseWithSpeakers(
        string srtContent,
        LanguageMode languageMode = LanguageMode.AutoCodeSwitch,
        IReadOnlyDictionary<string, string?>? knownSpeakerLabels = null)
    {
        ArgumentNullException.ThrowIfNull(srtContent);

        var speakerLabels = new Dictionary<string, string?>(StringComparer.Ordinal);
        var knownIdsByUpper = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var labelToId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var allocatedIds = new HashSet<string>(StringComparer.Ordinal);

        if (knownSpeakerLabels is not null)
        {
            foreach (KeyValuePair<string, string?> kv in knownSpeakerLabels)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    continue;
                }

                string id = kv.Key.Trim();
                string? label = string.IsNullOrWhiteSpace(kv.Value) ? null : kv.Value.Trim();
                speakerLabels[id] = label;
                knownIdsByUpper[id] = id;
                allocatedIds.Add(id);
                if (label is not null)
                {
                    labelToId[label] = id;
                }
            }
        }

        string normalized = TextNormalizer.NormalizeNfc(srtContent.TrimStart('\uFEFF'))
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        string[] blocks = Regex.Split(normalized, @"\n\s*\n");
        var rawCues = new List<(double StartSec, double EndSec, string CleanText)>();

        foreach (string rawBlock in blocks)
        {
            string block = rawBlock.Trim();
            if (string.IsNullOrEmpty(block))
            {
                continue;
            }

            string[] lines = block.Split('\n');
            int tsIndex = -1;
            Match? tsMatch = null;
            for (int i = 0; i < lines.Length; i++)
            {
                Match m = TimestampLineRegex.Match(lines[i]);
                if (m.Success)
                {
                    tsIndex = i;
                    tsMatch = m;
                    break;
                }
            }

            if (tsIndex < 0 || tsMatch is null || tsIndex + 1 >= lines.Length)
            {
                continue;
            }

            double startSec = ParseTimestamp(tsMatch, 1);
            double endSec = Math.Max(startSec, ParseTimestamp(tsMatch, 5));

            string rawText = string.Join(" ", lines[(tsIndex + 1)..].Select(l => l.Trim()).Where(l => l.Length > 0));
            string cleanText = HtmlTagRegex.Replace(rawText, string.Empty).Trim();
            cleanText = Regex.Replace(cleanText, @"\s+", " ");
            if (string.IsNullOrWhiteSpace(cleanText))
            {
                continue;
            }

            rawCues.Add((startSec, endSec, cleanText));
        }

        // First pass: accept unknown prefixes only when they repeat consistently as speaker labels
        // (>= 2 cues AND >= 10% of cues, <= 3 words, no digits, not a heading/bracketed tag).
        HashSet<string> acceptedUnknownPrefixes = FindAcceptedUnknownSpeakerPrefixes(
            rawCues, labelToId, knownIdsByUpper);

        var segments = new List<TranscriptSegment>(rawCues.Count);
        bool hasSpeakerHints = false;

        foreach (var (startSec, endSec, initialText) in rawCues)
        {
            string cleanText = initialText;
            string? speakerId = null;
            if (TryStripSpeakerPrefix(
                cleanText,
                labelToId,
                knownIdsByUpper,
                acceptedUnknownPrefixes,
                allocatedIds,
                speakerLabels,
                out string strippedText,
                out string resolvedSpeakerId))
            {
                cleanText = strippedText;
                speakerId = resolvedSpeakerId;
                hasSpeakerHints = true;
            }

            string segmentId = string.Create(CultureInfo.InvariantCulture, $"s{segments.Count + 1:D4}");
            LanguageCode lang = ResolveSegmentLanguage(cleanText, languageMode);
            IReadOnlyList<TranscriptWord> words = BuildProportionalWords(segmentId, cleanText, startSec, endSec);

            segments.Add(new TranscriptSegment(
                Id: segmentId,
                StartSec: Math.Round(startSec, 3),
                EndSec: Math.Round(endSec, 3),
                Text: cleanText,
                Language: lang,
                AvgProbability: 1.0f,
                NoSpeechProbability: 0.0f,
                Words: words,
                Speaker: speakerId));
        }

        (LanguageCode primary, IReadOnlyDictionary<LanguageCode, double> share, bool codeSwitching) =
            ComputeLanguageStats(segments, languageMode);

        var transcript = new Transcript(
            SchemaVersion: VeritasJson.SchemaVersion,
            DetectedLanguage: primary,
            LanguageShare: share,
            CodeSwitchingDetected: codeSwitching,
            ModelName: ImportedModelName,
            Segments: segments);

        return new SrtParseResult(transcript, speakerLabels, hasSpeakerHints);
    }

    private static HashSet<string> FindAcceptedUnknownSpeakerPrefixes(
        IReadOnlyList<(double StartSec, double EndSec, string CleanText)> rawCues,
        Dictionary<string, string> labelToId,
        Dictionary<string, string> knownIdsByUpper)
    {
        var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (rawCues.Count < 2)
        {
            return accepted;
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, _, text) in rawCues)
        {
            Match m = LeadingSpeakerLabelRegex.Match(text);
            if (!m.Success)
            {
                continue;
            }

            string candidate = m.Groups[1].Value.Trim();
            string remainder = m.Groups[2].Value.Trim();
            if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(remainder))
            {
                continue;
            }

            if (labelToId.ContainsKey(candidate) ||
                knownIdsByUpper.ContainsKey(candidate) ||
                SpeakerIdRegex.IsMatch(candidate))
            {
                continue;
            }

            if (!IsEligibleUnknownSpeakerPrefix(candidate))
            {
                continue;
            }

            counts[candidate] = counts.GetValueOrDefault(candidate) + 1;
        }

        foreach (KeyValuePair<string, int> kv in counts)
        {
            if (kv.Value >= 2 && (kv.Value * 10) >= rawCues.Count)
            {
                accepted.Add(kv.Key);
            }
        }

        return accepted;
    }

    private static bool IsEligibleUnknownSpeakerPrefix(string candidate)
    {
        if (candidate.StartsWith('[') || candidate.EndsWith(']'))
        {
            return false;
        }

        if (DisallowedHeadingPrefixes.Contains(candidate))
        {
            return false;
        }

        if (candidate.Any(char.IsDigit))
        {
            return false;
        }

        string[] words = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length is >= 1 and <= 3;
    }

    private static bool TryStripSpeakerPrefix(
        string text,
        Dictionary<string, string> labelToId,
        Dictionary<string, string> knownIdsByUpper,
        HashSet<string> acceptedUnknownPrefixes,
        HashSet<string> allocatedIds,
        Dictionary<string, string?> speakerLabels,
        out string strippedText,
        out string speakerId)
    {
        strippedText = text;
        speakerId = string.Empty;

        Match m = LeadingSpeakerLabelRegex.Match(text);
        if (!m.Success)
        {
            return false;
        }

        string candidate = m.Groups[1].Value.Trim();
        string remainder = m.Groups[2].Value.Trim();
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(remainder))
        {
            return false;
        }

        if (labelToId.TryGetValue(candidate, out string? matchedByLabel))
        {
            speakerId = matchedByLabel;
            strippedText = remainder;
            return true;
        }

        if (knownIdsByUpper.TryGetValue(candidate, out string? matchedById))
        {
            speakerId = matchedById;
            strippedText = remainder;
            return true;
        }

        Match idMatch = SpeakerIdRegex.Match(candidate);
        if (idMatch.Success)
        {
            string canonicalId = "S" + idMatch.Groups[1].Value;
            allocatedIds.Add(canonicalId);
            knownIdsByUpper[canonicalId] = canonicalId;
            speakerLabels.TryAdd(canonicalId, null);
            speakerId = canonicalId;
            strippedText = remainder;
            return true;
        }

        if (!acceptedUnknownPrefixes.Contains(candidate))
        {
            return false;
        }

        string newId = SpeakerEditApplier.AllocateNextSpeakerId(allocatedIds);
        allocatedIds.Add(newId);
        knownIdsByUpper[newId] = newId;
        labelToId[candidate] = newId;
        speakerLabels[newId] = candidate;
        speakerId = newId;
        strippedText = remainder;
        return true;
    }

    /// <summary>
    /// Returns true if an imported SRT transcript has no sentence/clause punctuation despite having speech,
    /// which warrants <see cref="QualityFlag.LowAsrConfidence"/> (SPEC §7 M7.5 item 7).
    /// </summary>
    public static bool HasNoPunctuation(Transcript transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        int totalWords = 0;
        int punctuationHits = 0;

        foreach (TranscriptSegment seg in transcript.Segments)
        {
            totalWords += seg.Words.Count;
            foreach (char ch in seg.Text)
            {
                if (PunctuationChars.Contains(ch))
                {
                    punctuationHits++;
                }
            }
        }

        return totalWords >= 10 && punctuationHits == 0;
    }

    private static IReadOnlyList<TranscriptWord> BuildProportionalWords(
        string segmentId,
        string text,
        double startSec,
        double endSec)
    {
        string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return [];
        }

        double totalDur = Math.Max(0.01, endSec - startSec);
        int totalChars = parts.Sum(p => Math.Max(1, p.Length));
        var words = new List<TranscriptWord>(parts.Length);
        double cursor = startSec;

        for (int i = 0; i < parts.Length; i++)
        {
            string wordText = parts[i];
            double weight = Math.Max(1, wordText.Length) / (double)totalChars;
            double wStart = cursor;
            double wEnd = i == parts.Length - 1
                ? endSec
                : Math.Min(endSec, wStart + (totalDur * weight));
            cursor = wEnd;

            string wordId = string.Create(CultureInfo.InvariantCulture, $"{segmentId}w{i + 1:D3}");
            words.Add(new TranscriptWord(
                Id: wordId,
                Text: wordText,
                StartSec: Math.Round(wStart, 3),
                EndSec: Math.Round(Math.Max(wStart, wEnd), 3),
                Probability: 1.0f));
        }

        return words;
    }

    private static LanguageCode ResolveSegmentLanguage(string text, LanguageMode mode)
    {
        if (mode == LanguageMode.Bg)
        {
            return LanguageCode.Bg;
        }

        if (mode == LanguageMode.En)
        {
            return LanguageCode.En;
        }

        LanguageCode byScript = LanguageHeuristics.DetectByScriptRatio(text);
        return byScript != LanguageCode.Unknown ? byScript : LanguageCode.Unknown;
    }

    private static (LanguageCode Primary, IReadOnlyDictionary<LanguageCode, double> Share, bool CodeSwitching)
        ComputeLanguageStats(IReadOnlyList<TranscriptSegment> segments, LanguageMode mode)
    {
        if (segments.Count == 0)
        {
            LanguageCode fallback = mode switch
            {
                LanguageMode.Bg => LanguageCode.Bg,
                LanguageMode.En => LanguageCode.En,
                _ => LanguageCode.Unknown,
            };
            return (fallback, new Dictionary<LanguageCode, double>(), false);
        }

        var secByLang = new Dictionary<LanguageCode, double>();
        double totalSec = 0.0;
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

        LanguageCode primary = secByLang.OrderByDescending(kv => kv.Value).First().Key;
        double bgShare = share.GetValueOrDefault(LanguageCode.Bg);
        double enShare = share.GetValueOrDefault(LanguageCode.En);
        return (primary, share, bgShare >= 0.05 && enShare >= 0.05);
    }

    private static double ParseTimestamp(Match match, int groupOffset)
    {
        int h = int.Parse(match.Groups[groupOffset].Value, CultureInfo.InvariantCulture);
        int m = int.Parse(match.Groups[groupOffset + 1].Value, CultureInfo.InvariantCulture);
        int s = int.Parse(match.Groups[groupOffset + 2].Value, CultureInfo.InvariantCulture);
        string msRaw = match.Groups[groupOffset + 3].Value.PadRight(3, '0');
        int ms = int.Parse(msRaw[..3], CultureInfo.InvariantCulture);
        return (h * 3600.0) + (m * 60.0) + s + (ms / 1000.0);
    }
}
