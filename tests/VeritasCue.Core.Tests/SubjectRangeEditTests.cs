using System.Text.Json;
using FluentAssertions;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Serialization;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class SubjectRangeEditTests
{
    [Fact]
    public void MergeRange_MergesOverlappingAndTouchingAndSortsDisjoint()
    {
        IReadOnlyList<TimeRange> ranges = [];
        ranges = SubjectRangeEditApplier.MergeRange(ranges, new TimeRange(10.0, 20.0));
        ranges = SubjectRangeEditApplier.MergeRange(ranges, new TimeRange(30.0, 40.0));
        // Touching right edge of [10, 20]
        ranges = SubjectRangeEditApplier.MergeRange(ranges, new TimeRange(20.0, 25.0));
        // Reversed endpoints overlapping [25..30] bridge
        ranges = SubjectRangeEditApplier.MergeRange(ranges, new TimeRange(32.0, 24.0));
        // Disjoint earlier range
        ranges = SubjectRangeEditApplier.MergeRange(ranges, new TimeRange(1.0, 4.0));

        ranges.Should().BeEquivalentTo(
            [
                new TimeRange(1.0, 4.0),
                new TimeRange(10.0, 40.0),
            ],
            options => options.WithStrictOrdering());
    }

    [Fact]
    public void SubtractRange_SplitsMiddleTrimsEdgesAndDropsFullyCovered()
    {
        IReadOnlyList<TimeRange> initial =
        [
            new TimeRange(0.0, 10.0),
            new TimeRange(20.0, 40.0),
            new TimeRange(50.0, 60.0),
        ];

        // Split middle of [20, 40] -> [20, 25] and [35, 40]
        IReadOnlyList<TimeRange> afterSplit = SubjectRangeEditApplier.SubtractRange(initial, new TimeRange(25.0, 35.0));
        afterSplit.Should().BeEquivalentTo(
            [
                new TimeRange(0.0, 10.0),
                new TimeRange(20.0, 25.0),
                new TimeRange(35.0, 40.0),
                new TimeRange(50.0, 60.0),
            ],
            options => options.WithStrictOrdering());

        // Trim right of [0, 10], drop [20, 25], trim left of [35, 40]
        IReadOnlyList<TimeRange> afterTrim = SubjectRangeEditApplier.SubtractRange(afterSplit, new TimeRange(8.0, 37.0));
        afterTrim.Should().BeEquivalentTo(
            [
                new TimeRange(0.0, 8.0),
                new TimeRange(37.0, 40.0),
                new TimeRange(50.0, 60.0),
            ],
            options => options.WithStrictOrdering());
    }

    [Fact]
    public void Apply_ReplaysMarkUnmarkClearAndSupportsUndo()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var edits = new List<SubjectRangeEdit>
        {
            new(SubjectRangeEditKind.Mark, t0, 5.0, 25.0),
            new(SubjectRangeEditKind.Unmark, t0.AddSeconds(1), 10.0, 15.0),
            new(SubjectRangeEditKind.Clear, t0.AddSeconds(2)),
        };

        SubjectRangeEditApplier.Apply(edits).Should().BeEmpty();

        // Undo Clear -> restores split ranges
        edits.RemoveAt(edits.Count - 1);
        SubjectRangeEditApplier.Apply(edits).Should().BeEquivalentTo(
            [
                new TimeRange(5.0, 10.0),
                new TimeRange(15.0, 25.0),
            ],
            options => options.WithStrictOrdering());

        // Undo Unmark -> restores single [5, 25]
        edits.RemoveAt(edits.Count - 1);
        SubjectRangeEditApplier.Apply(edits).Should().ContainSingle()
            .Which.Should().Be(new TimeRange(5.0, 25.0));
    }

    [Fact]
    public void SubjectRangeEditLog_RoundTripsJson()
    {
        var log = new SubjectRangeEditLog(
            VeritasJson.SchemaVersion,
            [
                new SubjectRangeEdit(SubjectRangeEditKind.Mark, DateTimeOffset.UnixEpoch, 2.5, 14.25),
                new SubjectRangeEdit(SubjectRangeEditKind.Unmark, DateTimeOffset.UnixEpoch.AddSeconds(5), 6.0, 8.0),
            ]);

        string json = JsonSerializer.Serialize(log, VeritasJson.Context.SubjectRangeEditLog);
        SubjectRangeEditLog? loaded = JsonSerializer.Deserialize(json, VeritasJson.Context.SubjectRangeEditLog);

        loaded.Should().NotBeNull();
        loaded!.Edits.Should().HaveCount(2);
        SubjectRangeEditApplier.Apply(loaded.Edits).Should().BeEquivalentTo(
            [
                new TimeRange(2.5, 6.0),
                new TimeRange(8.0, 14.25),
            ],
            options => options.WithStrictOrdering());
    }

    [Fact]
    public void ComputeStageSettingsHash_ChangingSubjectRanges_InvalidatesOnlyDownstreamStages()
    {
        AnalysisSettings baseSettings = new(
            LanguageMode: LanguageMode.AutoCodeSwitch,
            WhisperModel: "ggml-large-v3-turbo-q5_0.bin",
            Denoise: false,
            EnableVision: true,
            EnableLlm: true,
            BaselineSec: 30.0,
            SubjectRanges: null,
            Llm: new LlmSettingsSnapshot("ollama", "http://localhost:11434", "qwen3.5:4b", 0.0, 8192),
            Thresholds: new Thresholds());

        AnalysisSettings withRanges = baseSettings with
        {
            SubjectRanges = [new TimeRange(5.0, 25.0), new TimeRange(40.0, 60.0)],
        };

        // Stages 0..3b MUST NOT be invalidated
        JobStore.ComputeStageSettingsHash(PipelineStage.Acquire, withRanges)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Acquire, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Probe, withRanges)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Probe, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.ExtractAudio, withRanges)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.ExtractAudio, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Transcribe, withRanges)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Transcribe, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Diarize, withRanges)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Diarize, baseSettings));

        // Stages 4..7 MUST be invalidated
        JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, withRanges)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Vision, withRanges)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Vision, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, withRanges)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, baseSettings));
        JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, withRanges)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, baseSettings));
    }
}
