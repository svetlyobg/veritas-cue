using OpenCvSharp;
using VeritasCue.Core.Baseline;

namespace VeritasCue.Vision;

public sealed record BlinkEvent(double StartSec, double EndSec, double MinEar);

/// <summary>
/// Eye Aspect Ratio (EAR) calculation and blink event detection (SPEC §3.3, §6.8).
/// Uses a per-subject adaptive EAR threshold plus a minimum drop ratio vs. the local 1 s rolling median,
/// requiring at least 2 consecutive sub-threshold samples per blink.
/// </summary>
public static class BlinkDetector
{
    public const double DefaultEarThreshold = 0.21;
    public const double MinAdaptiveEarThreshold = 0.12;
    public const double MaxAdaptiveEarThreshold = 0.26;
    public const double AdaptiveMedianFactor = 0.78;
    public const double AdaptiveMadMultiplier = 3.0;
    public const double DefaultMinLocalDropRatio = 0.18;
    public const double ShoulderLocalDropRatio = 0.08;
    public const double LocalMedianWindowSec = 1.0;
    public const double MinFaceHeightForBlinkPx = 80.0;

    /// <summary>
    /// Computes average Eye Aspect Ratio from 68-point facial landmarks
    /// (left eye: 36..41, right eye: 42..47).
    /// </summary>
    public static double? ComputeEar(IReadOnlyList<Point2f> landmarks)
    {
        if (landmarks.Count < 48)
        {
            return null;
        }

        double? left = ComputeSingleEyeEar(
            landmarks[36], landmarks[37], landmarks[38],
            landmarks[39], landmarks[40], landmarks[41]);
        double? right = ComputeSingleEyeEar(
            landmarks[42], landmarks[43], landmarks[44],
            landmarks[45], landmarks[46], landmarks[47]);

        if (left is null && right is null)
        {
            return null;
        }

        if (left is null)
        {
            return Math.Round(right!.Value, 4);
        }

        if (right is null)
        {
            return Math.Round(left.Value, 4);
        }

        return Math.Round((left.Value + right.Value) * 0.5, 4);
    }

    public static double? ComputeSingleEyeEar(
        Point2f p1,
        Point2f p2,
        Point2f p3,
        Point2f p4,
        Point2f p5,
        Point2f p6)
    {
        double horiz = Distance(p1, p4);
        if (horiz <= 1e-4)
        {
            return null;
        }

        double vert1 = Distance(p2, p6);
        double vert2 = Distance(p3, p5);
        return (vert1 + vert2) / (2.0 * horiz);
    }

    /// <summary>
    /// Computes a per-subject adaptive EAR threshold from the subject's EAR distribution:
    /// baseline median EAR × 0.78, clamped to [0.12, 0.26].
    /// </summary>
    public static double ComputeAdaptiveThreshold(IReadOnlyList<double> earValues)
    {
        if (earValues.Count < 10)
        {
            return DefaultEarThreshold;
        }

        double median = RobustStats.Median(earValues);
        double raw = median * AdaptiveMedianFactor;
        return Math.Round(Math.Clamp(raw, MinAdaptiveEarThreshold, MaxAdaptiveEarThreshold), 4);
    }

    /// <summary>
    /// Detects discrete blink events from a time-ordered sequence of EAR samples.
    /// Requires at least 2 consecutive samples below <paramref name="earThreshold"/> (and below the local
    /// 1 s rolling median) with a nadir drop of at least <paramref name="minLocalDropRatio"/> vs. the local
    /// 1 s rolling median EAR.
    /// </summary>
    public static IReadOnlyList<BlinkEvent> DetectBlinks(
        IReadOnlyList<(double TimeSec, double? Ear)> samples,
        double sampleFps,
        double earThreshold = DefaultEarThreshold,
        double minLocalDropRatio = DefaultMinLocalDropRatio)
    {
        if (samples.Count == 0)
        {
            return [];
        }

        const int minRun = 2;
        int maxRun = Math.Max(3, (int)Math.Ceiling(0.65 * Math.Max(1.0, sampleFps)));
        double maxGapSec = Math.Max(0.25, 2.5 / Math.Max(1.0, sampleFps));
        double halfLocalWindowSec = LocalMedianWindowSec * 0.5;
        double clampedDropRatio = Math.Clamp(minLocalDropRatio, 0.0, 0.8);
        double maxNadirRatio = 1.0 - clampedDropRatio;
        double maxShoulderRatio = 1.0 - Math.Min(clampedDropRatio, ShoulderLocalDropRatio);

        var blinks = new List<BlinkEvent>();
        var localWindow = new List<double>(32);
        int winLeft = 0;
        int winRight = 0;
        int runStart = -1;
        double minEar = double.MaxValue;
        double minEarLocalRatio = double.MaxValue;
        double prevTime = 0.0;

        void FlushRun(int endIdx)
        {
            if (runStart < 0)
            {
                return;
            }

            int runLen = endIdx - runStart + 1;
            bool meetsDrop = clampedDropRatio <= 0.0 || minEarLocalRatio <= maxNadirRatio;
            if (runLen >= minRun && runLen <= maxRun && meetsDrop)
            {
                blinks.Add(new BlinkEvent(
                    samples[runStart].TimeSec,
                    samples[endIdx].TimeSec,
                    Math.Round(minEar, 4)));
            }

            runStart = -1;
            minEar = double.MaxValue;
            minEarLocalRatio = double.MaxValue;
        }

        for (int i = 0; i < samples.Count; i++)
        {
            (double t, double? ear) = samples[i];

            while (winLeft < samples.Count && samples[winLeft].TimeSec < t - halfLocalWindowSec)
            {
                winLeft++;
            }

            while (winRight < samples.Count && samples[winRight].TimeSec <= t + halfLocalWindowSec)
            {
                winRight++;
            }

            bool isLow = false;
            double localRatio = 0.0;
            if (ear.HasValue && ear.Value < earThreshold)
            {
                if (clampedDropRatio <= 0.0)
                {
                    isLow = true;
                }
                else
                {
                    localWindow.Clear();
                    for (int k = winLeft; k < winRight; k++)
                    {
                        if (samples[k].Ear.HasValue)
                        {
                            localWindow.Add(samples[k].Ear!.Value);
                        }
                    }

                    if (localWindow.Count >= 3)
                    {
                        double localMedian = RobustStats.Median(localWindow);
                        if (localMedian > 0.0)
                        {
                            localRatio = ear.Value / localMedian;
                            isLow = localRatio <= maxShoulderRatio;
                        }
                    }
                    else
                    {
                        isLow = true;
                    }
                }
            }

            if (runStart >= 0 && (t - prevTime) > maxGapSec)
            {
                FlushRun(i - 1);
            }

            if (isLow)
            {
                if (runStart < 0)
                {
                    runStart = i;
                    minEar = ear!.Value;
                    minEarLocalRatio = localRatio;
                }
                else
                {
                    if (ear!.Value < minEar)
                    {
                        minEar = ear.Value;
                    }

                    if (localRatio < minEarLocalRatio)
                    {
                        minEarLocalRatio = localRatio;
                    }
                }
            }
            else if (runStart >= 0)
            {
                FlushRun(i - 1);
            }

            prevTime = t;
        }

        if (runStart >= 0)
        {
            FlushRun(samples.Count - 1);
        }

        return blinks;
    }

    /// <summary>
    /// Checks whether EAR values show reliable open-eye vs. blink separation (SPEC §6.8).
    /// Returns false when glasses/occlusion/small face collapse EAR into a flat or unimodal distribution
    /// with no resolvable closed-eye tail below <paramref name="earThreshold"/>.
    /// </summary>
    public static bool IsBaselineEarReliable(
        IReadOnlyList<double> baselineEars,
        double earThreshold = DefaultEarThreshold)
    {
        if (baselineEars.Count < 10)
        {
            return false;
        }

        double median = RobustStats.Median(baselineEars);
        double p90 = RobustStats.Percentile(baselineEars, 90);
        double p10 = RobustStats.Percentile(baselineEars, 10);

        // Open-eye median must clearly sit above the blink threshold.
        if (median < earThreshold + 0.02)
        {
            return false;
        }

        // Reject degenerate/flat or severely occluded EAR streams.
        double spread = p90 - p10;
        if (spread < 0.015)
        {
            return false;
        }

        // Require a resolvable lower tail (closed-eye / blink dips) below the adaptive threshold.
        // A unimodal open-eye distribution with < 1.5% of samples below threshold cannot support blink detection.
        int belowCount = 0;
        for (int i = 0; i < baselineEars.Count; i++)
        {
            if (baselineEars[i] < earThreshold)
            {
                belowCount++;
            }
        }

        double belowFraction = (double)belowCount / baselineEars.Count;
        return belowCount >= 2 && belowFraction >= 0.015;
    }

    private static double Distance(Point2f a, Point2f b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
