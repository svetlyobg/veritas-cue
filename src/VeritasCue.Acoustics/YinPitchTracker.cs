using VeritasCue.Core.Baseline;

namespace VeritasCue.Acoustics;

public sealed record PitchFrame(double? F0Hz, double VoicingProbability);

/// <summary>
/// YIN fundamental frequency estimator (75–500 Hz, threshold 0.15, parabolic interpolation)
/// with octave-error rejection against the running 0.5 s median (SPEC §6.6).
/// </summary>
public static class YinPitchTracker
{
    public const int SampleRate = WavReader.ExpectedSampleRate;
    public const double MinF0Hz = 75.0;
    public const double MaxF0Hz = 500.0;
    public const double YinThreshold = 0.15;
    public const double MinRmsForPitch = 1e-4; // ~ -80 dBFS
    public const int HopSamples = FrameFeatureExtractor.HopSamples; // 10 ms
    public const int IntegrationWindow = 256; // 16 ms
    public const int TauMin = 32;  // 16000 / 500 Hz
    public const int TauMax = 214; // 16000 / 74.77 Hz
    public const int AnalysisSamples = IntegrationWindow + TauMax; // 470 samples (~29.4 ms)
    public const int OctaveHistoryFrames = 50; // 0.5 s at 10 ms hop

    public static PitchFrame[] Track(ReadOnlySpan<float> samples, int frameCount)
    {
        if (frameCount <= 0 || samples.Length < AnalysisSamples)
        {
            return new PitchFrame[Math.Max(0, frameCount)];
        }

        var raw = new PitchFrame[frameCount];
        double[] diff = new double[TauMax + 1];
        double[] cmnd = new double[TauMax + 1];

        for (int i = 0; i < frameCount; i++)
        {
            int offset = i * HopSamples;
            if (offset + AnalysisSamples > samples.Length)
            {
                raw[i] = new PitchFrame(null, 0.0);
                continue;
            }

            raw[i] = EstimateFrame(samples.Slice(offset, AnalysisSamples), diff, cmnd);
        }

        return RejectOctaveErrors(raw);
    }

    public static PitchFrame EstimateSingleFrame(ReadOnlySpan<float> window)
    {
        if (window.Length < AnalysisSamples)
        {
            return new PitchFrame(null, 0.0);
        }

        double[] diff = new double[TauMax + 1];
        double[] cmnd = new double[TauMax + 1];
        return EstimateFrame(window, diff, cmnd);
    }

    private static PitchFrame EstimateFrame(ReadOnlySpan<float> frame, double[] diff, double[] cmnd)
    {
        // Quick silence guard
        double energy = 0.0;
        for (int j = 0; j < IntegrationWindow; j++)
        {
            float s = frame[j];
            energy += s * s;
        }

        if (Math.Sqrt(energy / IntegrationWindow) < MinRmsForPitch)
        {
            return new PitchFrame(null, 0.0);
        }

        // Step 1 & 2: Difference function d(tau)
        diff[0] = 0.0;
        for (int tau = 1; tau <= TauMax; tau++)
        {
            double sum = 0.0;
            for (int j = 0; j < IntegrationWindow; j++)
            {
                double delta = frame[j] - frame[j + tau];
                sum += delta * delta;
            }

            diff[tau] = sum;
        }

        // Step 3: Cumulative mean normalized difference function d'(tau)
        cmnd[0] = 1.0;
        double runningSum = 0.0;
        for (int tau = 1; tau <= TauMax; tau++)
        {
            runningSum += diff[tau];
            cmnd[tau] = runningSum > 0.0 ? diff[tau] * tau / runningSum : 1.0;
        }

        // Step 4: Absolute threshold (pick first local minimum below YinThreshold)
        int tauEstimate = -1;
        for (int tau = TauMin; tau <= TauMax; tau++)
        {
            if (cmnd[tau] < YinThreshold)
            {
                while (tau + 1 <= TauMax && cmnd[tau + 1] < cmnd[tau])
                {
                    tau++;
                }

                tauEstimate = tau;
                break;
            }
        }

        if (tauEstimate < 0)
        {
            // No dip below threshold -> unvoiced
            double bestVal = 1.0;
            for (int tau = TauMin; tau <= TauMax; tau++)
            {
                if (cmnd[tau] < bestVal)
                {
                    bestVal = cmnd[tau];
                }
            }

            return new PitchFrame(null, Math.Clamp(1.0 - bestVal, 0.0, 1.0));
        }

        // Step 5: Parabolic interpolation around tauEstimate
        double refinedTau = ParabolicInterpolate(cmnd, tauEstimate);
        double f0 = SampleRate / refinedTau;
        double voicingProb = Math.Clamp(1.0 - cmnd[tauEstimate], 0.0, 1.0);

        if (f0 < MinF0Hz || f0 > MaxF0Hz)
        {
            return new PitchFrame(null, voicingProb);
        }

        return new PitchFrame(f0, voicingProb);
    }

    private static double ParabolicInterpolate(double[] values, int tau)
    {
        if (tau <= 1 || tau >= values.Length - 1)
        {
            return tau;
        }

        double s0 = values[tau - 1];
        double s1 = values[tau];
        double s2 = values[tau + 1];
        double denom = s0 - (2.0 * s1) + s2;
        if (Math.Abs(denom) < 1e-12)
        {
            return tau;
        }

        double shift = 0.5 * (s0 - s2) / denom;
        shift = Math.Clamp(shift, -1.0, 1.0);
        return tau + shift;
    }

    /// <summary>
    /// Discards F0 values outside [0.5x, 2.0x] of the running median of the last 0.5 s (SPEC §6.6).
    /// </summary>
    private static PitchFrame[] RejectOctaveErrors(PitchFrame[] raw)
    {
        var result = new PitchFrame[raw.Length];
        var recentF0 = new Queue<double>(OctaveHistoryFrames);

        for (int i = 0; i < raw.Length; i++)
        {
            PitchFrame cur = raw[i];
            if (cur.F0Hz is null)
            {
                result[i] = cur;
                continue;
            }

            double f0 = cur.F0Hz.Value;
            if (recentF0.Count >= 5)
            {
                double runningMed = RobustStats.Median(recentF0.ToArray());
                if (f0 < 0.5 * runningMed || f0 > 2.0 * runningMed)
                {
                    result[i] = new PitchFrame(null, cur.VoicingProbability);
                    continue;
                }
            }

            result[i] = cur;
            if (recentF0.Count >= OctaveHistoryFrames)
            {
                recentF0.Dequeue();
            }

            recentF0.Enqueue(f0);
        }

        return result;
    }
}
