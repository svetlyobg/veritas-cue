using FluentAssertions;
using VeritasCue.Acoustics;
using Xunit;

namespace VeritasCue.Acoustics.Tests;

public sealed class WaveformAndSpectrogramTests
{
    [Fact]
    public void WaveformGenerator_SaveAndLoad_RoundTrips200PeaksPerSecond()
    {
        // 2 seconds of 440 Hz sine at 16 kHz
        int sampleCount = 32000;
        var samples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            samples[i] = 0.75f * MathF.Sin(2f * MathF.PI * 440f * i / 16000f);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "vcue_wf_" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(tempDir, WaveformGenerator.FileName);
            WaveformData generated = WaveformGenerator.GenerateAndSave(samples, path);
            WaveformData? loaded = WaveformGenerator.TryLoad(path);

            loaded.Should().NotBeNull();
            loaded!.PeaksPerSecond.Should().Be(200);
            loaded.PeakCount.Should().Be(400);
            loaded.DurationSec.Should().BeApproximately(2.0, 0.01);
            loaded.MaxPeaks[50].Should().BeGreaterThan(0.7f);
            loaded.MinPeaks[50].Should().BeLessThan(-0.7f);
            generated.PeakCount.Should().Be(loaded.PeakCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SpectrogramGenerator_GeneratesValidPngTiles()
    {
        // 3 seconds of 1000 Hz sine at 16 kHz
        var samples = new float[48000];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = 0.5f * MathF.Sin(2f * MathF.PI * 1000f * i / 16000f);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "vcue_spec_" + Guid.NewGuid().ToString("N"));
        try
        {
            IReadOnlyList<SpectrogramTileInfo> tiles = SpectrogramGenerator.GenerateTiles(samples, tempDir);
            tiles.Should().ContainSingle();
            File.Exists(tiles[0].FilePath).Should().BeTrue();

            byte[] bytes = File.ReadAllBytes(tiles[0].FilePath);
            bytes.Length.Should().BeGreaterThan(100);
            // Valid PNG signature
            bytes[0..8].Should().Equal([137, 80, 78, 71, 13, 10, 26, 10]);

            IReadOnlyList<SpectrogramTileInfo> found = SpectrogramGenerator.FindExistingTiles(tempDir, 3.0);
            found.Should().ContainSingle();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
