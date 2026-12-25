using OpenCvSharp;
using VeritasCue.Core.Baseline;

namespace VeritasCue.Vision;

public sealed record BlinkEvent(double StartSec, double EndSec, double MinEar);

/// <summary>
/// Eye Aspect Ratio (EAR) calculation and blink event detection (SPEC §3.3, §6.8).
/// Blink = EAR &lt; 0.21 for a short consecutive run of sampled frames.
/// </summary>
public static class BlinkDetector
{
    public const double DefaultEarThreshold = 0.21;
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
    /// Detects discrete blink events from a time-ordered sequence of EAR samples.
    /// At ~5 fps a normal blink (150–400 ms) spans 1–3 samples; at 10 fps it spans 2–6 samples.
    /// </summary>
    public static IReadOnlyList<BlinkEvent> DetectBlinks(
        IReadOnlyList<(double TimeSec, double? Ear)> samples,
        double sampleFps,
        double earThreshold = DefaultEarThreshold)
    {
        if (samples.Count == 0)
        {
            return [];
        }

        int minRun = sampleFps >= 8.0 ? 2 : 1;
        int maxRun = Math.Max(3, (int)Math.Ceiling(0.65 * Math.Max(1.0, sampleFps)));
        double maxGapSec = Math.Max(0.45, 2.5 / Math.Max(1.0, sampleFps));

        var blinks = new List<BlinkEvent>();
        int runStart = -1;
        double minEar = double.MaxValue;
        double prevTime = 0.0;

        void FlushRun(int endIdx)
        {
            if (runStart < 0)
            {
                return;
            }

            int runLen = endIdx - runStart + 1;
            if (runLen >= minRun && runLen <= maxRun)
            {
                blinks.Add(new BlinkEvent(
                    samples[runStart].TimeSec,
                    samples[endIdx].TimeSec,
                    Math.Round(minEar, 4)));
            }

            runStart = -1;
            minEar = double.MaxValue;
        }

        for (int i = 0; i < samples.Count; i++)
        {
            (double t, double? ear) = samples[i];
            bool isLow = ear.HasValue && ear.Value < earThreshold;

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
                }
                else if (ear!.Value < minEar)
                {
                    minEar = ear.Value;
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
    /// Checks whether baseline EAR values show reliable open-eye vs blink separation (SPEC §6.8).
    /// Returns false when glasses/occlusion collapse EAR variance or hold EAR persistently below threshold.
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
        return spread >= 0.015;
    }

    private static double Distance(Point2f a, Point2f b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
