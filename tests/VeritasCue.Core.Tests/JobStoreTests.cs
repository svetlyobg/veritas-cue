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
    public void ComputeJobId_IsDeterministicAndSensitiveToSettings()
    {
        var settingsA = new AnalysisSettings(
            LanguageMode.AutoCodeSwitch,
            "ggml-large-v3-turbo-q5_0.bin",
            Denoise: false,
            EnableVision: false,
            EnableLlm: true,
            BaselineSec: 30.0,
            SubjectRanges: null,
            Llm: null,
            Thresholds: new Thresholds());

        var settingsB = settingsA with { Denoise = true };
        string sourceId = JobStore.ComputeUrlSourceIdentity("dQw4w9WgXcQ");

        string id1 = JobStore.ComputeJobId(sourceId, settingsA);
        string id2 = JobStore.ComputeJobId(sourceId, settingsA);
        string id3 = JobStore.ComputeJobId(sourceId, settingsB);

        id1.Should().HaveLength(16);
        id1.Should().MatchRegex("^[0-9a-f]{16}$");
        id1.Should().Be(id2);
        id1.Should().NotBe(id3);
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
}
