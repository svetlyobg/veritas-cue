using VeritasCue.Core.Models;
using VeritasCue.Core.Text;

namespace VeritasCue.Llm;

/// <summary>
/// Deterministic Bulgarian/English hedging and evasion lexicon matcher (SPEC §3.3 &amp; §6.7).
/// Used as an offline fallback when the LLM is unavailable (<see cref="CueSource.Lexicon"/>,
/// confidence 0.5, severity Low) and for pre-filtering hints.
/// </summary>
public static class LexiconPrefilter
{
    public const double FallbackConfidence = 0.5;

    private static readonly string[] BgHedgingPhrases =
    [
        "може би",
        "предполагам",
        "доколкото си спомням",
        "доколкото знам",
        "в общи линии",
        "така да се каже",
        "някак си",
        "не съм сигурен",
        "не съм напълно сигурен",
        "не си спомням точно",
        "почти сигурно",
        "горе долу",
        "вероятно",
    ];

    private static readonly string[] EnHedgingPhrases =
    [
        "i guess",
        "sort of",
        "kind of",
        "as far as i know",
        "as far as i recall",
        "as far as i remember",
        "i dont recall exactly",
        "i don t recall exactly",
        "i do not recall exactly",
        "to the best of my knowledge",
        "not entirely sure",
        "i suppose",
        "more or less",
        "roughly speaking",
        "maybe",
    ];

    private static readonly string[] BgEvasionPhrases =
    [
        "въпросът не е в това",
        "не мога да коментирам",
        "това е друга тема",
        "няма значение",
        "не е важно това",
    ];

    private static readonly string[] EnEvasionPhrases =
    [
        "thats not important",
        "that s not important",
        "that is not important",
        "i cannot comment",
        "i cant comment",
        "i can t comment",
        "thats a different topic",
        "that is a different topic",
        "thats beside the point",
        "that is beside the point",
    ];

    public static IReadOnlyList<string> FindHedgingHits(string text)
    {
        string normalized = TextNormalizer.NormalizeForMatching(text);
        if (string.IsNullOrEmpty(normalized))
        {
            return [];
        }

        string padded = $" {normalized} ";
        var hits = new List<string>();

        foreach (string phrase in BgHedgingPhrases)
        {
            if (padded.Contains($" {phrase} ", StringComparison.Ordinal))
            {
                hits.Add(phrase);
            }
        }

        foreach (string phrase in EnHedgingPhrases)
        {
            if (padded.Contains($" {phrase} ", StringComparison.Ordinal))
            {
                hits.Add(phrase);
            }
        }

        return hits;
    }

    public static IReadOnlyList<string> FindEvasionHits(string text)
    {
        string normalized = TextNormalizer.NormalizeForMatching(text);
        if (string.IsNullOrEmpty(normalized))
        {
            return [];
        }

        string padded = $" {normalized} ";
        var hits = new List<string>();

        foreach (string phrase in BgEvasionPhrases)
        {
            if (padded.Contains($" {phrase} ", StringComparison.Ordinal))
            {
                hits.Add(phrase);
            }
        }

        foreach (string phrase in EnEvasionPhrases)
        {
            if (padded.Contains($" {phrase} ", StringComparison.Ordinal))
            {
                hits.Add(phrase);
            }
        }

        return hits;
    }

    /// <summary>
    /// Produces offline lexicon-only hedging cues (stacked >= 2 hedging qualifiers per segment,
    /// per SPEC §5.1 &amp; §6.7) on subject segments only.
    /// </summary>
    public static IReadOnlyList<Cue> DetectFallbackCues(
        Transcript transcript,
        string? subjectSpeaker = null)
    {
        ArgumentNullException.ThrowIfNull(transcript);

        var cues = new List<Cue>();
        int idx = 0;

        foreach (TranscriptSegment seg in transcript.Segments)
        {
            if (!string.IsNullOrWhiteSpace(subjectSpeaker) &&
                seg.Speaker is not null &&
                !string.Equals(seg.Speaker, subjectSpeaker, StringComparison.Ordinal))
            {
                continue;
            }

            IReadOnlyList<string> hedgingHits = FindHedgingHits(seg.Text);
            if (hedgingHits.Count >= 2)
            {
                idx++;
                cues.Add(new Cue(
                    Id: FormattableString.Invariant($"lx{idx:0000}"),
                    Category: CueCategory.Hedging,
                    Source: CueSource.Lexicon,
                    Severity: Severity.Low,
                    Confidence: FallbackConfidence,
                    StartSec: Math.Round(seg.StartSec, 3),
                    EndSec: Math.Round(seg.EndSec, 3),
                    Title: "Stacked hedging qualifiers (lexicon)",
                    Explanation: FormattableString.Invariant(
                        $"Multiple hedging qualifiers detected by offline lexicon ({string.Join(", ", hedgingHits)})."),
                    Evidence: [new Evidence(seg.Id, seg.Text, null)],
                    RelatedCueIds: [],
                    Speaker: seg.Speaker ?? subjectSpeaker));
            }
        }

        return cues;
    }
}
