using NAudio.Wave;
using VeritasCue.Core.Exceptions;

namespace VeritasCue.Acoustics;

public static class WavReader
{
    public const int ExpectedSampleRate = 16000;
    public const int ExpectedChannels = 1;

    /// <summary>
    /// Reads a 16 kHz mono WAV file using NAudio and returns normalized float samples in [-1, 1].
    /// </summary>
    public static float[] ReadMono16k(string wavPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);
        if (!File.Exists(wavPath))
        {
            throw new MediaInvalidException($"WAV file not found: '{wavPath}'.");
        }

        using var reader = new WaveFileReader(wavPath);
        WaveFormat fmt = reader.WaveFormat;
        if (fmt.SampleRate != ExpectedSampleRate || fmt.Channels != ExpectedChannels)
        {
            throw new MediaInvalidException(
                $"Expected 16 kHz mono WAV, got {fmt.SampleRate} Hz / {fmt.Channels} ch.",
                wavPath);
        }

        int estimatedSamples = (int)Math.Min(int.MaxValue, reader.SampleCount);
        var samples = new List<float>(Math.Max(estimatedSamples, 16000));

        if (fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 16)
        {
            byte[] byteBuffer = new byte[32768];
            int bytesRead;
            while ((bytesRead = reader.Read(byteBuffer, 0, byteBuffer.Length)) > 0)
            {
                int sampleCount = bytesRead / 2;
                for (int i = 0; i < sampleCount; i++)
                {
                    short pcm = BitConverter.ToInt16(byteBuffer, i * 2);
                    samples.Add(pcm / 32768f);
                }
            }

            return samples.ToArray();
        }

        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
        {
            byte[] byteBuffer = new byte[32768];
            int bytesRead;
            while ((bytesRead = reader.Read(byteBuffer, 0, byteBuffer.Length)) > 0)
            {
                int sampleCount = bytesRead / 4;
                for (int i = 0; i < sampleCount; i++)
                {
                    samples.Add(BitConverter.ToSingle(byteBuffer, i * 4));
                }
            }

            return samples.ToArray();
        }

        throw new MediaInvalidException(
            $"Unsupported WAV encoding {fmt.Encoding} ({fmt.BitsPerSample}-bit). Expected 16-bit PCM or 32-bit float.",
            wavPath);
    }
}
