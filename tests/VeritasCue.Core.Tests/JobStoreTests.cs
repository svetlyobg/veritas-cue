using FluentAssertions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Serialization;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class JobStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "veritas-cue-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ComputeJobId_DependsOnSourceIdentityOnly()
    {
        string sourceA = JobStore.ComputeUrlSourceIdentity("dQw4w9WgXcQ");
        string sourceB = JobStore.ComputeUrlSourceIdentity("jNQXAC9IVRw");

        string id1 = JobStore.ComputeJobId(sourceA);
        string id2 = JobStore.ComputeJobId(sourceA);
        string id3 = JobStore.ComputeJobId(sourceB);

        id1.Should().HaveLength(16);
        id1.Should().MatchRegex("^[0-9a-f]{16}$");
        id1.Should().Be(id2);
        id1.Should().NotBe(id3);
    }

    [Fact]
    public void ComputeStageSettingsHash_ChangingLlm_DoesNotInvalidateAcquireProbeOrExtractAudio()
    {
        AnalysisSettings baseSettings = CreateSettings();
        AnalysisSettings changedLlm = baseSettings with
        {
            Llm = new LlmSettingsSnapshot("ollama", "http://localhost:11434", "qwen3:14b", 0.0, 8192),
        };

        JobStore.ComputeStageSettingsHash(PipelineStage.Acquire, changedLlm)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Acquire, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Probe, changedLlm)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Probe, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.ExtractAudio, changedLlm)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.ExtractAudio, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Transcribe, changedLlm)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Transcribe, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, changedLlm)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Vision, changedLlm)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Vision, baseSettings));

        // Linguistics & Fusion MUST change
        JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, changedLlm)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, changedLlm)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, baseSettings));
    }

    [Fact]
    public void ComputeStageSettingsHash_ChangingDenoise_InvalidatesExtractAudioAndDownstream()
    {
        AnalysisSettings baseSettings = CreateSettings();
        AnalysisSettings changedDenoise = baseSettings with { Denoise = !baseSettings.Denoise };

        // Acquire and Probe do not depend on Denoise
        JobStore.ComputeStageSettingsHash(PipelineStage.Acquire, changedDenoise)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Acquire, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Probe, changedDenoise)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Probe, baseSettings));

        // ExtractAudio and all downstream stages MUST change
        JobStore.ComputeStageSettingsHash(PipelineStage.ExtractAudio, changedDenoise)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.ExtractAudio, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Transcribe, changedDenoise)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Transcribe, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Diarize, changedDenoise)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Diarize, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, changedDenoise)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Vision, changedDenoise)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Vision, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, changedDenoise)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, changedDenoise)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, baseSettings));
    }

    [Fact]
    public void ComputeStageSettingsHash_ChangingSubjectSpeaker_DoesNotInvalidateTranscribeOrDiarize()
    {
        AnalysisSettings baseSettings = CreateSettings() with { SubjectSpeaker = "S1" };
        AnalysisSettings changedSubject = baseSettings with { SubjectSpeaker = "S2" };

        // Stages 0..3b MUST NOT be invalidated
        JobStore.ComputeStageSettingsHash(PipelineStage.Acquire, changedSubject)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Acquire, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Probe, changedSubject)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Probe, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.ExtractAudio, changedSubject)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.ExtractAudio, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Transcribe, changedSubject)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Transcribe, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Diarize, changedSubject)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Diarize, baseSettings));

        // Stages 4..7 MUST be invalidated
        JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, changedSubject)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Vision, changedSubject)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Vision, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, changedSubject)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, changedSubject)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, baseSettings));
    }

    [Fact]
    public async Task WriteArtifactAsync_WritesAtomicallyWithoutBomOrLeftoverTempFiles()
    {
        var store = new JobStore(_tempRoot);
        const string jobId = "0123456789abcdef";
        var manifest = new JobManifest(
            VeritasJson.SchemaVersion,
            jobId,
            "Интервю.mp4",
            "abc123",
            [
                new StageRecord(PipelineStage.Acquire, StageStatus.Completed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "source.json", "h1", null),
            ]);

        await store.SaveManifestAsync(jobId, manifest);

        string jobDir = store.GetJobDirectory(jobId);
        Directory.GetFiles(jobDir, "*.tmp").Should().BeEmpty();

        string manifestPath = Path.Combine(jobDir, JobStore.ManifestFileName);
        byte[] rawBytes = await File.ReadAllBytesAsync(manifestPath);
        rawBytes.Take(3).Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF });

        JobManifest? loaded = await store.LoadManifestAsync(jobId);
        loaded.Should().NotBeNull();
        loaded!.JobId.Should().Be(jobId);
        loaded.Input.Should().Be("Интервю.mp4");
        loaded.Stages.Should().HaveCount(1);
    }

    private static AnalysisSettings CreateSettings()
    {
        return new AnalysisSettings(
            LanguageMode: LanguageMode.AutoCodeSwitch,
            WhisperModel: "ggml-large-v3-turbo-q5_0.bin",
            Denoise: false,
            EnableVision: false,
            EnableLlm: true,
            BaselineSec: 30.0,
            SubjectRanges: null,
            Llm: new LlmSettingsSnapshot("ollama", "http://localhost:11434", "gemma3:12b", 0.0, 8192),
            Thresholds: new Thresholds());
    }
}
