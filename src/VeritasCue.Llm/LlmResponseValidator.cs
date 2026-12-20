using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Text;

namespace VeritasCue.Llm;

public sealed class ValidatorDropStats
{
    public int InvalidShape { get; set; }
    public int BelowConfidence { get; set; }
    public int BannedWord { get; set; }
    public int UnknownSegmentId { get; set; }
    public int NonSubjectSpeaker { get; set; }
    public int Overlap { get; set; }
    public int HallucinatedQuote { get; set; }
    public int Duplicate { get; set; }
    public int OverWindowCap { get; set; }
    public int InvalidJsonResponses { get; set; }

    public int TotalDropped =>
        InvalidShape + BelowConfidence + BannedWord + UnknownSegmentId +
        NonSubjectSpeaker + Overlap + HallucinatedQuote + Duplicate + OverWindowCap;

    public void MergeFrom(ValidatorDropStats other)
    {
        InvalidShape += other.InvalidShape;
        BelowConfidence += other.BelowConfidence;
        BannedWord += other.BannedWord;
        UnknownSegmentId += other.UnknownSegmentId;
        NonSubjectSpeaker += other.NonSubjectSpeaker;
        Overlap += other.Overlap;
        HallucinatedQuote += other.HallucinatedQuote;
        Duplicate += other.Duplicate;
        OverWindowCap += other.OverWindowCap;
        InvalidJsonResponses += other.InvalidJsonResponses;
    }

    public override string ToString()
    {
        return FormattableString.Invariant(
            $"total={TotalDropped} (hallucinatedQuote={HallucinatedQuote}, belowConf={BelowConfidence}, unknownSeg={UnknownSegmentId}, nonSubject={NonSubjectSpeaker}, overlap={Overlap}, bannedWord={BannedWord}, duplicate={Duplicate}, overCap={OverWindowCap}, invalidShape={InvalidShape}, invalidJson={InvalidJsonResponses})");
    }
}

public sealed record ValidationOutcome<T>(
    bool IsValidJson,
    IReadOnlyList<T> Items,
    int DroppedCount,
    ValidatorDropStats? DropStats = null);

/// <summary>
/// Post-validates raw JSON returned by the LLM for Passes A, B, and C per SPEC §5.5:
/// JSON shape check, analyzed-segment check, exact or fuzzy (Levenshtein >= 0.85) quote verification,
/// confidence floor, banned-word rejection + warning log, and word-level time narrowing.
/// </summary>
public static partial class LlmResponseValidator
{
    public const double FuzzyQuoteThreshold = 0.85;

    private static readonly Dictionary<string, CueCategory> PassACategories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hedging"] = CueCategory.Hedging,
        ["evasive"] = CueCategory.Evasive,
        ["deflection"] = CueCategory.Deflection,
        ["pronounShift"] = CueCategory.PronounShift,
        ["tenseShift"] = CueCategory.TenseShift,
    };

    private static readonly Dictionary<string, Severity> SeverityMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["low"] = Severity.Low,
        ["medium"] = Severity.Medium,
        ["high"] = Severity.High,
    };

    [GeneratedRegex(@"\b(lie|lies|lying|lied|deceptive|deception|dishonest|guilty)\b|лъж|измам|виновен|виновна|виновни",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BannedWordsRegex();

    public static bool ContainsBannedWord(string? text)
    {
        return !string.IsNullOrWhiteSpace(text) && BannedWordsRegex().IsMatch(text);
    }

    public static ValidationOutcome<Cue> ValidatePassA(
        string rawJson,
        IReadOnlyList<TranscriptSegment> analyzedSegments,
        Thresholds thresholds,
        string? subjectSpeaker = null,
        Action<string>? warnLog = null)
    {
        var stats = new ValidatorDropStats();
        if (!TryParseRoot(rawJson, out JsonDocument? doc))
        {
            stats.InvalidJsonResponses++;
            return new ValidationOutcome<Cue>(IsValidJson: false, [], 0, stats);
        }

        using (doc)
        {
            if (!doc!.RootElement.TryGetProperty("cues", out JsonElement cuesEl) ||
                cuesEl.ValueKind != JsonValueKind.Array)
            {
                stats.InvalidJsonResponses++;
                return new ValidationOutcome<Cue>(IsValidJson: false, [], 0, stats);
            }

            Dictionary<string, TranscriptSegment> segById = analyzedSegments
                .ToDictionary(s => s.Id, StringComparer.Ordinal);

            var valid = new List<Cue>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            int dropped = 0;

            foreach (JsonElement item in cuesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    stats.InvalidShape++;
                    dropped++;
                    continue;
                }

                string? categoryStr = GetString(item, "category");
                string? quote = GetString(item, "quote");
                string? explanation = GetString(item, "explanation");
                string? severityStr = GetString(item, "severity");
                double? confidence = GetDouble(item, "confidence");
                List<string>? segIds = GetStringArray(item, "segmentIds");

                if (categoryStr is null || !PassACategories.TryGetValue(categoryStr, out CueCategory category) ||
                    severityStr is null || !SeverityMap.TryGetValue(severityStr, out Severity severity) ||
                    confidence is null || double.IsNaN(confidence.Value) ||
                    string.IsNullOrWhiteSpace(quote) ||
                    string.IsNullOrWhiteSpace(explanation) ||
                    segIds is null || segIds.Count == 0)
                {
                    stats.InvalidShape++;
                    dropped++;
                    continue;
                }

                // Rule 4: confidence floor
                if (confidence.Value < thresholds.LlmMinConfidence)
                {
                    stats.BelowConfidence++;
                    dropped++;
                    continue;
                }

                // Rule 5: banned words -> drop + log warning
                if (ContainsBannedWord(explanation))
                {
                    string msg = FormattableString.Invariant(
                        $"Dropped LLM cue ({category}) because explanation contained a banned word: \"{explanation}\"");
                    Debug.WriteLine(msg);
                    warnLog?.Invoke(msg);
                    stats.BannedWord++;
                    dropped++;
                    continue;
                }

                // Rule 2: all segmentIds must be in the analyzed (non-CONTEXT) set
                var referenced = new List<TranscriptSegment>(segIds.Count);
                bool allValidIds = true;
                foreach (string id in segIds)
                {
                    if (!segById.TryGetValue(id, out TranscriptSegment? seg))
                    {
                        allValidIds = false;
                        break;
                    }

                    referenced.Add(seg);
                }

                if (!allValidIds || referenced.Count == 0)
                {
                    stats.UnknownSegmentId++;
                    dropped++;
                    continue;
                }

                // Subject speaker enforcement: drop if all referenced segments belong to a non-subject speaker
                if (!string.IsNullOrWhiteSpace(subjectSpeaker) &&
                    referenced.All(s => s.Speaker is not null && !string.Equals(s.Speaker, subjectSpeaker, StringComparison.Ordinal)))
                {
                    stats.NonSubjectSpeaker++;
                    dropped++;
                    continue;
                }

                // Rule 8: drop evasive/deflection cues when all referenced segments are overlapping speech
                if ((category == CueCategory.Evasive || category == CueCategory.Deflection) &&
                    referenced.All(s => s.Overlap))
                {
                    string msg = FormattableString.Invariant(
                        $"Dropped LLM cue ({category}) reason=overlap because all referenced segments have Overlap=true.");
                    Debug.WriteLine(msg);
                    warnLog?.Invoke(msg);
                    stats.Overlap++;
                    dropped++;
                    continue;
                }

                // Rule 3: verbatim quote verification (exact normalized substring or Levenshtein >= 0.85)
                string combinedText = string.Join(" ", referenced.Select(s => s.Text));
                if (!VerifyQuote(quote, combinedText))
                {
                    stats.HallucinatedQuote++;
                    dropped++;
                    continue;
                }

                // Rule 6: map time, narrowed to word timestamps of the quote when found
                (double startSec, double endSec) = ResolveQuoteSpan(quote, referenced);

                string dedupKey = $"{category}|{string.Join(',', segIds)}|{TextNormalizer.NormalizeForMatching(quote)}";
                if (!seenKeys.Add(dedupKey))
                {
                    stats.Duplicate++;
                    dropped++;
                    continue;
                }

                valid.Add(new Cue(
                    Id: string.Empty,
                    Category: category,
                    Source: CueSource.Llm,
                    Severity: severity,
                    Confidence: Math.Clamp(Math.Round(confidence.Value, 3), 0.0, 1.0),
                    StartSec: Math.Round(startSec, 3),
                    EndSec: Math.Round(endSec, 3),
                    Title: FormatCategoryTitle(category),
                    Explanation: TextNormalizer.NormalizeNfc(explanation.Trim()),
                    Evidence: [new Evidence(referenced[0].Id, TextNormalizer.NormalizeNfc(quote.Trim()), null)],
                    RelatedCueIds: [],
                    Speaker: referenced[0].Speaker ?? subjectSpeaker));
            }

            // Cap to LlmMaxCuesPerWindow (prefer highest confidence)
            if (valid.Count > thresholds.LlmMaxCuesPerWindow)
            {
                int over = valid.Count - thresholds.LlmMaxCuesPerWindow;
                stats.OverWindowCap += over;
                dropped += over;
                valid = valid
                    .OrderByDescending(c => c.Confidence)
                    .ThenBy(c => c.StartSec)
                    .Take(thresholds.LlmMaxCuesPerWindow)
                    .OrderBy(c => c.StartSec)
                    .ToList();
            }

            return new ValidationOutcome<Cue>(IsValidJson: true, valid, dropped, stats);
        }
    }

    public static ValidationOutcome<Claim> ValidatePassB(
        string rawJson,
        IReadOnlyList<TranscriptSegment> analyzedSegments,
        ref int nextClaimNumber,
        string? subjectSpeaker = null)
    {
        if (!TryParseRoot(rawJson, out JsonDocument? doc))
        {
            return new ValidationOutcome<Claim>(IsValidJson: false, [], 0);
        }

        using (doc)
        {
            if (!doc!.RootElement.TryGetProperty("claims", out JsonElement claimsEl) ||
                claimsEl.ValueKind != JsonValueKind.Array)
            {
                return new ValidationOutcome<Claim>(IsValidJson: false, [], 0);
            }

            Dictionary<string, TranscriptSegment> segById = analyzedSegments
                .ToDictionary(s => s.Id, StringComparer.Ordinal);

            var claims = new List<Claim>();
            int dropped = 0;

            foreach (JsonElement item in claimsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    dropped++;
                    continue;
                }

                string? segId = GetString(item, "segmentId");
                string? text = GetString(item, "text");
                if (string.IsNullOrWhiteSpace(segId) ||
                    string.IsNullOrWhiteSpace(text) ||
                    !segById.TryGetValue(segId, out TranscriptSegment? seg))
                {
                    dropped++;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(subjectSpeaker) &&
                    seg.Speaker is not null &&
                    !string.Equals(seg.Speaker, subjectSpeaker, StringComparison.Ordinal))
                {
                    dropped++;
                    continue;
                }

                string? subject = GetString(item, "subject");
                string? timeRef = GetString(item, "timeReference");
                string? place = GetString(item, "place");
                List<string> quantities = GetStringArray(item, "quantities") ?? [];

                nextClaimNumber++;
                string claimId = string.Create(CultureInfo.InvariantCulture, $"k{nextClaimNumber:0000}");
                claims.Add(new Claim(
                    Id: claimId,
                    SegmentId: segId,
                    Text: TextNormalizer.NormalizeNfc(text.Trim()),
                    Subject: string.IsNullOrWhiteSpace(subject) ? null : subject.Trim(),
                    TimeReference: string.IsNullOrWhiteSpace(timeRef) ? null : timeRef.Trim(),
                    Place: string.IsNullOrWhiteSpace(place) ? null : place.Trim(),
                    Quantities: quantities));
            }

            return new ValidationOutcome<Claim>(IsValidJson: true, claims, dropped);
        }
    }

    public static ValidationOutcome<Cue> ValidatePassC(
        string rawJson,
        IReadOnlyDictionary<string, Claim> claimsById,
        IReadOnlyDictionary<string, TranscriptSegment> segmentsById,
        Thresholds thresholds,
        string? subjectSpeaker = null,
        Action<string>? warnLog = null)
    {
        var stats = new ValidatorDropStats();
        if (!TryParseRoot(rawJson, out JsonDocument? doc))
        {
            stats.InvalidJsonResponses++;
            return new ValidationOutcome<Cue>(IsValidJson: false, [], 0, stats);
        }

        using (doc)
        {
            if (!doc!.RootElement.TryGetProperty("contradictions", out JsonElement itemsEl) ||
                itemsEl.ValueKind != JsonValueKind.Array)
            {
                stats.InvalidJsonResponses++;
                return new ValidationOutcome<Cue>(IsValidJson: false, [], 0, stats);
            }

            var cues = new List<Cue>();
            var seenPairs = new HashSet<string>(StringComparer.Ordinal);
            int dropped = 0;

            foreach (JsonElement item in itemsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    stats.InvalidShape++;
                    dropped++;
                    continue;
                }

                string? idA = GetString(item, "claimIdA");
                string? idB = GetString(item, "claimIdB");
                string? explanation = GetString(item, "explanation");
                string? type = GetString(item, "type") ?? "direct";
                double? confidence = GetDouble(item, "confidence");

                if (string.IsNullOrWhiteSpace(idA) ||
                    string.IsNullOrWhiteSpace(idB) ||
                    string.Equals(idA, idB, StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(explanation) ||
                    confidence is null)
                {
                    stats.InvalidShape++;
                    dropped++;
                    continue;
                }

                if (confidence.Value < thresholds.LlmMinConfidence)
                {
                    stats.BelowConfidence++;
                    dropped++;
                    continue;
                }

                if (!claimsById.TryGetValue(idA, out Claim? claimA) ||
                    !claimsById.TryGetValue(idB, out Claim? claimB))
                {
                    stats.UnknownSegmentId++;
                    dropped++;
                    continue;
                }

                if (ContainsBannedWord(explanation))
                {
                    string msg = FormattableString.Invariant(
                        $"Dropped LLM contradiction ({idA}/{idB}) because explanation contained a banned word: \"{explanation}\"");
                    Debug.WriteLine(msg);
                    warnLog?.Invoke(msg);
                    stats.BannedWord++;
                    dropped++;
                    continue;
                }

                string pairKey = string.CompareOrdinal(idA, idB) <= 0 ? $"{idA}|{idB}" : $"{idB}|{idA}";
                if (!seenPairs.Add(pairKey))
                {
                    stats.Duplicate++;
                    dropped++;
                    continue;
                }

                segmentsById.TryGetValue(claimA.SegmentId, out TranscriptSegment? segA);
                segmentsById.TryGetValue(claimB.SegmentId, out TranscriptSegment? segB);

                // SPEC §5.5 Rule 7: place cue at claim B's time (or whichever is later), evidence pointing to both segments with both quotes
                TranscriptSegment? laterSeg = (segA, segB) switch
                {
                    (not null, not null) => segB.StartSec >= segA.StartSec ? segB : segA,
                    (null, not null) => segB,
                    (not null, null) => segA,
                    _ => null,
                };

                double startSec = laterSeg?.StartSec ?? 0.0;
                double endSec = laterSeg?.EndSec ?? startSec;

                Severity severity = confidence.Value >= 0.85 ? Severity.High
                    : confidence.Value >= 0.72 ? Severity.Medium
                    : Severity.Low;

                cues.Add(new Cue(
                    Id: string.Empty,
                    Category: CueCategory.Contradiction,
                    Source: CueSource.Llm,
                    Severity: severity,
                    Confidence: Math.Clamp(Math.Round(confidence.Value, 3), 0.0, 1.0),
                    StartSec: Math.Round(startSec, 3),
                    EndSec: Math.Round(endSec, 3),
                    Title: $"Statement inconsistency ({type})",
                    Explanation: TextNormalizer.NormalizeNfc(explanation.Trim()),
                    Evidence:
                    [
                        new Evidence(claimA.SegmentId, claimA.Text, null),
                        new Evidence(claimB.SegmentId, claimB.Text, null),
                    ],
                    RelatedCueIds: [],
                    Speaker: segB?.Speaker ?? segA?.Speaker ?? subjectSpeaker));
            }

            return new ValidationOutcome<Cue>(IsValidJson: true, cues, dropped, stats);
        }
    }

    public static bool VerifyQuote(string quote, string segmentText)
    {
        string normQuote = TextNormalizer.NormalizeForMatching(quote);
        string normText = TextNormalizer.NormalizeForMatching(segmentText);

        if (string.IsNullOrEmpty(normQuote) || string.IsNullOrEmpty(normText))
        {
            return false;
        }

        if (normText.Contains(normQuote, StringComparison.Ordinal))
        {
            return true;
        }

        return BestSlidingWindowSimilarity(normQuote, normText) >= FuzzyQuoteThreshold;
    }

    internal static double BestSlidingWindowSimilarity(string needle, string haystack)
    {
        if (needle.Length == 0 || haystack.Length == 0)
        {
            return 0.0;
        }

        if (haystack.Length <= needle.Length)
        {
            return LevenshteinSimilarity(needle, haystack);
        }

        // Slide over word boundaries (plus slight length variations) for fast, accurate fuzzy matching
        string[] needleWords = needle.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] hayWords = haystack.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (needleWords.Length == 0 || hayWords.Length == 0)
        {
            return 0.0;
        }

        double best = 0.0;
        int minWin = Math.Max(1, needleWords.Length - 1);
        int maxWin = Math.Min(hayWords.Length, needleWords.Length + 1);

        for (int winLen = minWin; winLen <= maxWin; winLen++)
        {
            for (int start = 0; start + winLen <= hayWords.Length; start++)
            {
                string candidate = string.Join(' ', hayWords, start, winLen);
                double sim = LevenshteinSimilarity(needle, candidate);
                if (sim > best)
                {
                    best = sim;
                    if (best >= 0.99)
                    {
                        return best;
                    }
                }
            }
        }

        return best;
    }

    internal static double LevenshteinSimilarity(string a, string b)
    {
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen == 0)
        {
            return 1.0;
        }

        int dist = LevenshteinDistance(a, b);
        return 1.0 - (dist / (double)maxLen);
    }

    internal static int LevenshteinDistance(string a, string b)
    {
        int n = a.Length;
        int m = b.Length;
        if (n == 0)
        {
            return m;
        }

        if (m == 0)
        {
            return n;
        }

        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int j = 0; j <= m; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            char ca = a[i - 1];
            for (int j = 1; j <= m; j++)
            {
                int cost = ca == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[m];
    }

    private static (double StartSec, double EndSec) ResolveQuoteSpan(
        string quote,
        IReadOnlyList<TranscriptSegment> referenced)
    {
        double segStart = referenced.Min(s => s.StartSec);
        double segEnd = referenced.Max(s => s.EndSec);

        string[] quoteWords = TextNormalizer.NormalizeForMatching(quote)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (quoteWords.Length == 0)
        {
            return (segStart, segEnd);
        }

        var allWords = referenced
            .SelectMany(s => s.Words)
            .Select(w => (Word: w, Norm: TextNormalizer.NormalizeForMatching(w.Text)))
            .Where(x => x.Norm.Length > 0)
            .ToList();

        if (allWords.Count < quoteWords.Length)
        {
            return (segStart, segEnd);
        }

        for (int i = 0; i + quoteWords.Length <= allWords.Count; i++)
        {
            bool match = true;
            for (int k = 0; k < quoteWords.Length; k++)
            {
                if (!string.Equals(allWords[i + k].Norm, quoteWords[k], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return (allWords[i].Word.StartSec, allWords[i + quoteWords.Length - 1].Word.EndSec);
            }
        }

        return (segStart, segEnd);
    }

    private static bool TryParseRoot(string rawJson, out JsonDocument? doc)
    {
        doc = null;
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return false;
        }

        string trimmed = StripMarkdownFences(rawJson.Trim());
        try
        {
            doc = JsonDocument.Parse(trimmed);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            doc?.Dispose();
            doc = null;
            return false;
        }
    }

    private static string StripMarkdownFences(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal))
        {
            return text;
        }

        int firstNewline = text.IndexOf('\n');
        int lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
        if (firstNewline > 0 && lastFence > firstNewline)
        {
            return text[(firstNewline + 1)..lastFence].Trim();
        }

        return text;
    }

    private static string? GetString(JsonElement obj, string prop)
    {
        return obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }

    private static double? GetDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double val))
        {
            return val;
        }

        return null;
    }

    private static List<string>? GetStringArray(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>();
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    list.Add(s.Trim());
                }
            }
        }

        return list;
    }

    private static string FormatCategoryTitle(CueCategory category) => category switch
    {
        CueCategory.Hedging => "Stacked hedging qualifiers",
        CueCategory.Evasive => "Evasive response",
        CueCategory.Deflection => "Topic deflection",
        CueCategory.PronounShift => "Pronoun distancing shift",
        CueCategory.TenseShift => "Tense or mood shift",
        CueCategory.Contradiction => "Statement inconsistency",
        _ => category.ToString(),
    };
}
