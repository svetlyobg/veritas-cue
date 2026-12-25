using VeritasCue.Core.Models;

namespace VeritasCue.Core.Baseline;

/// <summary>
/// Deterministically replays an ordered <see cref="SubjectRangeEditLog"/> (<c>subject-ranges.json</c>)
/// to produce sorted, disjoint manual subject <see cref="TimeRange"/> intervals.
/// </summary>
public static class SubjectRangeEditApplier
{
    private const double TouchToleranceSec = 1e-6;

    /// <summary>
    /// Applies an ordered list of <see cref="SubjectRangeEdit"/> operations (Mark / Unmark / Clear)
    /// and returns sorted, non-overlapping ranges.
    /// </summary>
    public static IReadOnlyList<TimeRange> Apply(IReadOnlyList<SubjectRangeEdit>? edits)
    {
        if (edits is null || edits.Count == 0)
        {
            return [];
        }

        IReadOnlyList<TimeRange> current = [];
        foreach (SubjectRangeEdit edit in edits)
        {
            switch (edit.Kind)
            {
                case SubjectRangeEditKind.Mark:
                    current = MergeRange(current, new TimeRange(edit.StartSec, edit.EndSec));
                    break;
                case SubjectRangeEditKind.Unmark:
                    current = SubtractRange(current, new TimeRange(edit.StartSec, edit.EndSec));
                    break;
                case SubjectRangeEditKind.Clear:
                    current = [];
                    break;
            }
        }

        return current;
    }

    /// <summary>
    /// Adds <paramref name="added"/> to <paramref name="existing"/>, coalescing any overlapping
    /// or touching intervals into sorted, disjoint <see cref="TimeRange"/>s.
    /// </summary>
    public static IReadOnlyList<TimeRange> MergeRange(
        IReadOnlyList<TimeRange>? existing,
        TimeRange added)
    {
        double start = Math.Min(added.StartSec, added.EndSec);
        double end = Math.Max(added.StartSec, added.EndSec);
        if (end - start <= TouchToleranceSec)
        {
            return Normalize(existing);
        }

        var combined = new List<TimeRange>((existing?.Count ?? 0) + 1);
        if (existing is not null)
        {
            combined.AddRange(existing);
        }

        combined.Add(new TimeRange(start, end));
        return Normalize(combined);
    }

    /// <summary>
    /// Subtracts <paramref name="removed"/> from <paramref name="existing"/>, splitting any
    /// interval that spans across <paramref name="removed"/>.
    /// </summary>
    public static IReadOnlyList<TimeRange> SubtractRange(
        IReadOnlyList<TimeRange>? existing,
        TimeRange removed)
    {
        IReadOnlyList<TimeRange> normalized = Normalize(existing);
        if (normalized.Count == 0)
        {
            return [];
        }

        double remStart = Math.Min(removed.StartSec, removed.EndSec);
        double remEnd = Math.Max(removed.StartSec, removed.EndSec);
        if (remEnd - remStart <= TouchToleranceSec)
        {
            return normalized;
        }

        var result = new List<TimeRange>(normalized.Count + 1);
        foreach (TimeRange r in normalized)
        {
            if (r.EndSec <= remStart + TouchToleranceSec || r.StartSec >= remEnd - TouchToleranceSec)
            {
                result.Add(r);
                continue;
            }

            if (r.StartSec < remStart - TouchToleranceSec)
            {
                result.Add(new TimeRange(r.StartSec, remStart));
            }

            if (r.EndSec > remEnd + TouchToleranceSec)
            {
                result.Add(new TimeRange(remEnd, r.EndSec));
            }
        }

        return result;
    }

    /// <summary>
    /// Sorts and merges overlapping or touching ranges, dropping empty/degenerate entries.
    /// </summary>
    public static IReadOnlyList<TimeRange> Normalize(IReadOnlyList<TimeRange>? ranges)
    {
        if (ranges is null || ranges.Count == 0)
        {
            return [];
        }

        List<TimeRange> valid = [];
        foreach (TimeRange r in ranges)
        {
            double s = Math.Min(r.StartSec, r.EndSec);
            double e = Math.Max(r.StartSec, r.EndSec);
            if (e - s > TouchToleranceSec)
            {
                valid.Add(new TimeRange(s, e));
            }
        }

        if (valid.Count == 0)
        {
            return [];
        }

        valid.Sort((a, b) =>
        {
            int cmp = a.StartSec.CompareTo(b.StartSec);
            return cmp != 0 ? cmp : a.EndSec.CompareTo(b.EndSec);
        });

        var merged = new List<TimeRange>(valid.Count) { valid[0] };
        for (int i = 1; i < valid.Count; i++)
        {
            TimeRange prev = merged[^1];
            TimeRange next = valid[i];
            if (next.StartSec <= prev.EndSec + TouchToleranceSec)
            {
                merged[^1] = new TimeRange(prev.StartSec, Math.Max(prev.EndSec, next.EndSec));
            }
            else
            {
                merged.Add(next);
            }
        }

        return merged;
    }
}
