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
