using FluentAssertions;
using OpenCvSharp;
using VeritasCue.Core.Common;
using VeritasCue.Core.Models;
using VeritasCue.Vision;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class PerformanceTuningTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "veritas-cue-perf-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void PhysicalCoreDetector_DetectPhysicalCoreCount_IsPositiveAndWithinLogicalCount()
    {
        int physical = PhysicalCoreDetector.DetectPhysicalCoreCount();
        physical.Should().BeGreaterThanOrEqualTo(1);
        physical.Should().BeLessThanOrEqualTo(Environment.ProcessorCount);
    }

    [Fact]
    public void PhysicalCoreDetector_ResolveWhisperThreads_DefaultsToPhysicalAndRespectsCap()
    {
        PhysicalCoreDetector.ResolveWhisperThreads(maxThreadsCap: null, physicalCoreCountOverride: 6)
            .Should().Be(6);
        PhysicalCoreDetector.ResolveWhisperThreads(maxThreadsCap: 4, physicalCoreCountOverride: 6)
            .Should().Be(4);
        PhysicalCoreDetector.ResolveWhisperThreads(maxThreadsCap: 12, physicalCoreCountOverride: 6)
            .Should().Be(6);
        PhysicalCoreDetector.ResolveWhisperThreads(maxThreadsCap: 0, physicalCoreCountOverride: 6)
            .Should().Be(6);
    }

    [Fact]
    public void FrameSampler_AdaptiveSampling_LowersFpsWhenNoFaceAndRecoversWhenFaceAppears()
    {
        Directory.CreateDirectory(_tempDir);
        string videoPath = Path.Combine(_tempDir, "synthetic-adaptive.avi");
        const int fps = 10;
        const int totalSeconds = 12;

        using (var writer = new VideoWriter(videoPath, FourCC.MJPG, fps, new Size(64, 48)))
        {
            writer.IsOpened().Should().BeTrue();
            using var frame = new Mat(48, 64, MatType.CV_8UC3, new Scalar(20, 30, 40));
            for (int i = 0; i < fps * totalSeconds; i++)
            {
                writer.Write(frame);
            }
        }

        var sampledTimes = new List<double>();
        bool faceVisible = false;
        var sampler = new FrameSampler();

        sampler.SampleDualRate(
            videoPath,
            targetSampleFps: 5.0,
            targetBlinkFps: 10.0,
            onFullFrame: s =>
            {
                sampledTimes.Add(s.TimeSec);
                // Face absent for [0..8s), appears at t >= 8s
                faceVisible = s.TimeSec >= 8.0;
            },
            shouldDecodeBlinkFrame: () => false,
            onBlinkFrame: _ => { },
            isFaceCurrentlyVisible: () => faceVisible,
            idleSampleFps: 1.0,
            noFaceIdleThresholdSec: 3.0);

        int idleWindowFrames = sampledTimes.Count(t => t >= 3.5 && t < 8.0);
        int recoveryWindowFrames = sampledTimes.Count(t => t >= 8.5 && t <= 12.0);

        // 4.5 s in idle mode at 1 fps -> ~4-5 frames (much less than ~22 frames at 5 fps)
        idleWindowFrames.Should().BeInRange(3, 7);
        // 3.5 s after face reappears at 5 fps -> ~15-18 frames
        recoveryWindowFrames.Should().BeGreaterThanOrEqualTo(12);
    }

    [Fact]
    public void ComputeTimeWeightedFaceCoverage_NotInflatedByAdaptiveNoFaceDownsampling()
    {
        // 10 s with face at 5 fps (50 samples) + 10 s without face at 1 fps (10 samples) = 50% true coverage
        var samples = new List<VisionSample>();
        for (int i = 0; i < 50; i++)
        {
            samples.Add(new VisionSample(i * 0.2, FaceFound: true, null, null, null, null, null, null));
        }

        for (int i = 0; i < 10; i++)
        {
            samples.Add(new VisionSample(10.0 + i, FaceFound: false, null, null, null, null, null, null));
        }

        double coverage = VisionAnalyzer.ComputeTimeWeightedFaceCoverage(samples, totalDurationSec: 20.0);
        coverage.Should().BeApproximately(0.500, 0.02);
    }
}
