using VeritasCue.Core.Models;

namespace VeritasCue.Core.Diarization;

/// <summary>
/// Pure-C# calculations for overlapping speech intervals and per-speaker-pair interruption counts
/// (M7.1 items 9 and 11). Informational only — never emits a behavioral cue.
/// </summary>
public static class InterruptionCounter
{
    /// <summary>
    /// Minimum overlap duration at the start of an incoming turn to count as an interruption (SPEC M7.1 item 11).
    /// </summary>
    public const double MinStartOverlapSec = 0.3;

    /// <summary>
    /// Counts turns that start while another speaker is still talking with overlap &gt;= 0.3 s at the start,
    /// grouped by (Interrupter, Interrupted) speaker pair.
    /// </summary>
    public static IReadOnlyList<SpeakerInterruptionPair> CountPairs(IReadOnlyList<SpeakerTurn>? turns)
    {
        if (turns is null || turns.Count < 2)
        {
            return [];
        }

        List<SpeakerTurn> ordered = turns
            .Where(t => t.EndSec > t.StartSec && !string.IsNullOrWhiteSpace(t.Speaker))
            .OrderBy(t => t.StartSec)
            .ThenBy(t => t.EndSec)
            .ToList();

        var pairCounts = new Dictionary<(string Interrupter, string Interrupted), int>();

        for (int i = 0; i < ordered.Count; i++)
        {
            SpeakerTurn incoming = ordered[i];
            var alreadyCountedTargets = new HashSet<string>(StringComparer.Ordinal);

            for (int j = 0; j < i; j++)
            {
                SpeakerTurn ongoing = ordered[j];
                if (string.Equals(ongoing.Speaker, incoming.Speaker, StringComparison.Ordinal))
                {
                    continue;
                }

                // ongoing must have started strictly before incoming and still be speaking when incoming starts
                if (ongoing.StartSec >= incoming.StartSec || ongoing.EndSec <= incoming.StartSec)
                {
                    continue;
                }

                double startOverlap = Math.Min(ongoing.EndSec, incoming.EndSec) - incoming.StartSec;
                if (startOverlap + 1e-9 >= MinStartOverlapSec && alreadyCountedTargets.Add(ongoing.Speaker))
                {
                    var key = (incoming.Speaker, ongoing.Speaker);
                    pairCounts[key] = pairCounts.TryGetValue(key, out int c) ? c + 1 : 1;
                }
            }
        }

        return pairCounts
            .Select(kv => new SpeakerInterruptionPair(kv.Key.Interrupter, kv.Key.Interrupted, kv.Value))
            .OrderByDescending(p => p.Count)
            .ThenBy(p => p.Interrupter, StringComparer.Ordinal)
            .ThenBy(p => p.Interrupted, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Returns how many times each speaker interrupted another speaker.
    /// </summary>
    public static IReadOnlyDictionary<string, int> CountMadeBySpeaker(IReadOnlyList<SpeakerTurn>? turns)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (SpeakerInterruptionPair pair in CountPairs(turns))
        {
            result[pair.Interrupter] = result.TryGetValue(pair.Interrupter, out int c) ? c + pair.Count : pair.Count;
        }

        return result;
    }

    /// <summary>
    /// Computes merged intervals where two or more distinct speakers have overlapping turns.
    /// </summary>
    public static IReadOnlyList<TimeRange> ComputeOverlapIntervals(IReadOnlyList<SpeakerTurn>? turns)
    {
        if (turns is null || turns.Count < 2)
        {
            return [];
        }

        var events = new List<(double Time, int Delta, string Speaker)>(turns.Count * 2);
        foreach (SpeakerTurn t in turns)
        {
            if (t.EndSec <= t.StartSec || string.IsNullOrWhiteSpace(t.Speaker))
            {
                continue;
            }

            events.Add((t.StartSec, +1, t.Speaker));
            events.Add((t.EndSec, -1, t.Speaker));
        }

        if (events.Count == 0)
        {
            return [];
        }

        events.Sort((a, b) =>
        {
            int cmp = a.Time.CompareTo(b.Time);
            return cmp != 0 ? cmp : a.Delta.CompareTo(b.Delta);
        });

        var activeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var intervals = new List<TimeRange>();
        double prevTime = events[0].Time;

        foreach ((double time, int delta, string speaker) in events)
        {
            if (time > prevTime + 1e-6 && activeCounts.Count >= 2)
            {
                if (intervals.Count > 0 && Math.Abs(intervals[^1].EndSec - prevTime) <= 1e-4)
                {
                    intervals[^1] = intervals[^1] with { EndSec = time };
                }
                else
                {
                    intervals.Add(new TimeRange(prevTime, time));
                }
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

        return intervals;
    }

    public static double ComputeTotalOverlapSec(IReadOnlyList<SpeakerTurn>? turns)
    {
        IReadOnlyList<TimeRange> intervals = ComputeOverlapIntervals(turns);
        double total = 0.0;
        foreach (TimeRange r in intervals)
        {
            total += Math.Max(0.0, r.EndSec - r.StartSec);
        }

        return total;
    }
}
