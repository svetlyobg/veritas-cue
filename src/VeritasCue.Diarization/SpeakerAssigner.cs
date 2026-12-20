using VeritasCue.Core.Models;

namespace VeritasCue.Diarization;

public static class SpeakerAssigner
{
    private const double OverlapFractionThreshold = 0.5;
    private const double MaxNearestTurnGapSec = 1.5;

    /// <summary>
    /// Assigns speaker labels to every transcript segment based on word-level maximum overlap
    /// with <paramref name="turns"/>. Splits a Whisper segment at word boundaries when the
    /// speaker changes inside it (new ids <c>s0012a</c>, <c>s0012b</c>, ...), and marks
    /// segments containing words overlapped by >= 2 speakers for > 50% of their duration.
    /// </summary>
    public static Transcript Assign(Transcript transcript, IReadOnlyList<SpeakerTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(turns);

        if (turns.Count == 0 || transcript.Segments.Count == 0)
        {
            return transcript;
        }

        var attributedSegments = new List<TranscriptSegment>(transcript.Segments.Count);
        string? lastKnownSpeaker = null;

        foreach (TranscriptSegment segment in transcript.Segments)
        {
            if (segment.Words.Count == 0)
            {
                (string? spk, bool ov) = ResolveSpan(segment.StartSec, segment.EndSec, turns, lastKnownSpeaker);
                lastKnownSpeaker = spk ?? lastKnownSpeaker;
                attributedSegments.Add(segment with { Speaker = spk, Overlap = ov });
                continue;
            }

            // Assign each word a speaker and overlap flag
            var wordAssignments = new List<(TranscriptWord Word, string? Speaker, bool Overlap)>(segment.Words.Count);
            foreach (TranscriptWord word in segment.Words)
            {
                (string? spk, bool ov) = ResolveSpan(word.StartSec, word.EndSec, turns, lastKnownSpeaker);
                if (spk is not null)
                {
                    lastKnownSpeaker = spk;
                }
                wordAssignments.Add((word, spk, ov));
            }

            // Backfill leading null speakers within the segment if a later word resolved one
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

            // Group consecutive words with the same speaker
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
                bool anyOverlap = run.Any(w => w.Overlap);
                attributedSegments.Add(segment with
                {
                    Speaker = run[0].Speaker,
                    Overlap = anyOverlap,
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
                    string subId = segment.Id + suffix;
                    List<TranscriptWord> words = run.Select(w => w.Word).ToList();
                    double startSec = words[0].StartSec;
                    double endSec = words[^1].EndSec;
                    string text = string.Join(" ", words.Select(w => w.Text));
                    float avgProb = (float)words.Average(w => (double)w.Probability);
                    bool anyOverlap = run.Any(w => w.Overlap);

                    attributedSegments.Add(new TranscriptSegment(
                        subId,
                        startSec,
                        endSec,
                        text,
                        segment.Language,
                        avgProb,
                        segment.NoSpeechProbability,
                        words,
                        run[0].Speaker,
                        anyOverlap));
                }
            }
        }

        return transcript with { Segments = attributedSegments };
    }

    /// <summary>
    /// Computes the total seconds of audio where two or more distinct speakers have overlapping turns.
    /// </summary>
    public static double ComputeTotalOverlapSec(IReadOnlyList<SpeakerTurn> turns)
    {
        if (turns.Count < 2)
        {
            return 0.0;
        }

        var events = new List<(double Time, int Delta, string Speaker)>(turns.Count * 2);
        foreach (SpeakerTurn t in turns)
        {
            if (t.EndSec <= t.StartSec)
            {
                continue;
            }
            events.Add((t.StartSec, +1, t.Speaker));
            events.Add((t.EndSec, -1, t.Speaker));
        }

        events.Sort((a, b) =>
        {
            int cmp = a.Time.CompareTo(b.Time);
            return cmp != 0 ? cmp : a.Delta.CompareTo(b.Delta);
        });

        var activeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        double overlapSec = 0.0;
        double prevTime = events.Count > 0 ? events[0].Time : 0.0;

        foreach (var (time, delta, speaker) in events)
        {
            if (time > prevTime && activeCounts.Count >= 2)
            {
                overlapSec += time - prevTime;
            }

            if (delta > 0)
            {
                activeCounts[speaker] = activeCounts.TryGetValue(speaker, out int c) ? c + 1 : 1;
            }
            else if (activeCounts.TryGetValue(speaker, out int c))
            {
                if (c <= 1)
                {
                    activeCounts.Remove(speaker);
                }
                else
                {
                    activeCounts[speaker] = c - 1;
                }
            }

            prevTime = time;
        }

        return overlapSec;
    }

    private static (string? Speaker, bool Overlap) ResolveSpan(
        double startSec,
        double endSec,
        IReadOnlyList<SpeakerTurn> turns,
        string? fallbackSpeaker)
    {
        double dur = Math.Max(0.0, endSec - startSec);
        var overlapBySpeaker = new Dictionary<string, double>(StringComparer.Ordinal);
        var overlappingTurns = new List<(string Speaker, double Start, double End)>();

        foreach (SpeakerTurn t in turns)
        {
            double ovStart = Math.Max(startSec, t.StartSec);
            double ovEnd = Math.Min(endSec, t.EndSec);
            double ov = ovEnd - ovStart;
            if (ov > 0.0)
            {
                overlapBySpeaker[t.Speaker] = overlapBySpeaker.TryGetValue(t.Speaker, out double prev)
                    ? prev + ov
                    : ov;
                overlappingTurns.Add((t.Speaker, ovStart, ovEnd));
            }
        }

        if (overlapBySpeaker.Count == 0)
        {
            // Nearest turn within MaxNearestTurnGapSec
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

            return (bestDist <= MaxNearestTurnGapSec ? nearest : fallbackSpeaker, false);
        }

        string bestSpeaker = overlapBySpeaker
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .First().Key;

        bool isOverlap = false;
        if (overlapBySpeaker.Count >= 2 && dur > 1e-6)
        {
            double multiSpeakerSec = ComputeMultiSpeakerDuration(overlappingTurns);
            isOverlap = (multiSpeakerSec / dur) > OverlapFractionThreshold;
        }

        return (bestSpeaker, isOverlap);
    }

    private static double ComputeMultiSpeakerDuration(List<(string Speaker, double Start, double End)> intervals)
    {
        var events = new List<(double Time, int Delta, string Speaker)>(intervals.Count * 2);
        foreach (var (speaker, start, end) in intervals)
        {
            events.Add((start, +1, speaker));
            events.Add((end, -1, speaker));
        }

        events.Sort((a, b) =>
        {
            int cmp = a.Time.CompareTo(b.Time);
            return cmp != 0 ? cmp : a.Delta.CompareTo(b.Delta);
        });

        var active = new Dictionary<string, int>(StringComparer.Ordinal);
        double multiSec = 0.0;
        double prevTime = events[0].Time;

        foreach (var (time, delta, speaker) in events)
        {
            if (time > prevTime && active.Count >= 2)
            {
                multiSec += time - prevTime;
            }

            if (delta > 0)
            {
                active[speaker] = active.TryGetValue(speaker, out int c) ? c + 1 : 1;
            }
            else if (active.TryGetValue(speaker, out int c))
            {
                if (c <= 1) active.Remove(speaker);
                else active[speaker] = c - 1;
            }

            prevTime = time;
        }

        return multiSec;
    }
}
