using System.Globalization;
using System.Text.Json;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Serialization;

namespace VeritasCue.Core.Diarization;

public sealed record SpeakerEditApplyResult(
    DiarizationResult Diarization,
    Transcript AttributedTranscript);

/// <summary>
/// Deterministically applies an ordered <see cref="SpeakerEditLog"/> on top of the base
/// Stage 3b diarization output (<c>speakers.json</c>) and raw transcript (<c>transcript.json</c>),
/// regenerating both the effective <see cref="DiarizationResult"/> and <c>transcript.attributed.json</c>.
/// </summary>
public static class SpeakerEditApplier
{
    private const double OverlapFractionThreshold = 0.5;
    private const double MaxNearestTurnGapSec = 1.5;
    private const double TurnMatchToleranceSec = 0.05;
    private const double CloseSubjectMarginFraction = 0.05;

    /// <summary>
    /// Computes a deterministic hash over structural edits only (<c>Merge</c>, <c>Dissolve</c>,
    /// <c>Assign</c>, <c>Split</c>). Pure <c>Label</c> edits are excluded so editing labels never
    /// invalidates stages 4–7.
    /// </summary>
    public static string ComputeStructuralEditsHash(IReadOnlyList<SpeakerEdit>? edits)
    {
        if (edits is null || edits.Count == 0)
        {
            return "none";
        }

        List<SpeakerEdit> structural = edits
            .Where(e => e.Kind != SpeakerEditKind.Label)
            .Select(e => e with { CreatedUtc = DateTimeOffset.UnixEpoch })
            .ToList();

        if (structural.Count == 0)
        {
            return "none";
        }

        var log = new SpeakerEditLog(VeritasJson.SchemaVersion, structural);
        string json = JsonSerializer.Serialize(log, VeritasJson.Context.SpeakerEditLog);
        return JobStore.ComputeSha256Hex(json);
    }

    /// <summary>
    /// Allocates the next sequential speaker ID (e.g. <c>S4</c>) above any existing <c>S&lt;n&gt;</c>.
    /// </summary>
    public static string AllocateNextSpeakerId(IEnumerable<string> existingIds)
    {
        int maxOrdinal = 0;
        foreach (string id in existingIds)
        {
            int n = ParseSpeakerOrdinal(id);
            if (n < int.MaxValue && n > maxOrdinal)
            {
                maxOrdinal = n;
            }
        }

        return FormattableString.Invariant($"S{maxOrdinal + 1}");
    }

    public static SpeakerEditApplyResult Apply(
        Transcript baseTranscript,
        DiarizationResult baseDiarization,
        IReadOnlyList<SpeakerEdit>? edits,
        string? subjectSpeakerOverride = null)
    {
        ArgumentNullException.ThrowIfNull(baseTranscript);
        ArgumentNullException.ThrowIfNull(baseDiarization);

        if (!baseDiarization.Enabled)
        {
            return new SpeakerEditApplyResult(baseDiarization, baseTranscript);
        }

        var turns = baseDiarization.Turns.ToList();
        var labels = new Dictionary<string, string?>(StringComparer.Ordinal);
        var f0BySpeaker = new Dictionary<string, double?>(StringComparer.Ordinal);
        foreach (SpeakerInfo info in baseDiarization.Speakers)
        {
            labels[info.Id] = info.Label;
            f0BySpeaker[info.Id] = info.F0MedianHz;
        }

        // Start from base word-to-turn attribution
        List<TranscriptSegment> segments = AttributeSegments(baseTranscript.Segments, turns, unassignedRanges: null);
        var unassignedRanges = new List<TimeRange>();
        string? currentSubject = baseDiarization.SubjectSpeaker;

        if (edits is { Count: > 0 })
        {
            foreach (SpeakerEdit edit in edits)
            {
                switch (edit.Kind)
                {
                    case SpeakerEditKind.Label:
                        ApplyLabel(edit, labels);
                        break;
                    case SpeakerEditKind.Merge:
                        ApplyMerge(edit, turns, segments, labels, f0BySpeaker, ref currentSubject);
                        break;
                    case SpeakerEditKind.Dissolve:
                        ApplyDissolve(edit, turns, segments, labels, f0BySpeaker, unassignedRanges, ref currentSubject);
                        break;
                    case SpeakerEditKind.Split:
                        ApplySplit(edit, segments);
                        break;
                    case SpeakerEditKind.Assign:
                        ApplyAssign(edit, turns, segments, unassignedRanges);
                        break;
                }
            }
        }

        // Sort turns chronologically
        turns.Sort((a, b) =>
        {
            int cmp = a.StartSec.CompareTo(b.StartSec);
            return cmp != 0 ? cmp : a.EndSec.CompareTo(b.EndSec);
        });

        // Refresh Overlap flags on all segments based on final turns
        IReadOnlyList<TimeRange> overlapIntervals = InterruptionCounter.ComputeOverlapIntervals(turns);
        for (int i = 0; i < segments.Count; i++)
        {
            TranscriptSegment seg = segments[i];
            bool ov = ComputeSegmentOverlap(seg, overlapIntervals);
            if (seg.Overlap != ov)
            {
                segments[i] = seg with { Overlap = ov };
            }
        }

        // Rebuild SpeakerInfo list from final turns + any speaker present on segments
        List<SpeakerInfo> finalSpeakers = BuildSpeakerInfos(turns, segments, labels, f0BySpeaker);
        double overlapSec = Math.Round(InterruptionCounter.ComputeTotalOverlapSec(turns), 3);

        // Determine subject speaker (explicit override > valid currentSubject > most speech seconds)
        (string finalSubject, bool subjectUncertain) = SelectSubject(
            finalSpeakers,
            turns,
            subjectSpeakerOverride,
            fallbackSubject: currentSubject);

        var quality = new List<QualityFlag>();
        double totalSpeech = finalSpeakers.Sum(s => s.TotalSpeechSec);
        if (finalSpeakers.Count == 0)
        {
            quality.Add(QualityFlag.NoSpeech);
        }
        else
        {
            if (overlapSec >= 2.0 || (totalSpeech > 0 && overlapSec / totalSpeech > 0.05))
            {
                quality.Add(QualityFlag.OverlappingSpeech);
            }

            if (subjectUncertain)
            {
                quality.Add(QualityFlag.SubjectUncertain);
            }

            if (quality.Count == 0)
            {
                quality.Add(QualityFlag.Ok);
            }
        }

        DiarizationResult finalDiarization = baseDiarization with
        {
            NumSpeakers = finalSpeakers.Count,
            SubjectSpeaker = finalSubject,
            Speakers = finalSpeakers,
            Turns = turns,
            OverlapSec = overlapSec,
            Quality = quality,
        };

        Transcript finalTranscript = baseTranscript with { Segments = segments };
        return new SpeakerEditApplyResult(finalDiarization, finalTranscript);
    }

    private static void ApplyLabel(SpeakerEdit edit, Dictionary<string, string?> labels)
    {
        if (string.IsNullOrWhiteSpace(edit.SpeakerId))
        {
            return;
        }

        string? normalized = string.IsNullOrWhiteSpace(edit.Label) ? null : edit.Label.Trim();
        labels[edit.SpeakerId] = normalized;
    }

    private static void ApplyMerge(
        SpeakerEdit edit,
        List<SpeakerTurn> turns,
        List<TranscriptSegment> segments,
        Dictionary<string, string?> labels,
        Dictionary<string, double?> f0BySpeaker,
        ref string? currentSubject)
    {
        if (string.IsNullOrWhiteSpace(edit.SourceSpeakerId) ||
            string.IsNullOrWhiteSpace(edit.TargetSpeakerId) ||
            string.Equals(edit.SourceSpeakerId, edit.TargetSpeakerId, StringComparison.Ordinal))
        {
            return;
        }

        string src = edit.SourceSpeakerId;
        string dst = edit.TargetSpeakerId;

        for (int i = 0; i < turns.Count; i++)
        {
            if (string.Equals(turns[i].Speaker, src, StringComparison.Ordinal))
            {
                turns[i] = turns[i] with { Speaker = dst };
            }
        }

        for (int i = 0; i < segments.Count; i++)
        {
            if (string.Equals(segments[i].Speaker, src, StringComparison.Ordinal))
            {
                segments[i] = segments[i] with { Speaker = dst };
            }
        }

        labels.Remove(src);
        f0BySpeaker.Remove(src);

        if (string.Equals(currentSubject, src, StringComparison.Ordinal))
        {
            currentSubject = dst;
        }
    }

    private static void ApplyDissolve(
        SpeakerEdit edit,
        List<SpeakerTurn> turns,
        List<TranscriptSegment> segments,
        Dictionary<string, string?> labels,
        Dictionary<string, double?> f0BySpeaker,
        List<TimeRange> unassignedRanges,
        ref string? currentSubject)
    {
        if (string.IsNullOrWhiteSpace(edit.SourceSpeakerId))
        {
            return;
        }

        string src = edit.SourceSpeakerId;
        IReadOnlyList<TurnReassignment> reassignments = edit.TurnReassignments ?? [];

        var updatedTurns = new List<SpeakerTurn>(turns.Count);
        foreach (SpeakerTurn turn in turns)
        {
            if (!string.Equals(turn.Speaker, src, StringComparison.Ordinal))
            {
                updatedTurns.Add(turn);
                continue;
            }

            TurnReassignment? match = FindMatchingReassignment(turn, reassignments);
            if (match is not null && !string.IsNullOrWhiteSpace(match.TargetSpeaker))
            {
                updatedTurns.Add(turn with { Speaker = match.TargetSpeaker });
            }
            else
            {
                unassignedRanges.Add(new TimeRange(turn.StartSec, turn.EndSec));
            }
        }

        turns.Clear();
        turns.AddRange(updatedTurns);

        // Re-assign segments that belonged to the dissolved speaker
        for (int i = 0; i < segments.Count; i++)
        {
            TranscriptSegment seg = segments[i];
            if (!string.Equals(seg.Speaker, src, StringComparison.Ordinal))
            {
                continue;
            }

            if (IsInUnassignedRange(seg.StartSec, seg.EndSec, unassignedRanges))
            {
                segments[i] = seg with { Speaker = null };
            }
            else
            {
                string? newSpeaker = ResolveDominantSpeaker(seg.StartSec, seg.EndSec, turns, fallbackSpeaker: null);
                segments[i] = seg with { Speaker = newSpeaker };
            }
        }

        labels.Remove(src);
        f0BySpeaker.Remove(src);

        if (string.Equals(currentSubject, src, StringComparison.Ordinal))
        {
            currentSubject = null;
        }
    }

    private static void ApplySplit(SpeakerEdit edit, List<TranscriptSegment> segments)
    {
        if (string.IsNullOrWhiteSpace(edit.SegmentId) || edit.SplitBeforeWordIndex is not int splitIdx)
        {
            return;
        }

        int segIndex = segments.FindIndex(s => string.Equals(s.Id, edit.SegmentId, StringComparison.Ordinal));
        if (segIndex < 0)
        {
            return;
        }

        TranscriptSegment seg = segments[segIndex];
        if (splitIdx <= 0 || splitIdx >= seg.Words.Count)
        {
            return;
        }

        List<TranscriptWord> firstWords = seg.Words.Take(splitIdx).ToList();
        List<TranscriptWord> secondWords = seg.Words.Skip(splitIdx).ToList();

        var firstSeg = new TranscriptSegment(
            Id: seg.Id + "a",
            StartSec: firstWords[0].StartSec,
            EndSec: firstWords[^1].EndSec,
            Text: string.Join(" ", firstWords.Select(w => w.Text)),
            Language: seg.Language,
            AvgProbability: (float)firstWords.Average(w => (double)w.Probability),
            NoSpeechProbability: seg.NoSpeechProbability,
            Words: firstWords,
            Speaker: seg.Speaker,
            Overlap: seg.Overlap);

        var secondSeg = new TranscriptSegment(
            Id: seg.Id + "b",
            StartSec: secondWords[0].StartSec,
            EndSec: secondWords[^1].EndSec,
            Text: string.Join(" ", secondWords.Select(w => w.Text)),
            Language: seg.Language,
            AvgProbability: (float)secondWords.Average(w => (double)w.Probability),
            NoSpeechProbability: seg.NoSpeechProbability,
            Words: secondWords,
            Speaker: seg.Speaker,
            Overlap: seg.Overlap);

        segments.RemoveAt(segIndex);
        segments.Insert(segIndex, secondSeg);
        segments.Insert(segIndex, firstSeg);
    }

    private static void ApplyAssign(
        SpeakerEdit edit,
        List<SpeakerTurn> turns,
        List<TranscriptSegment> segments,
        List<TimeRange> unassignedRanges)
    {
        if (string.IsNullOrWhiteSpace(edit.TargetSpeakerId))
        {
            return;
        }

        string target = edit.TargetSpeakerId;

        if (edit.TurnRanges is { Count: > 0 } turnRanges)
        {
            foreach (TimeRange range in turnRanges)
            {
                bool matchedAny = false;
                for (int i = 0; i < turns.Count; i++)
                {
                    if (Math.Abs(turns[i].StartSec - range.StartSec) <= TurnMatchToleranceSec &&
                        Math.Abs(turns[i].EndSec - range.EndSec) <= TurnMatchToleranceSec)
                    {
                        turns[i] = turns[i] with { Speaker = target };
                        matchedAny = true;
                    }
                }

                if (!matchedAny && range.EndSec > range.StartSec)
                {
                    turns.Add(new SpeakerTurn(target, range.StartSec, range.EndSec));
                }

                // Update segments whose majority falls inside this turn range
                for (int i = 0; i < segments.Count; i++)
                {
                    TranscriptSegment seg = segments[i];
                    double dur = Math.Max(1e-6, seg.EndSec - seg.StartSec);
                    double ov = Math.Max(0.0, Math.Min(seg.EndSec, range.EndSec) - Math.Max(seg.StartSec, range.StartSec));
                    if (ov / dur >= 0.5)
                    {
                        segments[i] = seg with { Speaker = target };
                    }
                }
            }
        }

        if (edit.SegmentIds is { Count: > 0 } segIds)
        {
            var idSet = new HashSet<string>(segIds, StringComparer.Ordinal);
            for (int i = 0; i < segments.Count; i++)
            {
                TranscriptSegment seg = segments[i];
                if (!idSet.Contains(seg.Id))
                {
                    continue;
                }

                string? previousSpeaker = seg.Speaker;
                segments[i] = seg with { Speaker = target };

                // Clear any unassigned range covering this segment
                unassignedRanges.RemoveAll(r =>
                    Math.Min(r.EndSec, seg.EndSec) - Math.Max(r.StartSec, seg.StartSec) > 0.05);

                // Adjust turns of the previous speaker overlapping [seg.StartSec, seg.EndSec]
                // so turns stay consistent without disturbing other speakers' genuine overlapping turns.
                if (seg.EndSec > seg.StartSec)
                {
                    if (!string.IsNullOrWhiteSpace(previousSpeaker) &&
                        !string.Equals(previousSpeaker, target, StringComparison.Ordinal))
                    {
                        TrimSpeakerTurnsForSpan(turns, previousSpeaker, seg.StartSec, seg.EndSec);
                    }

                    turns.Add(new SpeakerTurn(target, Math.Round(seg.StartSec, 3), Math.Round(seg.EndSec, 3)));
                }
            }
        }
    }

    private static void TrimSpeakerTurnsForSpan(
        List<SpeakerTurn> turns,
        string speaker,
        double spanStart,
        double spanEnd)
    {
        var updated = new List<SpeakerTurn>(turns.Count);
        foreach (SpeakerTurn t in turns)
        {
            if (!string.Equals(t.Speaker, speaker, StringComparison.Ordinal) ||
                t.EndSec <= spanStart ||
                t.StartSec >= spanEnd)
            {
                updated.Add(t);
                continue;
            }

            if (t.StartSec < spanStart - 0.05)
            {
                updated.Add(t with { EndSec = Math.Round(spanStart, 3) });
            }

            if (t.EndSec > spanEnd + 0.05)
            {
                updated.Add(t with { StartSec = Math.Round(spanEnd, 3) });
            }
        }

        turns.Clear();
        turns.AddRange(updated);
    }

    private static TurnReassignment? FindMatchingReassignment(
        SpeakerTurn turn,
        IReadOnlyList<TurnReassignment> reassignments)
    {
        foreach (TurnReassignment r in reassignments)
        {
            if (Math.Abs(r.StartSec - turn.StartSec) <= TurnMatchToleranceSec &&
                Math.Abs(r.EndSec - turn.EndSec) <= TurnMatchToleranceSec)
            {
                return r;
            }
        }

        return null;
    }

    private static bool IsInUnassignedRange(double startSec, double endSec, List<TimeRange> unassignedRanges)
    {
        double dur = Math.Max(1e-6, endSec - startSec);
        foreach (TimeRange r in unassignedRanges)
        {
            double ov = Math.Max(0.0, Math.Min(endSec, r.EndSec) - Math.Max(startSec, r.StartSec));
            if (ov / dur >= 0.5)
            {
                return true;
            }
        }

        return false;
    }

    private static List<TranscriptSegment> AttributeSegments(
        IReadOnlyList<TranscriptSegment> baseSegments,
        IReadOnlyList<SpeakerTurn> turns,
        List<TimeRange>? unassignedRanges)
    {
        if (turns.Count == 0 || baseSegments.Count == 0)
        {
            return baseSegments.ToList();
        }

        IReadOnlyList<TimeRange> overlapIntervals = InterruptionCounter.ComputeOverlapIntervals(turns);
        var attributed = new List<TranscriptSegment>(baseSegments.Count);
        string? lastKnownSpeaker = null;

        foreach (TranscriptSegment segment in baseSegments)
        {
            if (segment.Words.Count == 0)
            {
                string? spk = ResolveDominantSpeaker(segment.StartSec, segment.EndSec, turns, lastKnownSpeaker);
                if (unassignedRanges is not null && IsInUnassignedRange(segment.StartSec, segment.EndSec, unassignedRanges))
                {
                    spk = null;
                }

                lastKnownSpeaker = spk ?? lastKnownSpeaker;
                bool ov = ComputeSpanOverlap(segment.StartSec, segment.EndSec, overlapIntervals);
                attributed.Add(segment with { Speaker = spk, Overlap = ov });
                continue;
            }

            var wordAssignments = new List<(TranscriptWord Word, string? Speaker, bool Overlap)>(segment.Words.Count);
            foreach (TranscriptWord word in segment.Words)
            {
                string? spk = ResolveDominantSpeaker(word.StartSec, word.EndSec, turns, lastKnownSpeaker);
                if (unassignedRanges is not null && IsInUnassignedRange(word.StartSec, word.EndSec, unassignedRanges))
                {
                    spk = null;
                }

                if (spk is not null)
                {
                    lastKnownSpeaker = spk;
                }

                bool ov = ComputeSpanOverlap(word.StartSec, word.EndSec, overlapIntervals);
                wordAssignments.Add((word, spk, ov));
            }

            string? firstResolved = wordAssignments.FirstOrDefault(w => w.Speaker is not null).Speaker;
            if (firstResolved is not null)
            {
                for (int i = 0; i < wordAssignments.Count; i++)
                {
                    if (wordAssignments[i].Speaker is null)
                    {
                        wordAssignments[i] = (wordAssignments[i].Word, firstResolved, wordAssignments[i].Overlap);
                    }
                    else
                    {
                        break;
                    }
                }
            }

            var runs = new List<List<(TranscriptWord Word, string? Speaker, bool Overlap)>>();
            foreach (var item in wordAssignments)
            {
                if (runs.Count == 0 || !string.Equals(runs[^1][0].Speaker, item.Speaker, StringComparison.Ordinal))
                {
                    runs.Add([item]);
                }
                else
                {
                    runs[^1].Add(item);
                }
            }

            if (runs.Count == 1)
            {
                var run = runs[0];
                attributed.Add(segment with
                {
                    Speaker = run[0].Speaker,
                    Overlap = run.Any(w => w.Overlap),
                });
            }
            else
            {
                for (int r = 0; r < runs.Count; r++)
                {
                    var run = runs[r];
                    string suffix = r < 26
                        ? ((char)('a' + r)).ToString()
                        : FormattableString.Invariant($"_{r + 1}");
                    List<TranscriptWord> words = run.Select(w => w.Word).ToList();
                    attributed.Add(new TranscriptSegment(
                        Id: segment.Id + suffix,
                        StartSec: words[0].StartSec,
                        EndSec: words[^1].EndSec,
                        Text: string.Join(" ", words.Select(w => w.Text)),
                        Language: segment.Language,
                        AvgProbability: (float)words.Average(w => (double)w.Probability),
                        NoSpeechProbability: segment.NoSpeechProbability,
                        Words: words,
                        Speaker: run[0].Speaker,
                        Overlap: run.Any(w => w.Overlap)));
                }
            }
        }

        return attributed;
    }

    private static string? ResolveDominantSpeaker(
        double startSec,
        double endSec,
        IReadOnlyList<SpeakerTurn> turns,
        string? fallbackSpeaker)
    {
        var overlapBySpeaker = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (SpeakerTurn t in turns)
        {
            double ov = Math.Min(endSec, t.EndSec) - Math.Max(startSec, t.StartSec);
            if (ov > 0.0)
            {
                overlapBySpeaker[t.Speaker] = overlapBySpeaker.TryGetValue(t.Speaker, out double prev) ? prev + ov : ov;
            }
        }

        if (overlapBySpeaker.Count == 0)
        {
            double mid = 0.5 * (startSec + endSec);
            string? nearest = null;
            double bestDist = double.PositiveInfinity;
            foreach (SpeakerTurn t in turns)
            {
                double dist = mid < t.StartSec
                    ? t.StartSec - mid
                    : mid > t.EndSec
                        ? mid - t.EndSec
                        : 0.0;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    nearest = t.Speaker;
                }
            }

            return bestDist <= MaxNearestTurnGapSec ? nearest : fallbackSpeaker;
        }

        return overlapBySpeaker
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .First().Key;
    }

    private static bool ComputeSegmentOverlap(TranscriptSegment seg, IReadOnlyList<TimeRange> overlapIntervals)
    {
        if (overlapIntervals.Count == 0)
        {
            return false;
        }

        if (seg.Words.Count > 0)
        {
            foreach (TranscriptWord w in seg.Words)
            {
                if (ComputeSpanOverlap(w.StartSec, w.EndSec, overlapIntervals))
                {
                    return true;
                }
            }

            return false;
        }

        return ComputeSpanOverlap(seg.StartSec, seg.EndSec, overlapIntervals);
    }

    private static bool ComputeSpanOverlap(double startSec, double endSec, IReadOnlyList<TimeRange> overlapIntervals)
    {
        double dur = endSec - startSec;
        if (dur <= 1e-6 || overlapIntervals.Count == 0)
        {
            return false;
        }

        double ovSec = 0.0;
        foreach (TimeRange r in overlapIntervals)
        {
            if (r.EndSec <= startSec)
            {
                continue;
            }

            if (r.StartSec >= endSec)
            {
                break;
            }

            ovSec += Math.Min(endSec, r.EndSec) - Math.Max(startSec, r.StartSec);
        }

        return (ovSec / dur) > OverlapFractionThreshold;
    }

    private static List<SpeakerInfo> BuildSpeakerInfos(
        List<SpeakerTurn> turns,
        List<TranscriptSegment> segments,
        Dictionary<string, string?> labels,
        Dictionary<string, double?> f0BySpeaker)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (SpeakerTurn t in turns)
        {
            if (!string.IsNullOrWhiteSpace(t.Speaker))
            {
                ids.Add(t.Speaker);
            }
        }

        foreach (TranscriptSegment s in segments)
        {
            if (!string.IsNullOrWhiteSpace(s.Speaker))
            {
                ids.Add(s.Speaker);
            }
        }

        var result = new List<SpeakerInfo>(ids.Count);
        foreach (string id in ids.OrderBy(ParseSpeakerOrdinal).ThenBy(x => x, StringComparer.Ordinal))
        {
            double totalSec = 0.0;
            int turnCount = 0;
            foreach (SpeakerTurn t in turns)
            {
                if (!string.Equals(t.Speaker, id, StringComparison.Ordinal))
                {
                    continue;
                }

                double dur = Math.Max(0.0, t.EndSec - t.StartSec);
                if (dur > 0.0)
                {
                    totalSec += dur;
                    turnCount++;
                }
            }

            labels.TryGetValue(id, out string? label);
            f0BySpeaker.TryGetValue(id, out double? f0);
            result.Add(new SpeakerInfo(id, label, Math.Round(totalSec, 3), turnCount, f0));
        }

        return result;
    }

    private static (string SubjectSpeaker, bool IsUncertain) SelectSubject(
        IReadOnlyList<SpeakerInfo> speakers,
        IReadOnlyList<SpeakerTurn> turns,
        string? explicitOverride,
        string? fallbackSubject)
    {
        if (speakers.Count == 0)
        {
            return (string.Empty, false);
        }

        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            SpeakerInfo? match = speakers.FirstOrDefault(
                s => string.Equals(s.Id, explicitOverride.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return (match.Id, false);
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackSubject))
        {
            SpeakerInfo? existing = speakers.FirstOrDefault(
                s => string.Equals(s.Id, fallbackSubject, StringComparison.Ordinal));
            if (existing is not null && speakers.Count == 1)
            {
                return (existing.Id, false);
            }
        }

        var longestBySpeaker = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (SpeakerTurn t in turns)
        {
            double dur = Math.Max(0.0, t.EndSec - t.StartSec);
            if (!longestBySpeaker.TryGetValue(t.Speaker, out double prev) || dur > prev)
            {
                longestBySpeaker[t.Speaker] = dur;
            }
        }

        List<SpeakerInfo> ranked = speakers
            .OrderByDescending(s => s.TotalSpeechSec)
            .ThenByDescending(s => longestBySpeaker.GetValueOrDefault(s.Id))
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();

        double totalSpeech = ranked.Sum(s => s.TotalSpeechSec);
        bool uncertain = false;
        if (ranked.Count >= 2 && totalSpeech > 0.0)
        {
            double margin = (ranked[0].TotalSpeechSec - ranked[1].TotalSpeechSec) / totalSpeech;
            uncertain = margin < CloseSubjectMarginFraction;
        }

        return (ranked[0].Id, uncertain);
    }

    private static int ParseSpeakerOrdinal(string speakerId)
    {
        if (speakerId.Length >= 2 &&
            (speakerId[0] == 'S' || speakerId[0] == 's') &&
            int.TryParse(speakerId.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
        {
            return n;
        }

        return int.MaxValue;
    }
}
