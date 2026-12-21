using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;

namespace VeritasCue.Acoustics;

public sealed record SpectrogramTileInfo(
    int Index,
    double StartSec,
    double EndSec,
    string FilePath);

/// <summary>
/// Precomputes 0–4 kHz log-magnitude spectrogram PNG tiles (16 kHz, 512-pt FFT, 160-sample hop)
/// in pure managed C# with zero external image dependencies (SPEC §7 M7.5 item 1).
/// </summary>
public static class SpectrogramGenerator
{
    public const int FftSize = 512;
    public const int HopSize = 160; // 10 ms at 16 kHz -> 100 frames/s
    public const int FrequencyBins = 128; // 0..4 kHz at 16 kHz (512-pt FFT => 31.25 Hz/bin, 128 bins = 4000 Hz)
    public const double TileDurationSec = 60.0;
    public const int FramesPerPixel = 5; // 20 px/s => 1200 px per 60 s tile
    public const double MaxFrequencyHz = 4000.0;

    private const double MinDb = -75.0;
    private const double MaxDb = -5.0;
    private static readonly float[] HannWindow = BuildHannWindow(FftSize);
    private static readonly uint[] CrcTable = BuildCrc32Table();

    public static string GetTileFileName(int tileIndex) =>
        string.Create(CultureInfo.InvariantCulture, $"spectrogram_{tileIndex:D4}.png");

    public static IReadOnlyList<SpectrogramTileInfo> GenerateTiles(
        float[] samples,
        string jobDirectory,
        int sampleRate = WavReader.ExpectedSampleRate)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobDirectory);

        if (samples.Length < FftSize || sampleRate <= 0)
        {
            return [];
        }

        Directory.CreateDirectory(jobDirectory);

        double totalDurationSec = samples.Length / (double)sampleRate;
        int tileCount = Math.Max(1, (int)Math.Ceiling(totalDurationSec / TileDurationSec));
        var tiles = new List<SpectrogramTileInfo>(tileCount);

        var re = new float[FftSize];
        var im = new float[FftSize];
        var binAccum = new float[FrequencyBins];

        for (int t = 0; t < tileCount; t++)
        {
            double tileStart = t * TileDurationSec;
            double tileEnd = Math.Min(totalDurationSec, (t + 1) * TileDurationSec);
            double tileDur = Math.Max(0.1, tileEnd - tileStart);

            int startSample = (int)Math.Floor(tileStart * sampleRate);
            int endSample = Math.Min(samples.Length, (int)Math.Ceiling(tileEnd * sampleRate));
            int totalFrames = Math.Max(1, (endSample - startSample - FftSize) / HopSize + 1);
            int width = Math.Max(1, (int)Math.Ceiling(totalFrames / (double)FramesPerPixel));
            int height = FrequencyBins;

            var rgb = new byte[width * height * 3];

            for (int x = 0; x < width; x++)
            {
                Array.Clear(binAccum);
                int fStart = x * FramesPerPixel;
                int fEnd = Math.Min(totalFrames, fStart + FramesPerPixel);
                int count = 0;

                for (int f = fStart; f < fEnd; f++)
                {
                    int offset = startSample + (f * HopSize);
                    if (offset + FftSize > samples.Length)
                    {
                        break;
                    }

                    for (int n = 0; n < FftSize; n++)
                    {
                        re[n] = samples[offset + n] * HannWindow[n];
                        im[n] = 0f;
                    }

                    FftInPlace(re, im);

                    for (int b = 0; b < FrequencyBins; b++)
                    {
                        float mag = MathF.Sqrt((re[b] * re[b]) + (im[b] * im[b])) / (FftSize * 0.5f);
                        binAccum[b] += mag;
                    }

                    count++;
                }

                float invCount = count > 0 ? 1f / count : 1f;
                for (int b = 0; b < FrequencyBins; b++)
                {
                    float avgMag = binAccum[b] * invCount;
                    double db = 20.0 * Math.Log10(avgMag + 1e-6);
                    double norm = Math.Clamp((db - MinDb) / (MaxDb - MinDb), 0.0, 1.0);

                    // Invert Y so 0 Hz is at bottom and 4 kHz is at top
                    int y = (height - 1) - b;
                    int idx = ((y * width) + x) * 3;
                    MapColor(norm, out rgb[idx], out rgb[idx + 1], out rgb[idx + 2]);
                }
            }

            string tilePath = Path.Combine(jobDirectory, GetTileFileName(t));
            WriteRgbPng(tilePath, width, height, rgb);
            tiles.Add(new SpectrogramTileInfo(t, tileStart, tileEnd, tilePath));
        }

        return tiles;
    }

    public static IReadOnlyList<SpectrogramTileInfo> FindExistingTiles(string jobDirectory, double totalDurationSec)
    {
        if (string.IsNullOrWhiteSpace(jobDirectory) || !Directory.Exists(jobDirectory) || totalDurationSec <= 0.0)
        {
            return [];
        }

        int expectedTiles = Math.Max(1, (int)Math.Ceiling(totalDurationSec / TileDurationSec));
        var tiles = new List<SpectrogramTileInfo>(expectedTiles);
        for (int t = 0; t < expectedTiles; t++)
        {
            string path = Path.Combine(jobDirectory, GetTileFileName(t));
            if (!File.Exists(path))
            {
                break;
            }

            double start = t * TileDurationSec;
            double end = Math.Min(totalDurationSec, (t + 1) * TileDurationSec);
            tiles.Add(new SpectrogramTileInfo(t, start, end, path));
        }

        return tiles;
    }

    private static void MapColor(double v, out byte r, out byte g, out byte b)
    {
        // Dark-theme magma-inspired palette: deep navy -> violet -> amber -> warm cream
        if (v < 0.25)
        {
            double t = v / 0.25;
            r = (byte)(14 + (38 * t));
            g = (byte)(16 + (12 * t));
            b = (byte)(26 + (56 * t));
        }
        else if (v < 0.55)
        {
            double t = (v - 0.25) / 0.30;
            r = (byte)(52 + (116 * t));
            g = (byte)(28 + (24 * t));
            b = (byte)(82 + (24 * t));
        }
        else if (v < 0.82)
        {
            double t = (v - 0.55) / 0.27;
            r = (byte)(168 + (74 * t));
            g = (byte)(52 + (96 * t));
            b = (byte)(106 - (56 * t));
        }
        else
        {
            double t = (v - 0.82) / 0.18;
            r = (byte)(242 + (13 * t));
            g = (byte)(148 + (94 * t));
            b = (byte)(50 + (140 * t));
        }
    }

    private static void FftInPlace(float[] re, float[] im)
    {
        int n = re.Length;
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }

            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            float ang = -2f * MathF.PI / len;
            float wLenRe = MathF.Cos(ang);
            float wLenIm = MathF.Sin(ang);

            for (int i = 0; i < n; i += len)
            {
                float wRe = 1f;
                float wIm = 0f;
                int half = len >> 1;
                for (int k = 0; k < half; k++)
                {
                    int uIdx = i + k;
                    int vIdx = uIdx + half;
                    float uRe = re[uIdx];
                    float uIm = im[uIdx];
                    float vRe = (re[vIdx] * wRe) - (im[vIdx] * wIm);
                    float vIm = (re[vIdx] * wIm) + (im[vIdx] * wRe);

                    re[uIdx] = uRe + vRe;
                    im[uIdx] = uIm + vIm;
                    re[vIdx] = uRe - vRe;
                    im[vIdx] = uIm - vIm;

                    float nextWRe = (wRe * wLenRe) - (wIm * wLenIm);
                    wIm = (wRe * wLenIm) + (wIm * wLenRe);
                    wRe = nextWRe;
                }
            }
        }
    }

    private static float[] BuildHannWindow(int size)
    {
        var w = new float[size];
        for (int i = 0; i < size; i++)
        {
            w[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (size - 1)));
        }

        return w;
    }

    internal static void WriteRgbPng(string path, int width, int height, byte[] rgb)
    {
        string tempPath = path + ".tmp";
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            // PNG signature
            fs.Write([137, 80, 78, 71, 13, 10, 26, 10]);

            // IHDR
            var ihdr = new byte[13];
            BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
            BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
            ihdr[8] = 8; // bit depth
            ihdr[9] = 2; // color type: Truecolor RGB
            ihdr[10] = 0; // compression
            ihdr[11] = 0; // filter
            ihdr[12] = 0; // interlace
            WriteChunk(fs, "IHDR", ihdr);

            // IDAT: filter byte 0 per scanline, compressed with ZLibStream
            using var idatMs = new MemoryStream();
            using (var zlib = new ZLibStream(idatMs, CompressionLevel.Fastest, leaveOpen: true))
            {
                int rowBytes = width * 3;
                for (int y = 0; y < height; y++)
                {
                    zlib.WriteByte(0); // filter type None
                    zlib.Write(rgb, y * rowBytes, rowBytes);
                }
            }

            WriteChunk(fs, "IDAT", idatMs.ToArray());
            WriteChunk(fs, "IEND", []);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBytes, data.Length);
        stream.Write(lenBytes);

        Span<byte> typeBytes = stackalloc byte[4];
        typeBytes[0] = (byte)type[0];
        typeBytes[1] = (byte)type[1];
        typeBytes[2] = (byte)type[2];
        typeBytes[3] = (byte)type[3];
        stream.Write(typeBytes);
        if (data.Length > 0)
        {
            stream.Write(data);
        }

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, typeBytes);
        crc = UpdateCrc(crc, data);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            crc = CrcTable[(crc ^ bytes[i]) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
