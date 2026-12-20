namespace VeritasCue.Acoustics;

public sealed record FrameFeature(
    int FrameIndex,
    double StartSec,
    double EndSec,
    double RmsDb,
    double ZeroCrossingRate);

public static class FrameFeatureExtractor
{
    public const int SampleRate = WavReader.ExpectedSampleRate;
    public const int WindowSamples = 400; // 25 ms @ 16 kHz
    public const int HopSamples = 160;    // 10 ms @ 16 kHz
    public const double HopSec = HopSamples / (double)SampleRate;
    public const double WindowSec = WindowSamples / (double)SampleRate;
    public const double MinRmsDb = -120.0;

    public static FrameFeature[] Extract(ReadOnlySpan<float> samples)
    {
        if (samples.Length < WindowSamples)
        {
            return [];
        }

        int frameCount = ((samples.Length - WindowSamples) / HopSamples) + 1;
        var features = new FrameFeature[frameCount];

        for (int i = 0; i < frameCount; i++)
        {
            int offset = i * HopSamples;
            double sumSq = 0.0;
            int zeroCrossings = 0;
            float prev = samples[offset];

            for (int j = 0; j < WindowSamples; j++)
            {
                float s = samples[offset + j];
                sumSq += s * s;

                if (j > 0 && ((prev >= 0f && s < 0f) || (prev < 0f && s >= 0f)))
                {
                    zeroCrossings++;
                }

                prev = s;
            }

            double rms = Math.Sqrt(sumSq / WindowSamples);
            double rmsDb = rms <= 1e-6
                ? MinRmsDb
                : Math.Max(MinRmsDb, 20.0 * Math.Log10(rms));
            double zcr = zeroCrossings / (double)(WindowSamples - 1);

            double startSec = offset / (double)SampleRate;
            features[i] = new FrameFeature(
                FrameIndex: i,
                StartSec: startSec,
                EndSec: startSec + WindowSec,
                RmsDb: rmsDb,
                ZeroCrossingRate: zcr);
        }

        return features;
    }
}
