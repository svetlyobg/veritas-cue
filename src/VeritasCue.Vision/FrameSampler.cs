using OpenCvSharp;
using VeritasCue.Core.Exceptions;

namespace VeritasCue.Vision;

public readonly record struct SampledFrame(double TimeSec, Mat Frame, int FrameWidth, int FrameHeight);

public sealed record FrameSamplingSummary(
    double EffectiveSampleFps,
    double EffectiveBlinkFps,
    double SourceFps,
    double DurationSec,
    int Width,
    int Height,
    int SampledFrames,
    int BlinkSlotFrames);

/// <summary>
/// Reads video frames adaptively at the configured <c>sampleFps</c> (and optional denser
/// <c>blinkSampleFps</c> for eye-ROI blink tracking) using <see cref="VideoCaptureProperties.PosMsec"/>
/// for timestamps rather than frame index (SPEC §6.2).
/// Uses <c>Grab()</c> to skip intermediate frames without full decode on CPU.
/// </summary>
public sealed class FrameSampler
{
    public double Sample(
        string videoPath,
        double targetFps,
        Action<SampledFrame> onFrame,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        FrameSamplingSummary summary = SampleDualRate(
            videoPath,
            targetSampleFps: targetFps,
            targetBlinkFps: targetFps,
            onFullFrame: onFrame,
            shouldDecodeBlinkFrame: () => false,
            onBlinkFrame: _ => { },
            progress: progress,
            cancellationToken: cancellationToken);
        return summary.EffectiveSampleFps;
    }

    public FrameSamplingSummary SampleDualRate(
        string videoPath,
        double targetSampleFps,
        double targetBlinkFps,
        Action<SampledFrame> onFullFrame,
        Func<bool> shouldDecodeBlinkFrame,
        Action<SampledFrame> onBlinkFrame,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        Func<bool>? isFaceCurrentlyVisible = null,
        double? idleSampleFps = null,
        double noFaceIdleThresholdSec = 5.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentNullException.ThrowIfNull(onFullFrame);
        ArgumentNullException.ThrowIfNull(shouldDecodeBlinkFrame);
        ArgumentNullException.ThrowIfNull(onBlinkFrame);

        if (!File.Exists(videoPath))
        {
            throw new MediaInvalidException($"Video file not found: '{videoPath}'.");
        }

        double sampleFps = Math.Clamp(targetSampleFps, 1.0, 30.0);
        double blinkFps = Math.Clamp(Math.Max(targetBlinkFps, sampleFps), 1.0, 60.0);
        double fullIntervalMs = 1000.0 / sampleFps;
        double blinkIntervalMs = 1000.0 / blinkFps;
        bool adaptiveEnabled = isFaceCurrentlyVisible is not null &&
                               idleSampleFps is > 0.0 &&
                               idleSampleFps.Value < sampleFps;
        double idleIntervalMs = adaptiveEnabled
            ? 1000.0 / Math.Clamp(idleSampleFps!.Value, 0.2, sampleFps)
            : fullIntervalMs;
        double noFaceThresholdMs = Math.Max(0.5, noFaceIdleThresholdSec) * 1000.0;

        using var capture = new VideoCapture(videoPath);
        if (!capture.IsOpened())
        {
            throw new MediaInvalidException($"OpenCV could not open video file '{videoPath}'.");
        }

        double sourceFps = capture.Get(VideoCaptureProperties.Fps);
        double frameCount = capture.Get(VideoCaptureProperties.FrameCount);
        int width = (int)capture.Get(VideoCaptureProperties.FrameWidth);
        int height = (int)capture.Get(VideoCaptureProperties.FrameHeight);
        double estimatedDurationMs = sourceFps > 0.1 && frameCount > 0
            ? (frameCount / sourceFps) * 1000.0
            : 0.0;

        // Half-frame tolerance ensures e.g. 16 fps source with 15 fps blink target samples every frame (16 fps)
        // rather than skipping to 8 fps.
        double blinkToleranceMs = sourceFps > 0.1 ? (500.0 / sourceFps) : 1.0;

        using var frame = new Mat();

        double nextFullMs = 0.0;
        double lastFullMs = -1.0;
        double firstFullSec = 0.0;
        double lastFullSec = 0.0;
        int fullCount = 0;

        double nextBlinkMs = 0.0;
        double lastBlinkMs = -1.0;
        double firstBlinkSec = 0.0;
        double lastBlinkSec = 0.0;
        int blinkSlotCount = 0;

        int grabbedIndex = 0;
        double maxPosMs = 0.0;
        double? noFaceSinceMs = null;
        bool inIdleMode = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!capture.Grab())
            {
                break;
            }

            double posMsec = capture.Get(VideoCaptureProperties.PosMsec);
            if (posMsec <= 0.0 && grabbedIndex > 0 && sourceFps > 0.1)
            {
                // Fallback only if container omits PosMsec on non-initial frames.
                posMsec = (grabbedIndex / sourceFps) * 1000.0;
            }

            grabbedIndex++;
            if (posMsec > maxPosMs)
            {
                maxPosMs = posMsec;
            }

            bool isFull = lastFullMs < 0.0 || posMsec >= nextFullMs - 1.0;
            bool isBlinkSlot = isFull || lastBlinkMs < 0.0 || posMsec >= nextBlinkMs - blinkToleranceMs;

            if (!isFull && !isBlinkSlot)
            {
                continue;
            }

            double timeSec = Math.Round(Math.Max(0.0, posMsec) / 1000.0, 3);

            if (isBlinkSlot)
            {
                if (blinkSlotCount == 0)
                {
                    firstBlinkSec = timeSec;
                }

                lastBlinkSec = timeSec;
                blinkSlotCount++;
                lastBlinkMs = posMsec;
                nextBlinkMs = posMsec + blinkIntervalMs;
            }

            if (isFull)
            {
                if (!capture.Retrieve(frame) || frame.Empty())
                {
                    continue;
                }

                width = frame.Width;
                height = frame.Height;

                if (fullCount == 0)
                {
                    firstFullSec = timeSec;
                }

                lastFullSec = timeSec;
                fullCount++;
                lastFullMs = posMsec;

                onFullFrame(new SampledFrame(timeSec, frame, frame.Width, frame.Height));

                if (adaptiveEnabled)
                {
                    if (isFaceCurrentlyVisible!())
                    {
                        noFaceSinceMs = null;
                        inIdleMode = false;
                    }
                    else
                    {
                        noFaceSinceMs ??= posMsec;
                        if (posMsec - noFaceSinceMs.Value >= noFaceThresholdMs)
                        {
                            inIdleMode = true;
                        }
                    }
                }

                nextFullMs = posMsec + (inIdleMode ? idleIntervalMs : fullIntervalMs);

                if (progress is not null && estimatedDurationMs > 1.0)
                {
                    progress.Report(Math.Clamp(posMsec / estimatedDurationMs, 0.0, 0.99));
                }
            }
            else if (shouldDecodeBlinkFrame())
            {
                if (!capture.Retrieve(frame) || frame.Empty())
                {
                    continue;
                }

                onBlinkFrame(new SampledFrame(timeSec, frame, frame.Width, frame.Height));
            }
        }

        progress?.Report(1.0);

        double durationSec = Math.Max(estimatedDurationMs / 1000.0, maxPosMs / 1000.0);
        double effectiveSampleFps = ComputeEffectiveFps(fullCount, firstFullSec, lastFullSec, durationSec, sourceFps, sampleFps);
        double effectiveBlinkFps = ComputeEffectiveFps(blinkSlotCount, firstBlinkSec, lastBlinkSec, durationSec, sourceFps, blinkFps);

        return new FrameSamplingSummary(
            EffectiveSampleFps: Math.Round(effectiveSampleFps, 2),
            EffectiveBlinkFps: Math.Round(effectiveBlinkFps, 2),
            SourceFps: Math.Round(sourceFps, 2),
            DurationSec: Math.Round(durationSec, 2),
            Width: width,
            Height: height,
            SampledFrames: fullCount,
            BlinkSlotFrames: blinkSlotCount);
    }

    private static double ComputeEffectiveFps(
        int count,
        double firstSec,
        double lastSec,
        double durationSec,
        double sourceFps,
        double targetFps)
    {
        if (count >= 2 && lastSec > firstSec + 1e-3)
        {
            return (count - 1) / (lastSec - firstSec);
        }

        if (count >= 1 && durationSec > 0.1)
        {
            return count / durationSec;
        }

        return sourceFps > 0.1 ? Math.Min(targetFps, sourceFps) : targetFps;
    }
}
