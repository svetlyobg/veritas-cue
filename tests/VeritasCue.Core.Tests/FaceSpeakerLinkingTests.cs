using FluentAssertions;
using OpenCvSharp;
using VeritasCue.Core.Models;
using VeritasCue.Vision;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class FaceSpeakerLinkingTests
{
    [Fact]
    public void ComputeInnerLipAperture_OpenMouthExceedsClosedMouth()
    {
        Point2f[] closed = CreateSynthetic68Landmarks(innerLipGapPx: 1.0f, mouthWidthPx: 40.0f);
        Point2f[] open = CreateSynthetic68Landmarks(innerLipGapPx: 12.0f, mouthWidthPx: 40.0f);

        double? closedAp = FaceSpeakerLinker.ComputeInnerLipAperture(closed);
        double? openAp = FaceSpeakerLinker.ComputeInnerLipAperture(open);

        closedAp.Should().NotBeNull();
        openAp.Should().NotBeNull();
        closedAp!.Value.Should().BeApproximately(0.025, 0.005);
        openAp!.Value.Should().BeApproximately(0.300, 0.005);
        openAp.Value.Should().BeGreaterThan(closedAp.Value * 5.0);
    }

    [Fact]
    public void Link_TwoSpeakersWithDistinctLipMotion_AssignsEachTrackToCorrectSpeaker()
    {
        // Synthetic 40 s clip at 5 fps: S1 speaks [2..12, 22..32], S2 speaks [12..22, 32..40].
        // Track F1 oscillates inner-lip aperture during S1's turns; Track F2 oscillates during S2's turns.
        var turns = new List<SpeakerTurn>
        {
            new("S1", 2.0, 12.0),
            new("S2", 12.0, 22.0),
            new("S1", 22.0, 32.0),
            new("S2", 32.0, 40.0),
        };

        FaceTrack f1 = BuildSyntheticTrack("F1", new FaceBox(50, 50, 120, 150), durationSec: 40.0, fps: 5.0,
            isMoving: t => (t >= 2.0 && t <= 12.0) || (t >= 22.0 && t <= 32.0));
        FaceTrack f2 = BuildSyntheticTrack("F2", new FaceBox(300, 50, 120, 150), durationSec: 40.0, fps: 5.0,
            isMoving: t => (t >= 12.0 && t <= 22.0) || (t >= 32.0 && t <= 40.0));

        FaceSpeakerLinkingResult result = FaceSpeakerLinker.Link([f1, f2], turns);

        result.FaceTrackCount.Should().Be(2);
        result.Links.Should().HaveCount(2);

        FaceSpeakerLink link1 = result.Links.Should().ContainSingle(l => l.TrackId == "F1").Subject;
        link1.SpeakerId.Should().Be("S1");
        link1.Correlation.Should().BeGreaterThan(0.5);

        FaceSpeakerLink link2 = result.Links.Should().ContainSingle(l => l.TrackId == "F2").Subject;
        link2.SpeakerId.Should().Be("S2");
        link2.Correlation.Should().BeGreaterThan(0.5);
    }

    [Fact]
    public void Link_SilentFaceOrAmbiguousMotion_LeftUnlinked()
    {
        var turns = new List<SpeakerTurn>
        {
            new("S1", 2.0, 14.0),
            new("S2", 16.0, 28.0),
        };

        // F1 moves when S1 speaks; F2 never moves (silent listener); F3 moves identically during both S1 and S2.
        FaceTrack f1 = BuildSyntheticTrack("F1", new FaceBox(50, 50, 120, 150), durationSec: 30.0, fps: 5.0,
            isMoving: t => t >= 2.0 && t <= 14.0);
        FaceTrack f2 = BuildSyntheticTrack("F2", new FaceBox(250, 50, 120, 150), durationSec: 30.0, fps: 5.0,
            isMoving: _ => false);
        FaceTrack f3 = BuildSyntheticTrack("F3", new FaceBox(450, 50, 120, 150), durationSec: 30.0, fps: 5.0,
            isMoving: t => (t >= 2.0 && t <= 14.0) || (t >= 16.0 && t <= 28.0));

        FaceSpeakerLinkingResult result = FaceSpeakerLinker.Link([f1, f2, f3], turns);

        result.FaceTrackCount.Should().Be(3);
        result.Links.Should().ContainSingle();
        result.Links[0].TrackId.Should().Be("F1");
        result.Links[0].SpeakerId.Should().Be("S1");
    }

    [Fact]
    public void MultiFaceTracker_MaintainsStableTrackIdsAcrossFrames()
    {
        var tracker = new MultiFaceTracker();
        var faceLeft = new FaceBox(100, 100, 120, 150);
        var faceRight = new FaceBox(500, 100, 120, 150);

        for (int i = 0; i < 15; i++)
        {
            double t = i * 0.2;
            var left = new DetectedFace(
                new FaceBox(faceLeft.X + (i % 3), faceLeft.Y, faceLeft.Width, faceLeft.Height),
                0.95f, default, default, default, default, default);
            var right = new DetectedFace(
                new FaceBox(faceRight.X - (i % 3), faceRight.Y, faceRight.Width, faceRight.Height),
                0.95f, default, default, default, default, default);

            // Alternate order in input array to verify spatial matching.
            IReadOnlyList<DetectedFace> frameFaces = i % 2 == 0 ? [left, right] : [right, left];
            IReadOnlyList<(string TrackId, DetectedFace Face)> matched = tracker.MatchFrame(frameFaces, t);

            matched.Should().HaveCount(2);
            foreach ((string trackId, DetectedFace face) in matched)
            {
                tracker.RecordObservation(
                    trackId,
                    new FaceTrackObservation(t, face.Box, 0.30, 0, 0, 0, 0, 0, "center", 0, 0.05, 2),
                    null);
            }
        }

        IReadOnlyList<FaceTrack> tracks = tracker.BuildTracks(0.2);
        tracks.Should().HaveCount(2);
        tracks.Should().OnlyContain(tr => tr.Observations.Count == 15);
    }

    [Fact]
    public void Link_WeakCorrelation_IsStoredAsHintOnly()
    {
        // The face moves for only part of S1's speech and sometimes while S1 is silent.
        var turns = AlternatingTurns(durationSec: 120.0, turnSec: 6.0);
        FaceTrack face = BuildDenseTrack("F1", 120.0, t => (t % 12.0) is (>= 1.0 and < 4.0) or (>= 8.0 and < 9.6));

        FaceSpeakerLink link = FaceSpeakerLinker.Link([face], turns).Links.Should().ContainSingle().Subject;

        link.SpeakerId.Should().Be("S1");
        link.Correlation.Should().BeInRange(FaceSpeakerLinker.HintCorrelation, FaceSpeakerLinker.ReliableCorrelation);
        link.IsReliable.Should().BeFalse();
    }

    [Theory]
    [InlineData(0.30, 0.20, 7, 10, 10, 7, true)]
    [InlineData(0.45, -0.40, 1, 1, 4, 4, true)]
    [InlineData(0.29, 0.00, 10, 10, 10, 10, false)]
    [InlineData(0.45, 0.36, 10, 10, 10, 10, false)]
    [InlineData(0.45, -0.40, 6, 10, 10, 10, false)]
    [InlineData(0.45, -0.40, 0, 0, 10, 10, false)]
    [InlineData(0.45, -0.40, 2, 2, 3, 3, false)]
    [InlineData(0.45, -0.40, 2, 2, 20, 13, false)]
    public void FaceTrackScore_IsReliable_NeedsCorrelationMarginChunkWinsAndTransitions(
        double r, double second, int wins, int chunks, int transitions, int agreeing, bool expected)
    {
        var score = new FaceTrackScore(new FaceTrack("F1", [], 60.0), "S1", r, second, 500, wins, chunks, transitions, agreeing);

        score.IsReliable.Should().Be(expected);
    }

    [Fact]
    public void Link_SpeakerWithOneLongTurn_IsNotReliableDespiteHighCorrelation()
    {
        // S2 is a single 240 s turn, so "S2 is talking" is just a step in time that any drift can match.
        List<SpeakerTurn> turns = [new("S1", 0.0, 50.0), new("S2", 52.0, 300.0)];
        FaceTrack face = BuildDenseTrack("F1", 300.0, t => t > 52.0);

        FaceSpeakerLink link = FaceSpeakerLinker.Link([face], turns).Links.Should().ContainSingle().Subject;

        link.Correlation.Should().BeGreaterThan(FaceSpeakerLinker.ReliableCorrelation);
        link.IsReliable.Should().BeFalse();
    }

    [Fact]
    public void Link_FaceOnScreenUnderAMinute_IsReliableWhenLipsFollowEveryStartAndStop()
    {
        var turns = AlternatingTurns(durationSec: 120.0, turnSec: 6.0);
        FaceTrack face = BuildDenseTrack("F1", 50.0, t => t % 12.0 < 6.0);

        FaceSpeakerLink link = FaceSpeakerLinker.Link([face], turns).Links.Should().ContainSingle().Subject;

        link.IsReliable.Should().BeTrue();
        link.TransitionCount.Should().Be(8); // Starts at 12, 24, 36, 48 and stops at 6, 18, 30, 42.
        link.AgreeingTransitions.Should().Be(8);
    }

    [Fact]
    public void CountTransitions_CountsOnlyVisibleOnes_AndChecksTheDirection()
    {
        // Lips move during 10-20 s only; the face is on screen for 0-40 s at 10 samples/s.
        List<(double TimeSec, double Activity)> activity = Enumerable.Range(0, 400)
            .Select(i => (i / 10.0, i is >= 100 and < 200 ? 1.0 : 0.1))
            .ToList();

        FaceSpeakerLinker.CountTransitions(activity, [new("S1", 10.0, 20.0)]).Should().Be((2, 2));
        FaceSpeakerLinker.CountTransitions(activity, [new("S1", 0.0, 10.0), new("S1", 20.0, 60.0)]).Should().Be((2, 0));
        FaceSpeakerLinker.CountTransitions(activity, [new("S1", 10.0, 15.0), new("S1", 15.0, 20.0)]).Should().Be((2, 2));
        FaceSpeakerLinker.CountTransitions(activity, [new("S1", 50.0, 60.0)]).Should().Be((0, 0));
    }

    [Fact]
    public void Link_FaceThatWinsOnlyHalfOfTheChunks_IsNotReliable()
    {
        // F1 follows S1 for the first 60 s, then F2 does: neither is consistently S1's face.
        var turns = AlternatingTurns(durationSec: 120.0, turnSec: 6.0);
        FaceTrack f1 = BuildDenseTrack("F1", 120.0, t => t < 60.0 && t % 12.0 < 6.0);
        FaceTrack f2 = BuildDenseTrack("F2", 120.0, t => t >= 60.0 && t % 12.0 < 6.0);

        FaceSpeakerLinkingResult result = FaceSpeakerLinker.Link([f1, f2], turns);

        result.Links.Should().NotBeEmpty().And.OnlyContain(l => !l.IsReliable);
        result.Links[0].Correlation.Should().BeGreaterThan(FaceSpeakerLinker.ReliableCorrelation);
    }

    [Fact]
    public void Link_ConsistentFace_IsReliableAndIgnoresSlowMouthDrift()
    {
        // F2's mouth opens and closes slowly (expression change) exactly while S1 talks; F1 articulates.
        var turns = AlternatingTurns(durationSec: 120.0, turnSec: 6.0);
        FaceTrack f1 = BuildDenseTrack("F1", 120.0, t => t % 12.0 < 6.0);
        FaceTrack f2 = BuildDenseTrack("F2", 120.0, _ => false,
            drift: t => t % 12.0 < 6.0 ? 0.15 * Math.Sin(Math.PI * (t % 12.0) / 6.0) : 0.0);

        FaceSpeakerLinkingResult result = FaceSpeakerLinker.Link([f1, f2], turns);

        FaceSpeakerLink link = result.Links.Should().ContainSingle(l => l.IsReliable).Subject;
        link.TrackId.Should().Be("F1");
        link.SpeakerId.Should().Be("S1");
        link.ChunkCount.Should().Be(4);
        link.ChunkWinRate.Should().Be(1.0);
    }

    [Fact]
    public void MultiFaceTracker_FacesMovingPastEachOther_DoNotSwapIds()
    {
        var tracker = new MultiFaceTracker();
        string? rightMover = null;
        string? leftMover = null;
        for (int i = 0; i < 24; i++)
        {
            // 50 px per sampled frame at 4 fps; the paths cross with a 40 px vertical offset.
            DetectedFace a = Face(100 + (50 * i), 200);
            DetectedFace b = Face(1230 - (50 * i), 240);
            IReadOnlyList<(string TrackId, DetectedFace Face)> matched = tracker.MatchFrame(i % 2 == 0 ? [a, b] : [b, a], i * 0.25);

            string idA = matched.Single(m => ReferenceEquals(m.Face, a)).TrackId;
            string idB = matched.Single(m => ReferenceEquals(m.Face, b)).TrackId;
            rightMover ??= idA;
            leftMover ??= idB;
            idA.Should().Be(rightMover, "frame {0}", i);
            idB.Should().Be(leftMover, "frame {0}", i);
        }
    }

    private static DetectedFace Face(double x, double y) =>
        new(new FaceBox(x, y, 120, 150), 0.95f, default, default, default, default, default);

    /// <summary>S1 and S2 alternate, S1 first.</summary>
    private static List<SpeakerTurn> AlternatingTurns(double durationSec, double turnSec)
    {
        var turns = new List<SpeakerTurn>();
        for (int i = 0; i * turnSec < durationSec; i++)
        {
            turns.Add(new SpeakerTurn(i % 2 == 0 ? "S1" : "S2", i * turnSec, (i + 1) * turnSec));
        }

        return turns;
    }

    /// <summary>16 fps lip stream: 4 Hz articulation while speaking, small noise otherwise.</summary>
    private static FaceTrack BuildDenseTrack(
        string id,
        double durationSec,
        Func<double, bool> isMoving,
        Func<double, double>? drift = null)
    {
        var rng = new Random(7);
        var dense = new List<DenseFaceSample>();
        for (int i = 0; i < durationSec * 16; i++)
        {
            double t = i / 16.0;
            double aperture = 0.05 + (0.004 * rng.NextDouble()) + (drift?.Invoke(t) ?? 0.0) +
                              (isMoving(t) ? 0.08 * (1.0 + Math.Sin(2.0 * Math.PI * 3.7 * t)) : 0.0);
            dense.Add(new DenseFaceSample(t, aperture, 0.30));
        }

        return new FaceTrack(id, [], durationSec, dense);
    }

    private static FaceTrack BuildSyntheticTrack(
        string id,
        FaceBox box,
        double durationSec,
        double fps,
        Func<double, bool> isMoving)
    {
        int n = (int)Math.Round(durationSec * fps);
        var obs = new List<FaceTrackObservation>(n);
        for (int i = 0; i < n; i++)
        {
            double t = i / fps;
            // Alternate aperture rapidly when speaking, stay flat when silent.
            double aperture = isMoving(t)
                ? 0.05 + (0.20 * Math.Abs(Math.Sin(i * 1.3)))
                : 0.04;
            obs.Add(new FaceTrackObservation(t, box, 0.30, 0, 0, 0, 0, 0, "center", 0, aperture, 2));
        }

        return new FaceTrack(id, obs, durationSec);
    }

    private static Point2f[] CreateSynthetic68Landmarks(float innerLipGapPx, float mouthWidthPx)
    {
        var pts = new Point2f[68];
        float cx = 100.0f;
        float cy = 150.0f;
        float halfW = mouthWidthPx * 0.5f;
        float halfGap = innerLipGapPx * 0.5f;

        pts[48] = new Point2f(cx - halfW - 4, cy);
        pts[54] = new Point2f(cx + halfW + 4, cy);
        pts[60] = new Point2f(cx - halfW, cy);
        pts[64] = new Point2f(cx + halfW, cy);

        pts[61] = new Point2f(cx - (halfW * 0.4f), cy - halfGap);
        pts[62] = new Point2f(cx, cy - halfGap);
        pts[63] = new Point2f(cx + (halfW * 0.4f), cy - halfGap);

        pts[67] = new Point2f(cx - (halfW * 0.4f), cy + halfGap);
        pts[66] = new Point2f(cx, cy + halfGap);
        pts[65] = new Point2f(cx + (halfW * 0.4f), cy + halfGap);
        return pts;
    }
}
