using VeritasCue.Core.Models;
using Whisper.net;

namespace VeritasCue.Transcription;

public sealed record AudioChunk(int StartSample, int LengthSamples, double StartSec, double EndSec);

public static class LanguageDetector
{
    public const int SampleRate = 16_000;
    private const double MinChunkSec = 10.0;
    private const double MaxChunkSec = 30.0;
    private const double MinPauseSec = 0.30;
    private const double FrameStepSec = 0.02; // 20 ms frames

    /// <summary>
    /// Splits 16 kHz mono audio into 10–30 s chunks cut at pauses >= 300 ms (SPEC §6.5).
    /// </summary>
    public static IReadOnlyList<AudioChunk> SplitIntoPauseChunks(float[] samples)
    {
        if (samples.Length == 0)
        {
            return [];
        }

        double totalSec = (double)samples.Length / SampleRate;
        if (totalSec <= MaxChunkSec)
        {
            return [new AudioChunk(0, samples.Length, 0.0, totalSec)];
        }

        int frameSize = (int)(SampleRate * FrameStepSec); // 320 samples
        int frameCount = samples.Length / frameSize;
        double[] frameRms = new double[frameCount];
        for (int f = 0; f < frameCount; f++)
        {
            double sumSq = 0;
            int offset = f * frameSize;
            for (int i = 0; i < frameSize; i++)
            {
                float s = samples[offset + i];
                sumSq += s * s;
            }
            frameRms[f] = Math.Sqrt(sumSq / frameSize);
        }

        // Adaptive quiet threshold relative to both lower tail and speech median
        double[] sorted = (double[])frameRms.Clone();
        Array.Sort(sorted);
        double p05 = sorted[(int)(sorted.Length * 0.05)];
        double p50 = sorted[(int)(sorted.Length * 0.50)];
        double silenceThreshold = Math.Max(0.005, Math.Min(p05 * 2.5, p50 * 0.25));

        int minPauseFrames = (int)Math.Ceiling(MinPauseSec / FrameStepSec); // 15 frames
        int minChunkFrames = (int)(MinChunkSec / FrameStepSec);
        int maxChunkFrames = (int)(MaxChunkSec / FrameStepSec);

        var chunks = new List<AudioChunk>();
        int chunkStartFrame = 0;

        while (chunkStartFrame < frameCount)
        {
            int remaining = frameCount - chunkStartFrame;
            if (remaining <= maxChunkFrames)
            {
                int startSample = chunkStartFrame * frameSize;
                int length = samples.Length - startSample;
                chunks.Add(new AudioChunk(
                    startSample,
                    length,
                    (double)startSample / SampleRate,
                    (double)samples.Length / SampleRate));
                break;
            }

            int searchStart = chunkStartFrame + minChunkFrames;
            int searchEnd = Math.Min(frameCount, chunkStartFrame + maxChunkFrames);
            int bestSplitFrame = -1;
            int silentRun = 0;

            // Find the latest pause >= 300 ms within [10s, 30s] so chunks stay close to 20–30s
            for (int f = searchStart; f < searchEnd; f++)
            {
                if (frameRms[f] <= silenceThreshold)
                {
                    silentRun++;
                    if (silentRun >= minPauseFrames)
                    {
                        bestSplitFrame = f - (silentRun / 2);
                    }
                }
                else
                {
                    silentRun = 0;
                }
            }

            // Fallback: minimum-energy frame in the second half of [10s, 30s]
            if (bestSplitFrame < 0)
            {
                int fallbackStart = chunkStartFrame + (minChunkFrames + maxChunkFrames) / 2;
                double minVal = double.MaxValue;
                bestSplitFrame = searchEnd;
                for (int f = fallbackStart; f < searchEnd; f++)
                {
                    if (frameRms[f] < minVal)
                    {
                        minVal = frameRms[f];
                        bestSplitFrame = f;
                    }
                }
            }

            int splitStartSample = chunkStartFrame * frameSize;
            int splitEndSample = Math.Min(samples.Length, bestSplitFrame * frameSize);
            chunks.Add(new AudioChunk(
                splitStartSample,
                splitEndSample - splitStartSample,
                (double)splitStartSample / SampleRate,
                (double)splitEndSample / SampleRate));

            chunkStartFrame = bestSplitFrame;
        }

        return chunks;
    }

    /// <summary>
    /// Detects language restricted to {bg, en} using Whisper.net's DetectLanguageWithProbability (SPEC §6.5).
    /// </summary>
    public static (LanguageCode Language, float Probability) DetectBgOrEn(
        WhisperProcessor processor,
        ReadOnlySpan<float> chunkSamples)
    {
        // Whisper mel spectrogram uses up to 30 seconds (480,000 samples)
        int len = Math.Min(chunkSamples.Length, SampleRate * 30);
        ReadOnlySpan<float> slice = chunkSamples[..len];

        (string? lang, float prob) = processor.DetectLanguageWithProbability(slice, ["bg", "en"]);
        return (ParseLanguageCode(lang), prob);
    }

    public static LanguageCode ParseLanguageCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return LanguageCode.Unknown;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "bg" or "bulgarian" => LanguageCode.Bg,
            "en" or "english" => LanguageCode.En,
            _ => LanguageCode.Unknown,
        };
    }

    public static string ToWhisperCode(LanguageCode code) => code switch
    {
        LanguageCode.Bg => "bg",
        LanguageCode.En => "en",
        _ => "auto",
    };
}
