using VeritasCue.Core.Models;

namespace VeritasCue.Core.Baseline;

public static class RobustStats
{
    public const double MadToSigmaScale = 0.6745;

    // SPEC §6.6 MAD floors to avoid robust z-score explosions
    public const double F0MadFloorHz = 5.0;
    public const double RmsMadFloorDb = 1.5;
    public const double RateMadFloorSylPerSec = 0.3;

    public static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }

        double[] sorted = CopyAndSort(values);
        return MedianSorted(sorted);
    }

    public static double Percentile(IReadOnlyList<double> values, double percentile)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }

        double p = Math.Clamp(percentile, 0.0, 100.0);
        double[] sorted = CopyAndSort(values);
        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        double rank = (p / 100.0) * (sorted.Length - 1);
        int lower = (int)Math.Floor(rank);
        int upper = (int)Math.Ceiling(rank);
        if (lower == upper)
        {
            return sorted[lower];
        }

        double weight = rank - lower;
        return sorted[lower] + ((sorted[upper] - sorted[lower]) * weight);
    }

    public static double Mad(IReadOnlyList<double> values, double? precomputedMedian = null)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }

        double median = precomputedMedian ?? Median(values);
        double[] deviations = new double[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            deviations[i] = Math.Abs(values[i] - median);
        }

        Array.Sort(deviations);
        return MedianSorted(deviations);
    }

    public static double RobustZ(double value, double median, double mad, double madFloor)
    {
        double denom = Math.Max(mad, madFloor);
        if (denom <= 0.0)
        {
            return 0.0;
        }

        return MadToSigmaScale * (value - median) / denom;
    }

    public static Severity SeverityFromRobustZ(double absRobustZ)
    {
        if (absRobustZ > 5.0)
        {
            return Severity.High;
        }

        if (absRobustZ >= 3.5)
        {
            return Severity.Medium;
        }

        return Severity.Low;
    }

    public static double ConfidenceFromRobustZ(double absRobustZ, double threshold)
    {
        double excess = Math.Max(0.0, absRobustZ - threshold);
        return Math.Round(Math.Clamp(0.55 + (0.15 * excess), 0.55, 0.95), 3);
    }

    private static double[] CopyAndSort(IReadOnlyList<double> values)
    {
        double[] arr = new double[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            arr[i] = values[i];
        }

        Array.Sort(arr);
        return arr;
    }

    private static double MedianSorted(double[] sorted)
    {
        int mid = sorted.Length / 2;
        return (sorted.Length & 1) == 1
            ? sorted[mid]
            : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }
}
