using System.Text.Json;
using FluentAssertions;
using VeritasCue.Core.Diarization;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Serialization;
using VeritasCue.Diarization;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class SpeakerEditTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 20, 20, 0, 0, TimeSpan.Zero);

    private static (Transcript BaseTranscript, DiarizationResult BaseDiarization) BuildBaseFixture()
    {
        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.En,
            new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 },
            CodeSwitchingDetected: false,
            ModelName: "synthetic",
            Segments:
            [
                new TranscriptSegment(
                    "s0001",
                    0.0,
                    4.0,
                    "Hello everyone welcome today",
                    LanguageCode.En,
                    0.95f,
                    0.01f,
                    [
                        new TranscriptWord("s0001w001", "Hello", 0.0, 1.0, 0.96f),
                        new TranscriptWord("s0001w002", "everyone", 1.0, 2.0, 0.95f),
                        new TranscriptWord("s0001w003", "welcome", 2.0, 3.0, 0.94f),
                        new TranscriptWord("s0001w004", "today", 3.0, 4.0, 0.95f),
                    ]),
                new TranscriptSegment(
                    "s0002",
                    5.0,
                    9.0,
                    "Thanks for having me",
                    LanguageCode.En,
                    0.94f,
                    0.01f,
                    [
                        new TranscriptWord("s0002w001", "Thanks", 5.0, 6.0, 0.94f),
                        new TranscriptWord("s0002w002", "for", 6.0, 7.0, 0.93f),
                        new TranscriptWord("s0002w003", "having", 7.0, 8.0, 0.95f),
                        new TranscriptWord("s0002w004", "me", 8.0, 9.0, 0.94f),
                    ]),
                new TranscriptSegment(
                    "s0003",
                    10.0,
                    13.0,
                    "Let us review the report",
                    LanguageCode.En,
                    0.92f,
                    0.01f,
                    [
                        new TranscriptWord("s0003w001", "Let", 10.0, 10.6, 0.92f),
                        new TranscriptWord("s0003w002", "us", 10.6, 11.2, 0.92f),
                        new TranscriptWord("s0003w003", "review", 11.2, 12.0, 0.92f),
                        new TranscriptWord("s0003w004", "the", 12.0, 12.4, 0.92f),
                        new TranscriptWord("s0003w005", "report", 12.4, 13.0, 0.92f),
                    ]),
            ]);

        var diarization = new DiarizationResult(
            VeritasJson.SchemaVersion,
            Enabled: true,
            NumSpeakers: 3,
            NumSpeakersWasGiven: false,
            SubjectSpeaker: "S2",
            Speakers:
            [
                new SpeakerInfo("S1", null, 4.0, 1, 120.0),
                new SpeakerInfo("S2", null, 4.0, 1, 185.0),
                new SpeakerInfo("S3", null, 3.0, 1, 125.0),
            ],
            Turns:
            [
                new SpeakerTurn("S1", 0.0, 4.0),
                new SpeakerTurn("S2", 5.0, 9.0),
                new SpeakerTurn("S3", 10.0, 13.0),
            ],
            OverlapSec: 0.0,
            Quality: [QualityFlag.Ok]);

        return (transcript, diarization);
    }

    [Fact]
    public void LabelEdit_UpdatesSpeakerLabel_WithoutChangingTurnsOrStructuralHash()
    {
        (Transcript baseTrn, DiarizationResult baseDia) = BuildBaseFixture();
        var edits = new List<SpeakerEdit>
        {
            new(SpeakerEditKind.Label, FixedUtc, SpeakerId: "S1", Label: "Host"),
            new(SpeakerEditKind.Label, FixedUtc.AddSeconds(1), SpeakerId: "S2", Label: "Guest"),
        };

        SpeakerEditApplyResult res = SpeakerEditApplier.Apply(baseTrn, baseDia, edits);

        res.Diarization.Speakers.Single(s => s.Id == "S1").Label.Should().Be("Host");
        res.Diarization.Speakers.Single(s => s.Id == "S2").Label.Should().Be("Guest");
        res.Diarization.Turns.Should().HaveCount(3);
        SpeakerEditApplier.ComputeStructuralEditsHash(edits).Should().Be("none");
    }

    [Fact]
    public void MergeEdit_ReassignsSourceTurnsAndSegments_RemovesSourceSpeaker_AndUpdatesSubjectIfNeeded()
    {
        (Transcript baseTrn, DiarizationResult baseDia) = BuildBaseFixture();
        var edits = new List<SpeakerEdit>
        {
            new(SpeakerEditKind.Merge, FixedUtc, SourceSpeakerId: "S3", TargetSpeakerId: "S1"),
        };

        SpeakerEditApplyResult res = SpeakerEditApplier.Apply(baseTrn, baseDia, edits);

        res.Diarization.NumSpeakers.Should().Be(2);
        res.Diarization.Speakers.Select(s => s.Id).Should().Equal("S1", "S2");
        res.Diarization.Speakers.Single(s => s.Id == "S1").TotalSpeechSec.Should().Be(7.0);
        res.Diarization.Speakers.Single(s => s.Id == "S1").TurnCount.Should().Be(2);
        res.AttributedTranscript.Segments.Single(s => s.Id == "s0003").Speaker.Should().Be("S1");
        res.Diarization.SubjectSpeaker.Should().Be("S1"); // S1 now has 7 s vs S2's 4 s
    }

    [Fact]
    public void DissolveEdit_ReassignsMatchedTurns_AndLeavesUnassignedTurnsNullForReview()
    {
        (Transcript baseTrn, DiarizationResult baseDia) = BuildBaseFixture();
        // Add a second S3 turn that will stay unassigned
        DiarizationResult dia = baseDia with
        {
            Turns =
            [
                .. baseDia.Turns,
                new SpeakerTurn("S3", 14.0, 14.6),
            ],
        };
        Transcript trn = baseTrn with
        {
            Segments =
            [
                .. baseTrn.Segments,
                new TranscriptSegment("s0004", 14.0, 14.6, "Short", LanguageCode.En, 0.9f, 0.01f, []),
            ],
        };

        var dissolve = new SpeakerEdit(
            SpeakerEditKind.Dissolve,
            FixedUtc,
            SourceSpeakerId: "S3",
            TurnReassignments:
            [
                new TurnReassignment(10.0, 13.0, "S1"),
                new TurnReassignment(14.0, 14.6, null),
            ]);

        SpeakerEditApplyResult res = SpeakerEditApplier.Apply(trn, dia, [dissolve]);

        res.Diarization.Speakers.Select(s => s.Id).Should().Equal("S1", "S2");
        res.AttributedTranscript.Segments.Single(s => s.Id == "s0003").Speaker.Should().Be("S1");
        res.AttributedTranscript.Segments.Single(s => s.Id == "s0004").Speaker.Should().BeNull();
    }

    [Fact]
    public void SplitThenAssignEdit_SplitsAtWordBoundary_AndReassignsSecondHalfToNewSpeaker()
    {
        (Transcript baseTrn, DiarizationResult baseDia) = BuildBaseFixture();
        var edits = new List<SpeakerEdit>
        {
            new(SpeakerEditKind.Split, FixedUtc, SegmentId: "s0001", SplitBeforeWordIndex: 2),
            new(SpeakerEditKind.Assign, FixedUtc.AddSeconds(1), TargetSpeakerId: "S4", SegmentIds: ["s0001b"]),
        };

        SpeakerEditApplyResult res = SpeakerEditApplier.Apply(baseTrn, baseDia, edits);

        res.AttributedTranscript.Segments.Select(s => s.Id).Should().Equal("s0001a", "s0001b", "s0002", "s0003");
        TranscriptSegment first = res.AttributedTranscript.Segments[0];
        TranscriptSegment second = res.AttributedTranscript.Segments[1];

        first.Text.Should().Be("Hello everyone");
        first.Speaker.Should().Be("S1");
        second.Text.Should().Be("welcome today");
        second.Speaker.Should().Be("S4");
        res.Diarization.Speakers.Select(s => s.Id).Should().Contain("S4");
    }

    [Fact]
    public void ReapplicationOrder_Matters_AndUndoLastEditRestoresPreviousState()
    {
        (Transcript baseTrn, DiarizationResult baseDia) = BuildBaseFixture();
        var edits = new List<SpeakerEdit>
        {
            new(SpeakerEditKind.Split, FixedUtc, SegmentId: "s0001", SplitBeforeWordIndex: 2),
            new(SpeakerEditKind.Assign, FixedUtc.AddSeconds(1), TargetSpeakerId: "S3", SegmentIds: ["s0001b"]),
            new(SpeakerEditKind.Merge, FixedUtc.AddSeconds(2), SourceSpeakerId: "S3", TargetSpeakerId: "S2"),
            new(SpeakerEditKind.Label, FixedUtc.AddSeconds(3), SpeakerId: "S2", Label: "Panelist"),
        };

        SpeakerEditApplyResult afterAll = SpeakerEditApplier.Apply(baseTrn, baseDia, edits);
        afterAll.AttributedTranscript.Segments.Single(s => s.Id == "s0001b").Speaker.Should().Be("S2");
        afterAll.Diarization.Speakers.Single(s => s.Id == "S2").Label.Should().Be("Panelist");
        afterAll.Diarization.Speakers.Select(s => s.Id).Should().Equal("S1", "S2");

        // Undo last edit (Label)
        SpeakerEditApplyResult afterUndoLabel = SpeakerEditApplier.Apply(baseTrn, baseDia, edits.Take(3).ToList());
        afterUndoLabel.Diarization.Speakers.Single(s => s.Id == "S2").Label.Should().BeNull();
        afterUndoLabel.AttributedTranscript.Segments.Single(s => s.Id == "s0001b").Speaker.Should().Be("S2");

        // Undo Merge
        SpeakerEditApplyResult afterUndoMerge = SpeakerEditApplier.Apply(baseTrn, baseDia, edits.Take(2).ToList());
        afterUndoMerge.AttributedTranscript.Segments.Single(s => s.Id == "s0001b").Speaker.Should().Be("S3");
        afterUndoMerge.Diarization.Speakers.Select(s => s.Id).Should().Equal("S1", "S2", "S3");
    }

    [Fact]
    public void StageHash_LabelEditDoesNotInvalidateStages4To7_StructuralEditInvalidates4To7Only()
    {
        var settings = new AnalysisSettings(
            LanguageMode.Auto,
            "ggml-large-v3-turbo-q5_0.bin",
            Denoise: false,
            EnableVision: false,
            EnableLlm: true,
            BaselineSec: 30.0,
            SubjectRanges: null,
            Llm: new LlmSettingsSnapshot("ollama", "http://localhost:11434", "qwen3.5:4b", 0.0, 8192),
            Thresholds: new Thresholds());

        var noEditsCtx = new StageHashContext(SpeakerEditsHash: SpeakerEditApplier.ComputeStructuralEditsHash(null));
        var labelOnlyCtx = new StageHashContext(SpeakerEditsHash: SpeakerEditApplier.ComputeStructuralEditsHash(
            [new SpeakerEdit(SpeakerEditKind.Label, FixedUtc, SpeakerId: "S1", Label: "Host")]));
        var mergeCtx = new StageHashContext(SpeakerEditsHash: SpeakerEditApplier.ComputeStructuralEditsHash(
            [new SpeakerEdit(SpeakerEditKind.Merge, FixedUtc, SourceSpeakerId: "S3", TargetSpeakerId: "S1")]));

        // Label edit leaves all stage hashes identical
        JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, settings, labelOnlyCtx)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, settings, noEditsCtx));
        JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, settings, labelOnlyCtx)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, settings, noEditsCtx));

        // Structural edit does NOT invalidate Diarize (Stage 3b)
        JobStore.ComputeStageSettingsHash(PipelineStage.Diarize, settings, mergeCtx)
            .Should().Be(JobStore.ComputeStageSettingsHash(PipelineStage.Diarize, settings, noEditsCtx));

        // Structural edit DOES invalidate Acoustics, Vision, Linguistics, Fusion (Stages 4–7)
        JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, settings, mergeCtx)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, settings, noEditsCtx));
        JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, settings, mergeCtx)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, settings, noEditsCtx));
        JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, settings, mergeCtx)
            .Should().NotBe(JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, settings, noEditsCtx));
    }

    [Fact]
    public void SpeakerEditLog_RoundTripsWithLiteralCyrillic()
    {
        var log = new SpeakerEditLog(
            VeritasJson.SchemaVersion,
            [
                new SpeakerEdit(SpeakerEditKind.Label, FixedUtc, SpeakerId: "S1", Label: "Интервюиращ"),
                new SpeakerEdit(SpeakerEditKind.Merge, FixedUtc.AddSeconds(2), SourceSpeakerId: "S3", TargetSpeakerId: "S2"),
            ]);

        string json = JsonSerializer.Serialize(log, VeritasJson.Context.SpeakerEditLog);
        json.Should().Contain("Интервюиращ");
        json.Should().NotContain("\\u0418");

        SpeakerEditLog? parsed = JsonSerializer.Deserialize(json, VeritasJson.Context.SpeakerEditLog);
        parsed.Should().NotBeNull();
        parsed!.Edits.Should().HaveCount(2);
        parsed.Edits[0].Label.Should().Be("Интервюиращ");
    }

    [Fact]
    public void SpeakerDissolver_DecideReassignments_EnforcesDurationSimilarityAndMarginThresholds()
    {
        var centroids = new Dictionary<string, float[]>
        {
            ["S1"] = [1f, 0f, 0f],
            ["S2"] = [0f, 1f, 0f],
        };

        var sourceTurns = new List<(SpeakerTurn Turn, float[]? Embedding)>
        {
            // Clear match to S1 (cos = 0.99, margin = 0.99)
            (new SpeakerTurn("S3", 0.0, 2.0), [0.99f, 0.14f, 0f]),
            // Too short (< 1.0 s)
            (new SpeakerTurn("S3", 3.0, 3.8), [1f, 0f, 0f]),
            // Best similarity < 0.5 (orthogonal)
            (new SpeakerTurn("S3", 5.0, 7.0), [0f, 0f, 1f]),
            // Ambiguous margin (< 0.05 between S1 and S2)
            (new SpeakerTurn("S3", 8.0, 10.0), [0.715f, 0.699f, 0f]),
            // Clear match to S2
            (new SpeakerTurn("S3", 11.0, 13.0), [0.10f, 0.995f, 0f]),
        };

        DissolveProposal proposal = SpeakerDissolver.DecideReassignments("S3", sourceTurns, centroids);

        proposal.Reassignments.Should().HaveCount(5);
        proposal.Reassignments[0].TargetSpeaker.Should().Be("S1");
        proposal.Reassignments[1].TargetSpeaker.Should().BeNull();
        proposal.Reassignments[2].TargetSpeaker.Should().BeNull();
        proposal.Reassignments[3].TargetSpeaker.Should().BeNull();
        proposal.Reassignments[4].TargetSpeaker.Should().Be("S2");
        proposal.UnassignedTurns.Should().HaveCount(3);
    }

    [Fact]
    public void InterruptionCounter_CountsStartOverlapsAtLeast300MsPerPair()
    {
        var turns = new List<SpeakerTurn>
        {
            new("S1", 0.0, 5.0),
            new("S2", 4.5, 8.0),   // 0.5 s start overlap -> S2 interrupts S1
            new("S1", 7.8, 10.0),  // 0.2 s start overlap (< 0.3 s) -> NOT counted
            new("S2", 9.6, 12.0),  // 0.4 s start overlap -> S2 interrupts S1 (2nd time)
            new("S1", 11.5, 14.0), // 0.5 s start overlap -> S1 interrupts S2 (1st time)
        };

        IReadOnlyList<SpeakerInterruptionPair> pairs = InterruptionCounter.CountPairs(turns);
        pairs.Should().Equal(
            new SpeakerInterruptionPair("S2", "S1", 2),
            new SpeakerInterruptionPair("S1", "S2", 1));

        IReadOnlyDictionary<string, int> bySpeaker = InterruptionCounter.CountMadeBySpeaker(turns);
        bySpeaker["S2"].Should().Be(2);
        bySpeaker["S1"].Should().Be(1);
    }
}
