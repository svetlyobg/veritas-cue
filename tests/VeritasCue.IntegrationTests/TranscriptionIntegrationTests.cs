using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Options;
using VeritasCue.Core.Common;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Settings;
using VeritasCue.Media;
using VeritasCue.Transcription;
using Xunit;
using Xunit.Abstractions;

namespace VeritasCue.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class TranscriptionIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "veritas-cue-trn-" + Guid.NewGuid().ToString("N"));

    private readonly ToolLocator _toolLocator;

    public TranscriptionIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_tempRoot);
        _toolLocator = new ToolLocator(Options.Create(new ToolOptions()));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task WhisperTranscriber_TranscribesSynthesizedEnglishSpeech_AndProducesWordTimestamps()
    {
        string rawTtsWav = Path.Combine(_tempRoot, "en-tts.wav");
        string mp4Path = Path.Combine(_tempRoot, "en-sample.mp4");

        // Synthesize English speech using built-in Windows SAPI (no external deps)
        await SynthesizeWindowsSpeechWavAsync(
            rawTtsWav,
            "Hello, this is a short verification test of the transcription pipeline in English.");
        await WrapWavIntoMp4Async(rawTtsWav, mp4Path);

        using var factoryProvider = new WhisperFactoryProvider();
        var transcriber = new WhisperTranscriber(factoryProvider, _toolLocator);
        var jobStore = new JobStore(Path.Combine(_tempRoot, "jobs"));
        var pipeline = new AnalysisPipeline(
            new MediaAcquirer(new YtDlpService(_toolLocator)),
            new FfprobeService(_toolLocator),
            new FfmpegService(_toolLocator),
            jobStore,
            transcriber,
            _toolLocator);

        var settings = new AnalysisSettings(
            LanguageMode: LanguageMode.AutoCodeSwitch,
            WhisperModel: "ggml-large-v3-turbo-q5_0.bin",
            Denoise: false,
            EnableVision: false,
            EnableLlm: false,
            BaselineSec: 30.0,
            SubjectRanges: null,
            Llm: null,
            Thresholds: new Thresholds());

        var sw = Stopwatch.StartNew();
        TranscriptionPipelineResult result = await pipeline.RunThroughTranscriptionAsync(mp4Path, settings);
        sw.Stop();

        _output.WriteLine($"Transcription took {sw.Elapsed.TotalSeconds:0.00}s, lang={result.Transcript.DetectedLanguage}");
        foreach (TranscriptSegment seg in result.Transcript.Segments)
        {
            _output.WriteLine($"[{seg.StartSec:0.00}-{seg.EndSec:0.00}] ({seg.Language}) {seg.Text}");
        }

        result.Transcript.DetectedLanguage.Should().Be(LanguageCode.En);
        result.Transcript.Segments.Should().NotBeEmpty();
        string fullText = string.Join(' ', result.Transcript.Segments.Select(s => s.Text));
        fullText.Should().ContainEquivalentOf("verification");
        fullText.Should().ContainEquivalentOf("English");

        result.Transcript.Segments.SelectMany(s => s.Words).Should().NotBeEmpty();
        File.Exists(result.TranscriptJsonPath).Should().BeTrue();

        string srtPath = Path.Combine(result.JobDirectory, "transcript.srt");
        await SrtWriter.WriteAsync(result.Transcript, srtPath);
        File.Exists(srtPath).Should().BeTrue();
    }

    [Theory]
    [InlineData("bg.mp4", LanguageCode.Bg)]
    [InlineData("en.webm", LanguageCode.En)]
    public async Task RealSamples_AutoCodeSwitch_VerifiesLanguageTokensAndRtf(string sampleFileName, LanguageCode expectedLanguage)
    {
        string? repoRoot = FindRepoRoot();
        string? samplePath = repoRoot is null ? null : Path.Combine(repoRoot, "samples", sampleFileName);
        if (samplePath is null || !File.Exists(samplePath))
        {
            _output.WriteLine($"Skipping real sample test: samples/{sampleFileName} not found.");
            return;
        }

        using var factoryProvider = new WhisperFactoryProvider();
        var transcriber = new WhisperTranscriber(factoryProvider, _toolLocator);
        var jobStore = new JobStore(Path.Combine(_tempRoot, "jobs"));
        var pipeline = new AnalysisPipeline(
            new MediaAcquirer(new YtDlpService(_toolLocator)),
            new FfprobeService(_toolLocator),
            new FfmpegService(_toolLocator),
            jobStore,
            transcriber,
            _toolLocator);

        var settings = new AnalysisSettings(
            LanguageMode: LanguageMode.AutoCodeSwitch,
            WhisperModel: "ggml-large-v3-turbo-q5_0.bin",
            Denoise: false,
            EnableVision: false,
            EnableLlm: false,
            BaselineSec: 30.0,
            SubjectRanges: null,
            Llm: null,
            Thresholds: new Thresholds());

        TranscriptionPipelineResult result = await pipeline.RunThroughTranscriptionAsync(samplePath, settings);
        TranscriptionDiagnostics? diag = transcriber.LastDiagnostics;

        diag.Should().NotBeNull();
        _output.WriteLine($"Sample: {sampleFileName}");
        _output.WriteLine($"  DetectedLanguage:             {result.Transcript.DetectedLanguage}");
        _output.WriteLine($"  LanguageShare:                {string.Join(", ", result.Transcript.LanguageShare.Select(kv => $"{kv.Key}={kv.Value:0.####}"))}");
        _output.WriteLine($"  CodeSwitchingDetected:        {result.Transcript.CodeSwitchingDetected}");
        _output.WriteLine($"  Segments / Words:             {result.Transcript.Segments.Count} / {result.Transcript.Segments.Sum(s => s.Words.Count)}");
        _output.WriteLine($"  RawTokens / U+FFFD Tokens:    {diag!.TotalRawTokens} / {diag.RawTokensWithReplacementChar}");
        _output.WriteLine($"  WordAssembler Utf8Fallbacks:  {diag.Utf8FallbackSegments} / {diag.TotalSegments}");
        _output.WriteLine($"  AudioDur / TranscribeSec/RTF: {diag.AudioDurationSec:0.00}s / {diag.ElapsedSec:0.00}s / {diag.RealTimeFactor:0.000}x");

        result.Transcript.DetectedLanguage.Should().Be(expectedLanguage);
        result.Transcript.LanguageShare.Should().ContainKey(expectedLanguage);
        result.Transcript.LanguageShare[expectedLanguage].Should().BeGreaterThanOrEqualTo(0.90);
        result.Transcript.Segments.Should().NotBeEmpty();

        foreach (TranscriptSegment seg in result.Transcript.Segments)
        {
            seg.Text.Should().NotContain("\uFFFD");
            seg.Words.Should().NotBeEmpty();
            double prevStart = -1;
            foreach (TranscriptWord word in seg.Words)
            {
                word.Text.Should().NotContain("\uFFFD");
                word.StartSec.Should().BeGreaterThanOrEqualTo(prevStart);
                word.EndSec.Should().BeGreaterThanOrEqualTo(word.StartSec);
                prevStart = word.StartSec;
            }
        }
    }

    private static string? FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VeritasCue.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static async Task SynthesizeWindowsSpeechWavAsync(string wavPath, string text)
    {
        string psScript =
            $"Add-Type -AssemblyName System.Speech; " +
            $"$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
            $"$s.SetOutputToWaveFile('{wavPath.Replace("'", "''")}'); " +
            $"$s.Speak('{text.Replace("'", "''")}'); " +
            $"$s.Dispose();";

        ProcessRunResult res = await ProcessRunner.RunAsync(new ProcessRunRequest(
            "powershell.exe",
            ["-NoProfile", "-Command", psScript],
            Timeout: TimeSpan.FromSeconds(30)));

        res.ExitCode.Should().Be(0, $"SAPI TTS failed: {res.StandardErrorTail}");
        File.Exists(wavPath).Should().BeTrue();
    }

    private async Task WrapWavIntoMp4Async(string wavPath, string mp4Path)
    {
        string ffmpegPath = _toolLocator.FindTool("ffmpeg");
        ProcessRunResult res = await ProcessRunner.RunAsync(new ProcessRunRequest(
            ffmpegPath,
            [
                "-hide_banner", "-nostdin", "-y",
                "-f", "lavfi", "-i", "color=c=black:s=320x240:r=15",
                "-i", wavPath,
                "-c:v", "libx264", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-shortest",
                mp4Path,
            ],
            Timeout: TimeSpan.FromSeconds(30)));

        res.ExitCode.Should().Be(0, $"ffmpeg wrap failed: {res.StandardErrorTail}");
    }
}
