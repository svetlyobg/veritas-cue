using VeritasCue.Core.Baseline;

namespace VeritasCue.Acoustics;

public sealed record VadResult(
    bool[] IsSpeech,
    double NoiseFloorDb,
    double ThresholdDb,
    double TotalSpeechSec);

/// <summary>
/// Adaptive energy VAD: noise floor = p10 dB + 6 dB, with 200 ms hangover (SPEC §3.3).
/// </summary>
public static class EnergyVad
{
    public const double MarginAboveNoiseDb = 6.0;
    public const double AbsoluteMinThresholdDb = -55.0;
    public const int HangoverFrames = 20; // 200 ms at 10 ms hop

    public static VadResult Detect(IReadOnlyList<FrameFeature> frames)
    {
        if (frames.Count == 0)
        {
            return new VadResult([], FrameFeatureExtractor.MinRmsDb, AbsoluteMinThresholdDb, 0.0);
        }

        double[] rmsValues = new double[frames.Count];
        for (int i = 0; i < frames.Count; i++)
        {
            rmsValues[i] = frames[i].RmsDb;
        }

        double noiseP10 = RobustStats.Percentile(rmsValues, 10.0);
        double speechP90 = RobustStats.Percentile(rmsValues, 90.0);
        double adaptiveThreshold = noiseP10 + MarginAboveNoiseDb;
        // Guard against tightly edited / continuous speech (< 10% silence) where p10 lands inside speech
        if (speechP90 > AbsoluteMinThresholdDb && adaptiveThreshold > speechP90 - 2.0)
        {
            adaptiveThreshold = speechP90 - MarginAboveNoiseDb;
        }

        double thresholdDb = Math.Max(AbsoluteMinThresholdDb, adaptiveThreshold);

        bool[] isSpeech = new bool[frames.Count];
        int hangoverRemaining = 0;
        int speechFrames = 0;

        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i].RmsDb >= thresholdDb)
            {
                isSpeech[i] = true;
                hangoverRemaining = HangoverFrames;
                speechFrames++;
            }
            else if (hangoverRemaining > 0)
            {
                isSpeech[i] = true;
                hangoverRemaining--;
                speechFrames++;
            }
            else
            {
                isSpeech[i] = false;
            }
        }

        double totalSpeechSec = speechFrames * FrameFeatureExtractor.HopSec;
        return new VadResult(isSpeech, noiseP10, thresholdDb, totalSpeechSec);
    }
}
