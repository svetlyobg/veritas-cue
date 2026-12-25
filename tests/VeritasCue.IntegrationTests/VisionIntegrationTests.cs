using FluentAssertions;
using Microsoft.Extensions.Options;
using OpenCvSharp;
using VeritasCue.Core.Models;
using VeritasCue.Core.Settings;
using VeritasCue.Media;
using VeritasCue.Vision;
using Xunit;

namespace VeritasCue.IntegrationTests;

public sealed class VisionIntegrationTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task VisionAnalyzer_RunsEndToEndWithYuNetAndLbfModelsOnSyntheticClip()
    {
        var locator = new ToolLocator(Options.Create(new ToolOptions()));
        string? yunet = locator.TryFindModel(VisionOptions.DefaultFaceDetectorModel);
        string? lbf = locator.TryFindModel(VisionOptions.DefaultLandmarkModel);

        yunet.Should().NotBeNull("YuNet model should be installed by setup.ps1");
        lbf.Should().NotBeNull("FacemarkLBF model should be installed by setup.ps1");

        string tempDir = Path.Combine(Path.GetTempPath(), $"vcue-vision-int-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string videoPath = Path.Combine(tempDir, "synthetic-clip.avi");

        try
        {
            using (var writer = new VideoWriter(videoPath, FourCC.MJPG, 10.0, new Size(320, 240)))
            {
                writer.IsOpened().Should().BeTrue();
                using var frame = new Mat(240, 320, MatType.CV_8UC3, new Scalar(40, 40, 40));
                for (int i = 0; i < 20; i++)
                {
                    writer.Write(frame);
                }
            }

            var analyzer = new VisionAnalyzer(locator, Options.Create(new VisionOptions { SampleFps = 5.0 }));
            var settings = new AnalysisSettings(
                LanguageMode.AutoCodeSwitch,
                "ggml-large-v3-turbo-q5_0.bin",
                Denoise: false,
                EnableVision: true,
                EnableLlm: false,
                BaselineSec: 30.0,
                SubjectRanges: null,
                Llm: null,
                Thresholds: new Thresholds());

            VisionAnalysis result = await analyzer.AnalyzeAsync(videoPath, acousticBaseline: null, settings);

            result.SampleFps.Should().BeApproximately(5.0, 0.5);
            result.Samples.Should().NotBeEmpty();
            result.FaceCoverage.Should().Be(0.0);
            result.Quality.Should().Contain(QualityFlag.NoFace);
            result.QualityNotes.Should().Contain(VisionCueDetector.InsufficientFaceNote);
            result.Cues.Should().BeEmpty();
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
