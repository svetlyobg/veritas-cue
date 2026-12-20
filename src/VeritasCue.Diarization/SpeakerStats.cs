using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;

namespace VeritasCue.Diarization;

public static class SpeakerStats
{
    private const int ExpectedSampleRate = 16_000;
    private const int FrameSamples = 400; // 25 ms
    private const int HopSamples = 640;   // 40 ms stride for fast speaker median F0
    private const double MinF0Hz = 75.0;
    private const double MaxF0Hz = 500.0;
    private const double YinThreshold = 0.15;
    private const double MinFrameRmsLinear = 0.01; // ~ -40 dBFS

    /// <summary>
    /// Computes per-speaker statistics (total speech, turn count, median F0 Hz)
    /// ordered by speaker ID (<c>S1</c>..<c>Sn</c>).
    /// </summary>
    public static IReadOnlyList<SpeakerInfo> Compute(
        IReadOnlyList<SpeakerTurn> turns,
        ReadOnlySpan<float> samples,
        int sampleRate = ExpectedSampleRate)
    {
        if (turns.Count == 0)
        {
            return [];
        }

        var grouped = turns
            .GroupBy(t => t.Speaker, StringComparer.Ordinal)
            .OrderBy(g => ParseSpeakerOrdinal(g.Key))
            .ThenBy(g => g.Key, StringComparer.Ordinal);

        var result = new List<SpeakerInfo>();
        foreach (IGrouping<string, SpeakerTurn> group in grouped)
        {
            double totalSec = 0.0;
            int turnCount = 0;
            var f0Values = new List<double>();

            foreach (SpeakerTurn turn in group)
            {
                double dur = Math.Max(0.0, turn.EndSec - turn.StartSec);
                if (dur <= 0.0)
                {
                    continue;
                }

                totalSec += dur;
                turnCount++;

                if (!samples.IsEmpty && sampleRate == ExpectedSampleRate)
                {
                    CollectF0ForSpan(samples, turn.StartSec, turn.EndSec, f0Values);
                }
            }

            double? f0Median = f0Values.Count >= 3
                ? Math.Round(RobustStats.Median(f0Values), 1)
                : null;

            result.Add(new SpeakerInfo(
                Id: group.Key,
                Label: null,
                TotalSpeechSec: Math.Round(totalSec, 3),
                TurnCount: turnCount,
                F0MedianHz: f0Median));
        }

        return result;
    }

    private static int ParseSpeakerOrdinal(string speakerId)
    {
        if (speakerId.Length >= 2 &&
            (speakerId[0] == 'S' || speakerId[0] == 's') &&
            int.TryParse(speakerId.AsSpan(1), out int n))
        {
            return n;
        }
        return int.MaxValue;
    }

    private static void CollectF0ForSpan(
        ReadOnlySpan<float> samples,
        double startSec,
        double endSec,
        List<double> output)
    {
        int startIdx = Math.Clamp((int)(startSec * ExpectedSampleRate), 0, samples.Length);
        int endIdx = Math.Clamp((int)(endSec * ExpectedSampleRate), startIdx, samples.Length);

        int minTau = Math.Max(2, (int)Math.Floor(ExpectedSampleRate / MaxF0Hz));
        int maxTau = Math.Min(FrameSamples / 2, (int)Math.Ceiling(ExpectedSampleRate / MinF0Hz));
        if (maxTau <= minTau)
        {
            return;
        }

        Span<double> diff = stackalloc double[maxTau + 1];
        Span<double> cmndf = stackalloc double[maxTau + 1];

        for (int pos = startIdx; pos + FrameSamples <= endIdx; pos += HopSamples)
        {
            ReadOnlySpan<float> frame = samples.Slice(pos, FrameSamples);
            double sumSq = 0.0;
            for (int i = 0; i < frame.Length; i++)
            {
                double v = frame[i];
                sumSq += v * v;
            }
            if (Math.Sqrt(sumSq / frame.Length) < MinFrameRmsLinear)
            {
                continue;
            }

            diff.Clear();
            int half = FrameSamples - maxTau;
            for (int tau = 1; tau <= maxTau; tau++)
            {
                double d = 0.0;
                for (int j = 0; j < half; j++)
                {
                    double delta = frame[j] - frame[j + tau];
                    d += delta * delta;
                }
                diff[tau] = d;
            }

            cmndf[0] = 1.0;
            double running = 0.0;
            for (int tau = 1; tau <= maxTau; tau++)
            {
                running += diff[tau];
                cmndf[tau] = running > 1e-12 ? diff[tau] * tau / running : 1.0;
            }

            int bestTau = -1;
            for (int tau = minTau; tau <= maxTau; tau++)
            {
                if (cmndf[tau] < YinThreshold)
                {
                    while (tau + 1 <= maxTau && cmndf[tau + 1] < cmndf[tau])
                    {
                        tau++;
                    }
                    bestTau = tau;
                    break;
                }
            }

            if (bestTau > 0)
            {
                double f0 = ExpectedSampleRate / (double)bestTau;
                if (f0 is >= MinF0Hz and <= MaxF0Hz)
                {
                    output.Add(f0);
                }
            }
        }
    }
}
