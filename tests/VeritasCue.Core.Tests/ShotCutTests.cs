using FluentAssertions;
using OpenCvSharp;
using VeritasCue.Core.Models;
using VeritasCue.Vision;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class ShotCutTests
{
    [Fact]
    public void Detector_TwoDifferentScenes_ReportsOneCutAtTheFirstNewFrame()
    {
        var detector = new ShotCutDetector();
        var cuts = new List<int>();
        for (int i = 0; i < 30; i++)
        {
            using Mat frame = i < 15
                ? Scene(new Scalar(120, 60, 30), new Point(200 + (4 * i), 180), new Scalar(150, 180, 220))
                : Scene(new Scalar(40, 110, 160), new Point(420 - (4 * i), 180), new Scalar(60, 60, 90));
            if (detector.IsCut(frame))
            {
                cuts.Add(i);
            }
        }

        cuts.Should().Equal(15);
    }

    [Fact]
    public void Detector_GradualFadeAndMovingObject_ReportsNoCut()
    {
        var detector = new ShotCutDetector();
        for (int i = 0; i < 45; i++)
        {
            // 3 s fade over 160 levels at 15 fps while a large shape crosses the frame.
            double level = 40 + (160.0 * i / 44);
            using Mat frame = Scene(Scalar.All(level), new Point(60 + (12 * i), 180), new Scalar(60, 60, 90));
            detector.IsCut(frame).Should().BeFalse("frame {0} scored {1}", i, detector.LastScore);
        }
    }

    [Theory]
    [InlineData(9.8, 9.9, true)]
    [InlineData(9.8, 10.0, false)]
    [InlineData(10.0, 10.3, true)]
    [InlineData(20.1, 19.9, false)]
    [InlineData(25.0, 30.0, true)]
    public void IsSameShot_CutTimeBelongsToTheNewShot(double a, double b, bool expected) =>
        ShotCutDetector.IsSameShot([10.0, 20.0], a, b).Should().Be(expected);

    [Fact]
    public void Tracker_AfterCut_GivesANewIdToAFaceAtTheSamePlace()
    {
        var tracker = new MultiFaceTracker();
        DetectedFace face = new(new FaceBox(100, 100, 120, 150), 0.95f, default, default, default, default, default);

        string before = tracker.MatchFrame([face], 0.0).Single().TrackId;
        tracker.MatchFrame([face], 0.2).Single().TrackId.Should().Be(before);
        tracker.EndAllTracks();

        string after = tracker.MatchFrame([face], 0.4).Single().TrackId;
        after.Should().NotBe(before);
        tracker.MatchFrame([face], 0.6).Single().TrackId.Should().Be(after);
    }

    [Fact]
    public void Link_SameSpeakerInTwoShots_LinksBothTracksButNeverTwoAtOnce()
    {
        List<SpeakerTurn> turns = Enumerable.Range(0, 40)
            .Select(i => new SpeakerTurn(i % 2 == 0 ? "S1" : "S2", i * 6.0, (i + 1) * 6.0))
            .ToList();

        FaceSpeakerLinkingResult result = FaceSpeakerLinker.Link(
            [SpeakingTrack("F1", 0.0, 120.0), SpeakingTrack("F2", 120.1, 240.0), SpeakingTrack("F3", 60.0, 180.0, 0.02)],
            turns);

        result.Links.Select(l => l.TrackId).Should().BeEquivalentTo("F1", "F2");
        result.Links.Should().OnlyContain(l => l.SpeakerId == "S1" && l.IsReliable);
    }

    /// <summary>16 fps lip stream articulating during S1's turns; <paramref name="noise"/> weakens the match.</summary>
    private static FaceTrack SpeakingTrack(string id, double from, double to, double noise = 0.002)
    {
        var rng = new Random(11);
        var dense = new List<DenseFaceSample>();
        for (double t = from; t < to; t += 1.0 / 16.0)
        {
            double speech = t % 12.0 < 6.0 ? 0.03 * (1.0 + Math.Sin(2.0 * Math.PI * 3.7 * t)) : 0.0;
            dense.Add(new DenseFaceSample(t, 0.05 + speech + (noise * rng.NextDouble() * 3.0), 0.3));
        }

        return new FaceTrack(id, [], to - from, dense);
    }

    private static Mat Scene(Scalar background, Point centre, Scalar shape)
    {
        var frame = new Mat(360, 640, MatType.CV_8UC3, background);
        Cv2.Circle(frame, centre, 70, shape, -1);
        Cv2.Rectangle(frame, new Rect(centre.X - 90, centre.Y + 70, 180, 110), shape, -1);
        return frame;
    }
}
