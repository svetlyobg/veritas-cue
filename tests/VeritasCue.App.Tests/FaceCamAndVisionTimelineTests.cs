using FluentAssertions;
using VeritasCue.App.ViewModels;
using VeritasCue.Core.Models;
using Xunit;

namespace VeritasCue.App.Tests;

public sealed class FaceCamAndVisionTimelineTests
{
    [Fact]
    public void FaceCamViewModel_ComputeSmoothedFaceBox_SmoothsOverHalfSecondWindow()
    {
        var samples = new List<VisionSample>
        {
            MakeSample(0.0, 100, 100, 120, 140),
            MakeSample(0.2, 110, 100, 120, 140),
            MakeSample(0.4, 120, 100, 120, 140),
            MakeSample(0.6, 130, 100, 120, 140),
            MakeSample(0.8, 160, 100, 120, 140),
        };

        // At t = 0.8s, 0.5s window covers [0.3, 0.8] => samples at 0.4 (120), 0.6 (130), 0.8 (160)
        FaceBox? smoothed = FaceCamViewModel.ComputeSmoothedFaceBox(samples, timeSec: 0.8, windowSec: 0.5);

        smoothed.Should().NotBeNull();
        smoothed!.X.Should().BeGreaterThan(130.0);
        smoothed.X.Should().BeLessThan(160.0);
        smoothed.Width.Should().BeApproximately(120.0, 0.1);
    }

    [Fact]
    public void FaceCamViewModel_Visibility_HidesWhenNoFaceOrToggledOff()
    {
        using var vm = new FaceCamViewModel();
        vm.IsFaceCamVisible.Should().BeFalse();

        vm.HasVisionData = true;
        vm.HasFaceAtCurrentTime = false;
        vm.IsFaceCamVisible.Should().BeFalse();

        vm.HasFaceAtCurrentTime = true;
        vm.IsFaceCamVisible.Should().BeTrue();

        vm.ShowFaceCam = false;
        vm.IsFaceCamVisible.Should().BeFalse();
    }

    [Fact]
    public void TimelineViewModel_ShowVisionTracks_OnlyWhenFaceCoverageAtLeastHalf()
    {
        var vm = new TimelineViewModel();
        var colors = new Dictionary<string, string>();

        AnalysisReport lowFace = MakeReport(faceCoverage: 0.40);
        vm.LoadFromReport(lowFace, colors);
        vm.ShowVisionTracks.Should().BeFalse();
        vm.VisionSamples.Should().BeEmpty();

        AnalysisReport highFace = MakeReport(faceCoverage: 0.75);
        vm.LoadFromReport(highFace, colors);
        vm.ShowVisionTracks.Should().BeTrue();
        vm.VisionSamples.Should().NotBeEmpty();
    }

    private static VisionSample MakeSample(double t, double x, double y, double w, double h) => new(
        TimeSec: t,
        FaceFound: true,
        Ear: 0.30,
        YawDeg: 0,
        PitchDeg: 0,
        RollDeg: 0,
        GazeX: 0,
        GazeY: 0,
        FaceBox: new FaceBox(x, y, w, h));

    private static AnalysisReport MakeReport(double faceCoverage)
    {
        var src = new MediaSource(SourceKind.LocalFile, "test.mp4", "test.mp4", "Test", null, null, DateTimeOffset.UtcNow);
        var probe = new MediaProbe(10.0, true, true, "h264", 640, 480, 30, "aac", 48000, 2);
        var settings = new AnalysisSettings(LanguageMode.En, "m", false, true, false, 30, null, null, new Thresholds());
        var tr = new Transcript("1.0", LanguageCode.En, new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 }, false, "m", []);
        var bl = new BaselineStats(0, 10, 8, false, 140, 10, -20, 2, 4, 0.5, 0.7, null, null);
        var ac = new AcousticAnalysis("1.0", 20, [QualityFlag.Ok], bl, [], []);
        var vis = new VisionAnalysis("1.0", 5.0, [QualityFlag.Ok], faceCoverage, [MakeSample(0.0, 100, 100, 120, 140)], []);
        return new AnalysisReport("1.0", "0.1.0", DateTimeOffset.UtcNow, src, probe, settings, tr, null, ac, vis, null, [], [], [QualityFlag.Ok], "Disclaimer");
    }
}
