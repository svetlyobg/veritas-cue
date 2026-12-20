using FluentAssertions;
using Microsoft.Extensions.Options;
using VeritasCue.Core.Common;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Settings;
using VeritasCue.Media;
using Xunit;

namespace VeritasCue.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class MediaIntegrationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "veritas-cue-int-" + Guid.NewGuid().ToString("N"));

    private readonly ToolLocator _toolLocator;
    private readonly FfprobeService _probe;
    private readonly FfmpegService _ffmpeg;
    private readonly MediaAcquirer _acquirer;

    public MediaIntegrationTests()
    {
        Directory.CreateDirectory(_tempRoot);
        _toolLocator = new ToolLocator(Options.Create(new ToolOptions()));
        _probe = new FfprobeService(_toolLocator);
        _ffmpeg = new FfmpegService(_toolLocator);
        _acquirer = new MediaAcquirer(new YtDlpService(_toolLocator));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task MediaPipeline_ProcessesCyrillicFilenameMp4_AndExtracts16kMonoWav()
    {
        string cyrillicMp4 = Path.Combine(_tempRoot, "интервю тест.mp4");
        await CreateSyntheticMp4Async(cyrillicMp4, includeAudio: true);

        var jobStore = new JobStore(Path.Combine(_tempRoot, "jobs"));
        var pipeline = new AnalysisPipeline(_acquirer, _probe, _ffmpeg, jobStore);
        AnalysisSettings settings = CreateSettings(denoise: true);

        MediaPipelineResult firstRun = await pipeline.RunMediaStagesAsync(cyrillicMp4, settings);

        firstRun.Source.Kind.Should().Be(SourceKind.LocalFile);
        firstRun.Probe.HasVideo.Should().BeTrue();
        firstRun.Probe.HasAudio.Should().BeTrue();
        firstRun.Probe.DurationSec.Should().BeGreaterThan(0.5);
        File.Exists(firstRun.Audio.RawWavPath).Should().BeTrue();
        File.Exists(firstRun.Audio.DenoisedWavPath).Should().BeTrue();

        MediaProbe wavProbe = await _probe.ProbeAsync(firstRun.Audio.RawWavPath);
        wavProbe.HasAudio.Should().BeTrue();
        wavProbe.HasVideo.Should().BeFalse();
        wavProbe.AudioSampleRate.Should().Be(16000);
        wavProbe.AudioChannels.Should().Be(1);
        wavProbe.AudioCodec.Should().Be("pcm_s16le");

        // Second run should resume cleanly from JobStore
        MediaPipelineResult secondRun = await pipeline.RunMediaStagesAsync(cyrillicMp4, settings);
        secondRun.JobId.Should().Be(firstRun.JobId);
        secondRun.Audio.RawWavPath.Should().Be(firstRun.Audio.RawWavPath);
    }

    [Fact]
    public async Task MediaPipeline_FileWithoutAudio_ThrowsNoAudioStreamException()
    {
        string silentVideoMp4 = Path.Combine(_tempRoot, "video-only.mp4");
        await CreateSyntheticMp4Async(silentVideoMp4, includeAudio: false);

        var jobStore = new JobStore(Path.Combine(_tempRoot, "jobs"));
        var pipeline = new AnalysisPipeline(_acquirer, _probe, _ffmpeg, jobStore);
        AnalysisSettings settings = CreateSettings(denoise: false);

        Func<Task> act = () => pipeline.RunMediaStagesAsync(silentVideoMp4, settings);
        await act.Should().ThrowAsync<NoAudioStreamException>();
    }

    private async Task CreateSyntheticMp4Async(string outputPath, bool includeAudio)
    {
        string ffmpegPath = _toolLocator.FindTool("ffmpeg");
        var args = new List<string>
        {
            "-hide_banner",
            "-nostdin",
            "-y",
            "-f", "lavfi",
            "-i", "color=c=black:s=320x240:r=15:d=1.5",
        };

        if (includeAudio)
        {
            args.AddRange(["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100:duration=1.5"]);
            args.AddRange(["-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest"]);
        }
        else
        {
            args.AddRange(["-c:v", "libx264", "-pix_fmt", "yuv420p", "-an"]);
        }

        args.Add(outputPath);

        ProcessRunResult result = await ProcessRunner.RunAsync(new ProcessRunRequest(ffmpegPath, args));
        result.ExitCode.Should().Be(0, $"ffmpeg failed to create synthetic fixture: {result.StandardErrorTail}");
    }

    private static AnalysisSettings CreateSettings(bool denoise)
    {
        return new AnalysisSettings(
            LanguageMode: LanguageMode.AutoCodeSwitch,
            WhisperModel: "ggml-large-v3-turbo-q5_0.bin",
            Denoise: denoise,
            EnableVision: false,
            EnableLlm: false,
            BaselineSec: 30.0,
            SubjectRanges: null,
            Llm: null,
            Thresholds: new Thresholds());
    }
}
