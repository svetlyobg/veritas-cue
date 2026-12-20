using FluentAssertions;
using Microsoft.Extensions.Options;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Settings;
using VeritasCue.Media;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class MediaUnitTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=jNQXAC9IVRw&list=PL12345&t=5s", "jNQXAC9IVRw", false)]
    [InlineData("https://youtu.be/jNQXAC9IVRw?list=RD123", "jNQXAC9IVRw", false)]
    [InlineData("https://m.youtube.com/shorts/abcDEF12345", "abcDEF12345", false)]
    public void YtDlpService_ValidateAndSanitizeYouTubeUrl_StripsListAndExtractsId(
        string rawUrl,
        string expectedVideoId,
        bool shouldContainList)
    {
        (string sanitized, string? videoId) = YtDlpService.ValidateAndSanitizeYouTubeUrl(rawUrl);

        videoId.Should().Be(expectedVideoId);
        sanitized.Contains("list=", StringComparison.OrdinalIgnoreCase).Should().Be(shouldContainList);
    }

    [Fact]
    public void YtDlpService_ValidateAndSanitizeYouTubeUrl_RejectsNonYouTubeHost()
    {
        Action act = () => YtDlpService.ValidateAndSanitizeYouTubeUrl("https://example.com/watch?v=123");
        act.Should().Throw<MediaInvalidException>();
    }

    [Theory]
    [InlineData("ERROR: Sign in to confirm you're not a bot", "sign-in")]
    [InlineData("ERROR: Private video", "private")]
    [InlineData("ERROR: Video unavailable", "unavailable")]
    [InlineData("ERROR: HTTP Error 429: Too Many Requests", "429")]
    public void YtDlpService_MapYtDlpError_MapsKnownErrors(string stderr, string expectedFragment)
    {
        VeritasCueException ex = YtDlpService.MapYtDlpError(1, stderr);
        ex.Should().BeOfType<MediaInvalidException>();
        ex.UserMessage.Should().ContainEquivalentOf(expectedFragment);
    }

    [Fact]
    public async Task MediaAcquirer_RejectsUnsupportedExtension()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"vcue-test-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(tempFile, "not a video");
        try
        {
            var locator = new ToolLocator(Options.Create(new ToolOptions()));
            var acquirer = new MediaAcquirer(new YtDlpService(locator));

            Func<Task> act = () => acquirer.AcquireAsync(tempFile, Path.GetTempPath());
            await act.Should().ThrowAsync<MediaInvalidException>()
                .WithMessage("*Unsupported file extension*");
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void FfprobeService_ParseProbeJson_ParsesVideoAndAudioStreams()
    {
        const string sampleJson = """
        {
          "format": { "duration": "12.3456" },
          "streams": [
            {
              "codec_type": "video",
              "codec_name": "h264",
              "width": 1280,
              "height": 720,
              "avg_frame_rate": "30000/1001"
            },
            {
              "codec_type": "audio",
              "codec_name": "aac",
              "sample_rate": "48000",
              "channels": 2
            }
          ]
        }
        """;

        MediaProbe probe = FfprobeService.ParseProbeJson(sampleJson);

        probe.DurationSec.Should().Be(12.346);
        probe.HasVideo.Should().BeTrue();
        probe.HasAudio.Should().BeTrue();
        probe.VideoCodec.Should().Be("h264");
        probe.Width.Should().Be(1280);
        probe.Height.Should().Be(720);
        probe.Fps.Should().BeApproximately(29.97, 0.01);
        probe.AudioCodec.Should().Be("aac");
        probe.AudioSampleRate.Should().Be(48000);
        probe.AudioChannels.Should().Be(2);
    }
}
