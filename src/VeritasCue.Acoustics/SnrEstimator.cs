using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;

namespace VeritasCue.Acoustics;

public sealed record SnrEstimate(
    double SnrDb,
    double SpeechP50Db,
    double NoiseP10Db,
    double ClippedFraction,
    bool IsLowSnr,
    bool IsClipping);

/// <summary>
/// Estimates SNR (p50 speech RMS vs p10 noise RMS) and clipping (> 0.1% samples at |x| >= 0.99) per SPEC §6.6.
/// </summary>
public static class SnrEstimator
{
    public const double LowSnrThresholdDb = 10.0;
    public const float ClippingSampleThreshold = 0.99f;
    public const double ClippingFractionThreshold = 0.001; // 0.1%

    public static SnrEstimate Estimate(
        ReadOnlySpan<float> samples,
        IReadOnlyList<FrameFeature> frames,
        bool[] isSpeech)
    {
        if (samples.Length == 0 || frames.Count == 0)
        {
            return new SnrEstimate(0.0, FrameFeatureExtractor.MinRmsDb, FrameFeatureExtractor.MinRmsDb, 0.0, IsLowSnr: true, IsClipping: false);
        }

        int clippedCount = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            if (Math.Abs(samples[i]) >= ClippingSampleThreshold)
            {
                clippedCount++;
            }
        }

        double clippedFraction = clippedCount / (double)samples.Length;
        bool isClipping = clippedFraction > ClippingFractionThreshold;

        var allRms = new List<double>(frames.Count);
        var speechRms = new List<double>(frames.Count);

        for (int i = 0; i < frames.Count; i++)
        {
            double db = frames[i].RmsDb;
            allRms.Add(db);
            if (i < isSpeech.Length && isSpeech[i])
            {
                speechRms.Add(db);
            }
        }

        double noiseP10 = RobustStats.Percentile(allRms, 10.0);
        double speechP50 = speechRms.Count > 0
            ? RobustStats.Percentile(speechRms, 50.0)
            : noiseP10;

        double snrDb = Math.Max(0.0, speechP50 - noiseP10);
        bool isLowSnr = snrDb < LowSnrThresholdDb;

        return new SnrEstimate(
            SnrDb: Math.Round(snrDb, 2),
            SpeechP50Db: Math.Round(speechP50, 2),
            NoiseP10Db: Math.Round(noiseP10, 2),
            ClippedFraction: clippedFraction,
            IsLowSnr: isLowSnr,
            IsClipping: isClipping);
    }

    public static IReadOnlyList<QualityFlag> ToQualityFlags(SnrEstimate estimate)
    {
        var flags = new List<QualityFlag>();
        if (estimate.IsLowSnr)
        {
            flags.Add(QualityFlag.LowSnr);
        }

        if (estimate.IsClipping)
        {
            flags.Add(QualityFlag.Clipping);
        }

        return flags;
    }
}
