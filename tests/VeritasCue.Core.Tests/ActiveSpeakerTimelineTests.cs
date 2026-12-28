using FluentAssertions;
using VeritasCue.Core.Models;
using VeritasCue.Vision;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class ActiveSpeakerTimelineTests
{
    private const double Duration = 20.0;

    private static readonly FaceSpeakerLink[] BothLinked =
    [
        new("F1", "S1", 0.5, 100, Duration, IsReliable: true),
        new("F2", "S2", 0.5, 100, Duration, IsReliable: true),
    ];

    [Fact]
    public void ReliableLink_ShowsTheSpeakingPersonsFace_EvenWhenAnotherFaceMovesMore()
    {
        ActiveSpeakerTimeline timeline = ActiveSpeakerTimeline.Build(
            [Track("F1", _ => 1.0), Track("F2", _ => 4.0)],
            BothLinked,
            [new("S1", 0.0, 10.0), new("S2", 10.0, 20.0)],
            Duration);

        timeline.At(5.0)!.TrackId.Should().Be("F1");
        timeline.At(5.0)!.Basis.Should().Be(ActiveFaceBasis.SpeakerLink);
        timeline.At(15.0)!.TrackId.Should().Be("F2");
    }

    [Fact]
    public void HintLink_IsNotUsed()
    {
        ActiveSpeakerTimeline timeline = ActiveSpeakerTimeline.Build(
            [Track("F1", _ => 1.0), Track("F2", _ => 1.1)],
            [new("F1", "S1", 0.25, 100, Duration)],
            [new("S1", 0.0, 20.0)],
            Duration);

        timeline.Spans.Should().OnlyContain(s => s.TrackId == null && s.Basis == ActiveFaceBasis.None);
    }

    [Fact]
    public void WithoutLink_ShowsOnlyAFaceWithClearlyHighestLipMotion()
    {
        ActiveSpeakerTimeline timeline = ActiveSpeakerTimeline.Build(
            [Track("F1", t => t < 10.0 ? 2.5 : 2.0), Track("F2", t => t < 10.0 ? 0.8 : 1.9)],
            [],
            [new("S1", 0.0, 20.0)],
            Duration);

        timeline.At(5.0)!.TrackId.Should().Be("F1");
        timeline.At(5.0)!.Basis.Should().Be(ActiveFaceBasis.LipMotion);
        timeline.At(15.0)!.TrackId.Should().BeNull();
    }

    [Fact]
    public void LinkedSpeakerOffScreen_ShowsNobodyInsteadOfAnotherFace()
    {
        ActiveSpeakerTimeline timeline = ActiveSpeakerTimeline.Build(
            [Track("F1", _ => 1.0, untilSec: 8.0), Track("F3", _ => 5.0)],
            [BothLinked[0]],
            [new("S1", 0.0, 20.0)],
            Duration);

        timeline.At(5.0)!.TrackId.Should().Be("F1");
        timeline.At(15.0)!.TrackId.Should().BeNull();
    }

    [Fact]
    public void FaceLinkedToASilentSpeaker_IsNotShownAsTheSpeaker()
    {
        ActiveSpeakerTimeline timeline = ActiveSpeakerTimeline.Build(
            [Track("F1", _ => 5.0), Track("F2", _ => 1.0)],
            [BothLinked[0]],
            [new("S2", 0.0, 20.0)],
            Duration);

        timeline.At(10.0)!.TrackId.Should().BeNull();
    }

    [Fact]
    public void ShortInterjection_DoesNotFlipTheFace_AndEverySpanIsHeldLongEnough()
    {
        ActiveSpeakerTimeline timeline = ActiveSpeakerTimeline.Build(
            [Track("F1", _ => 1.0), Track("F2", _ => 1.0)],
            BothLinked,
            [new("S1", 0.0, 6.0), new("S2", 6.0, 6.5), new("S1", 6.5, 12.0), new("S2", 12.0, 20.0)],
            Duration);

        timeline.At(6.2)!.TrackId.Should().Be("F1");
        timeline.At(13.0)!.TrackId.Should().Be("F2");
        timeline.Spans.Should().HaveCount(2)
            .And.OnlyContain(s => s.EndSec - s.StartSec >= ActiveSpeakerTimeline.MinHoldSec);
    }

    [Fact]
    public void Pauses_KeepTheLastFaceBriefly_ThenShowNobody()
    {
        ActiveSpeakerTimeline timeline = ActiveSpeakerTimeline.Build(
            [Track("F1", _ => 1.0)],
            [BothLinked[0]],
            [new("S1", 0.0, 5.0), new("S1", 6.0, 10.0), new("S1", 15.0, 20.0)],
            Duration);

        timeline.At(5.5)!.TrackId.Should().Be("F1");
        timeline.At(12.0)!.TrackId.Should().BeNull();
        timeline.At(12.0)!.Basis.Should().Be(ActiveFaceBasis.Pause);
        timeline.At(17.0)!.TrackId.Should().Be("F1");
        timeline.At(25.0).Should().BeNull();
    }

    private static FaceTrackInfo Track(string id, Func<double, double> lip, double untilSec = Duration) => new(
        id,
        untilSec,
        Enumerable.Range(0, (int)(untilSec * 4))
            .Select(i => new FaceTrackSample(i * 0.25, new FaceBox(100, 100, 100, 120), lip(i * 0.25)))
            .ToList());
}
