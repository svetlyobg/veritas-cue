using System.Text;

namespace VeritasCue.Acoustics;

public sealed record WaveformData(
    int PeaksPerSecond,
    double DurationSec,
    float[] MinPeaks,
    float[] MaxPeaks)
{
    public int PeakCount => MinPeaks.Length;
}

/// <summary>
/// Precomputes and reads <c>waveform.bin</c> (200 min/max peaks per second) for fast NLE timeline rendering
/// (SPEC §7 M7.5 item 1).
/// </summary>
public static class WaveformGenerator
{
    public const string FileName = "waveform.bin";
    public const int DefaultPeaksPerSecond = 200;
    private const int FormatVersion = 1;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("VCWF");

    public static WaveformData Compute(float[] samples, int sampleRate = WavReader.ExpectedSampleRate, int peaksPerSecond = DefaultPeaksPerSecond)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Length == 0 || sampleRate <= 0 || peaksPerSecond <= 0)
        {
            return new WaveformData(peaksPerSecond, 0.0, [], []);
        }

        double durationSec = samples.Length / (double)sampleRate;
        double samplesPerPeak = sampleRate / (double)peaksPerSecond;
        int peakCount = Math.Max(1, (int)Math.Ceiling(samples.Length / samplesPerPeak));

        var mins = new float[peakCount];
        var maxs = new float[peakCount];

        for (int p = 0; p < peakCount; p++)
        {
            int start = (int)Math.Floor(p * samplesPerPeak);
            int end = Math.Min(samples.Length, (int)Math.Ceiling((p + 1) * samplesPerPeak));
            if (start >= end)
            {
                continue;
            }

            float min = float.MaxValue;
            float max = float.MinValue;
            for (int i = start; i < end; i++)
            {
                float v = samples[i];
                if (v < min)
                {
                    min = v;
                }

                if (v > max)
                {
                    max = v;
                }
            }

            mins[p] = min;
            maxs[p] = max;
        }

        return new WaveformData(peaksPerSecond, durationSec, mins, maxs);
    }

    public static void Save(WaveformData data, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = outputPath + ".tmp";
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
        {
            bw.Write(Magic);
            bw.Write(FormatVersion);
            bw.Write(data.PeaksPerSecond);
            bw.Write(data.PeakCount);
            bw.Write(data.DurationSec);

            for (int i = 0; i < data.PeakCount; i++)
            {
                bw.Write(data.MinPeaks[i]);
                bw.Write(data.MaxPeaks[i]);
            }
        }

        File.Move(tempPath, outputPath, overwrite: true);
    }

    public static WaveformData GenerateAndSave(float[] samples, string outputPath, int sampleRate = WavReader.ExpectedSampleRate)
    {
        WaveformData data = Compute(samples, sampleRate);
        Save(data, outputPath);
        return data;
    }

    public static WaveformData? TryLoad(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

            byte[] magic = br.ReadBytes(4);
            if (magic.Length != 4 || !magic.AsSpan().SequenceEqual(Magic))
            {
                return null;
            }

            int version = br.ReadInt32();
            if (version != FormatVersion)
            {
                return null;
            }

            int peaksPerSec = br.ReadInt32();
            int peakCount = br.ReadInt32();
            double durationSec = br.ReadDouble();
            if (peaksPerSec <= 0 || peakCount < 0 || peakCount > 50_000_000)
            {
                return null;
            }

            var mins = new float[peakCount];
            var maxs = new float[peakCount];
            for (int i = 0; i < peakCount; i++)
            {
                mins[i] = br.ReadSingle();
                maxs[i] = br.ReadSingle();
            }

            return new WaveformData(peaksPerSec, durationSec, mins, maxs);
        }
        catch
        {
            return null;
        }
    }
}
