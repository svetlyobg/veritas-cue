using System.Buffers.Binary;
using System.Text;
using VeritasCue.Core.Exceptions;

namespace VeritasCue.Transcription;

internal static class WavPcmReader
{
    public const int ExpectedSampleRate = 16_000;

    /// <summary>
    /// Reads a 16 kHz, mono, 16-bit PCM WAV file into normalized float samples in [-1, 1].
    /// </summary>
    public static float[] ReadMono16kFloatSamples(string wavPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);
        if (!File.Exists(wavPath))
        {
            throw new MediaInvalidException($"Audio WAV file not found: '{wavPath}'.");
        }

        byte[] bytes = File.ReadAllBytes(wavPath);
        if (bytes.Length < 44 ||
            Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF" ||
            Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE")
        {
            throw new MediaInvalidException($"File is not a valid RIFF/WAVE file: '{wavPath}'.");
        }

        int pos = 12;
        ushort audioFormat = 0;
        ushort channels = 0;
        int sampleRate = 0;
        ushort bitsPerSample = 0;
        int dataOffset = -1;
        int dataSize = 0;

        while (pos + 8 <= bytes.Length)
        {
            string chunkId = Encoding.ASCII.GetString(bytes, pos, 4);
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            int chunkDataStart = pos + 8;

            if (chunkSize < 0 || chunkDataStart + chunkSize > bytes.Length)
            {
                break;
            }

            if (chunkId == "fmt " && chunkSize >= 16)
            {
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunkDataStart, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunkDataStart + 2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(chunkDataStart + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(chunkDataStart + 14, 2));
            }
            else if (chunkId == "data")
            {
                dataOffset = chunkDataStart;
                dataSize = chunkSize;
                break;
            }

            // Chunks are word-aligned (even byte boundary)
            pos = chunkDataStart + chunkSize + (chunkSize & 1);
        }

        if (audioFormat != 1 || channels != 1 || sampleRate != ExpectedSampleRate || bitsPerSample != 16 || dataOffset < 0)
        {
            throw new MediaInvalidException(
                $"Expected 16 kHz mono 16-bit PCM WAV, got format={audioFormat}, ch={channels}, rate={sampleRate}, bits={bitsPerSample}.");
        }

        int sampleCount = dataSize / 2;
        float[] samples = new float[sampleCount];
        ReadOnlySpan<byte> pcm = bytes.AsSpan(dataOffset, sampleCount * 2);

        for (int i = 0; i < sampleCount; i++)
        {
            short s = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(i * 2, 2));
            samples[i] = s / 32768f;
        }

        return samples;
    }
}
