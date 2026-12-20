using FluentAssertions;
using VeritasCue.Core.Fusion;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using Xunit;

namespace VeritasCue.Reporting.Tests;

public sealed class CueFusionServiceTests
{
    private readonly CueFusionService _sut = new();

    [Fact]
    public void FuseCues_MergesSameCategoryOverlappingMoreThanHalf_AndPreservesDisjoint()
    {
        var cues = new List<Cue>
        {
            MakeCue("a1", CueCategory.VocalPitch, CueSource.Acoustic, Severity.Low, 0.70, 10.0, 14.0,
                evidence: [new Evidence("s0001", null, new Dictionary<string, double> { ["robustZ"] = 3.1 })]),
            // Overlaps [11.0, 14.0] = 3.0 s out of min(4.0, 4.0) = 4.0 s -> 75% > 50% => merge
            MakeCue("a2", CueCategory.VocalPitch, CueSource.Acoustic, Severity.Low, 0.88, 11.0, 15.0,
                evidence: [new Evidence("s0002", null, new Dictionary<string, double> { ["robustZ"] = 4.2 })]),
            // Overlaps [14.0, 15.0] = 1.0 s out of min(5.0, 4.0) = 4.0 s -> 25% <= 50% => do NOT merge
            MakeCue("a3", CueCategory.VocalPitch, CueSource.Acoustic, Severity.Low, 0.75, 14.0, 18.0,
                evidence: [new Evidence("s0003", null, new Dictionary<string, double> { ["robustZ"] = 2.9 })]),
        };

        IReadOnlyList<Cue> fused = _sut.FuseCues(cues);

        fused.Should().HaveCount(2);
        fused[0].Id.Should().Be("c0001");
        fused[0].StartSec.Should().Be(10.0);
        fused[0].EndSec.Should().Be(15.0);
        fused[0].Confidence.Should().Be(0.88);
        fused[0].Severity.Should().Be(Severity.Medium, "max |robustZ| across merged evidence is 4.2");
        fused[0].Evidence.Should().HaveCount(2);

        fused[1].Id.Should().Be("c0002");
        fused[1].StartSec.Should().Be(14.0);
        fused[1].EndSec.Should().Be(18.0);
        fused[1].Severity.Should().Be(Severity.Low);
    }

    [Fact]
    public void FuseCues_LinksCrossCategoryWithinOneSecondSymmetrically_AndNotBeyond()
    {
        var cues = new List<Cue>
        {
            MakeCue("p1", CueCategory.Pause, CueSource.Acoustic, Severity.Medium, 0.80, 20.0, 21.8),
            // Gap = 22.5 - 21.8 = 0.7 s <= 1.0 s -> linked
            MakeCue("h1", CueCategory.Hedging, CueSource.Llm, Severity.Low, 0.72, 22.5, 25.0),
            // Gap from h1 = 26.5 - 25.0 = 1.5 s > 1.0 s -> not linked
            MakeCue("r1", CueCategory.SpeechRate, CueSource.Acoustic, Severity.Low, 0.75, 26.5, 29.0),
        };

        IReadOnlyList<Cue> fused = _sut.FuseCues(cues);

        fused.Should().HaveCount(3);
        fused[0].Id.Should().Be("c0001");
        fused[1].Id.Should().Be("c0002");
        fused[2].Id.Should().Be("c0003");

        fused[0].RelatedCueIds.Should().Equal("c0002");
        fused[1].RelatedCueIds.Should().Equal("c0001");
        fused[2].RelatedCueIds.Should().BeEmpty();
    }

    [Theory]
    [InlineData(2.6, Severity.Low)]
    [InlineData(3.49, Severity.Low)]
    [InlineData(3.5, Severity.Medium)]
    [InlineData(5.0, Severity.Medium)]
    [InlineData(5.01, Severity.High)]
    [InlineData(-5.4, Severity.High)]
    public void FuseCues_ComputesSeverityFromAbsRobustZ_ForAcousticAndVision(double robustZ, Severity expected)
    {
        Cue cue = MakeCue(
            "z1",
            CueCategory.VocalEnergy,
            CueSource.Acoustic,
            Severity.Low,
            0.80,
            5.0,
            7.0,
            evidence: [new Evidence("s0001", null, new Dictionary<string, double> { ["robustZ"] = robustZ })]);

        IReadOnlyList<Cue> fused = _sut.FuseCues([cue]);

        fused.Should().ContainSingle().Which.Severity.Should().Be(expected);
    }

    [Fact]
    public void FuseCues_PreservesLlmSeverity_AndPauseSeverityWithoutRobustZ()
    {
        var cues = new List<Cue>
        {
            MakeCue("l1", CueCategory.Evasive, CueSource.Llm, Severity.High, 0.85, 5.0, 9.0,
                evidence: [new Evidence("s0001", "some quote", null)]),
            MakeCue("p1", CueCategory.ResponseLatency, CueSource.Acoustic, Severity.Medium, 0.78, 15.0, 17.2,
                evidence: [new Evidence("s0002", null, new Dictionary<string, double> { ["latencySec"] = 2.2 })]),
        };

        IReadOnlyList<Cue> fused = _sut.FuseCues(cues);

        fused.Should().HaveCount(2);
        fused[0].Severity.Should().Be(Severity.High);
        fused[1].Severity.Should().Be(Severity.Medium);
    }

    [Fact]
    public void FuseCues_AttachesSegmentIdWhenMissing()
    {
        var segments = new List<TranscriptSegment>
        {
            new("s0001", 0.0, 4.0, "Hello.", LanguageCode.En, 0.95f, 0.01f, [], "S1"),
            new("s0002", 4.5, 9.0, "I think so.", LanguageCode.En, 0.92f, 0.01f, [], "S2"),
        };

        Cue cueWithoutSeg = MakeCue(
            "x1",
            CueCategory.VocalPitch,
            CueSource.Acoustic,
            Severity.Low,
            0.75,
            5.0,
            7.0,
            evidence: [new Evidence(null, null, new Dictionary<string, double> { ["robustZ"] = 3.2 })]);

        IReadOnlyList<Cue> fused = _sut.FuseCues([cueWithoutSeg], segments);

        fused.Should().ContainSingle()
            .Which.Evidence.Should().ContainSingle()
            .Which.SegmentId.Should().Be("s0002");
    }

    [Fact]
    public void Fuse_BuildsExpectedLanesColors_AndAggregatesQualityFlags()
    {
        var source = new MediaSource(SourceKind.LocalFile, "sample.mp4", "sample.mp4", "Sample", null, null, DateTimeOffset.UnixEpoch);
        var probe = new MediaProbe(60.0, true, true, "h264", 1280, 720, 30.0, "aac", 48000, 2);
        var settings = new AnalysisSettings(LanguageMode.En, "ggml-large-v3-turbo-q5_0.bin", false, false, false, 30.0, null, null, new Thresholds());
        var transcript = new Transcript(VeritasJson.SchemaVersion, LanguageCode.En, new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 }, false, "ggml-large-v3-turbo-q5_0.bin", []);
        var diarization = new DiarizationResult(VeritasJson.SchemaVersion, true, 2, false, "S2", [], [], 1.2, [QualityFlag.SubjectUncertain]);
        var baseline = new BaselineStats(0, 30, 20, false, 150, 12, -20, 3, 4.0, 0.5, 0.6, null, null);
        var acoustics = new AcousticAnalysis(
            VeritasJson.SchemaVersion,
            18.5,
            [QualityFlag.Ok],
            baseline,
            [],
            [
                MakeCue("a1", CueCategory.ResponseLatency, CueSource.Acoustic, Severity.Medium, 0.80, 10.0, 11.8),
                MakeCue("a2", CueCategory.VocalPitch, CueSource.Acoustic, Severity.Low, 0.72, 20.0, 22.0),
            ]);

        AnalysisReport report = _sut.Fuse(source, probe, settings, transcript, diarization, acoustics, createdUtc: DateTimeOffset.UnixEpoch, appVersion: "0.1.0");

        report.Disclaimer.Should().Be(VeritasJson.DefaultDisclaimer);
        report.Quality.Should().Equal(QualityFlag.SubjectUncertain);
        report.Lanes.Should().HaveCount(5, "Face lane is omitted when vision is disabled/absent");
        report.Lanes.Should().ContainSingle(l => l.Name == "Pause" && l.ColorHex == "#4EA8DE")
            .Which.CueIds.Should().Equal("c0001");
        report.Lanes.Should().ContainSingle(l => l.Name == "Vocal" && l.ColorHex == "#FF8C42")
            .Which.CueIds.Should().Equal("c0002");
        report.Lanes.Should().ContainSingle(l => l.Name == "Contradiction" && l.ColorHex == "#F94144");
    }

    private static Cue MakeCue(
        string id,
        CueCategory category,
        CueSource source,
        Severity severity,
        double confidence,
        double startSec,
        double endSec,
        IReadOnlyList<Evidence>? evidence = null)
    {
        return new Cue(
            id,
            category,
            source,
            severity,
            confidence,
            startSec,
            endSec,
            $"{category} title",
            $"{category} explanation.",
            evidence ?? [],
            [],
            "S2");
    }
}
