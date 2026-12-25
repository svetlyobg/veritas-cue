using OpenCvSharp;
using VeritasCue.Core.Exceptions;

namespace VeritasCue.Vision;

public readonly record struct SampledFrame(double TimeSec, Mat Frame, int FrameWidth, int FrameHeight);

/// <summary>
/// Reads video frames adaptively at the configured <c>sampleFps</c> using
/// <see cref="VideoCaptureProperties.PosMsec"/> for timestamps rather than frame index (SPEC §6.2).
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
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        ArgumentNullException.ThrowIfNull(onFrame);

        if (!File.Exists(videoPath))
        {
            throw new MediaInvalidException($"Video file not found: '{videoPath}'.");
        }

        double fps = Math.Clamp(targetFps, 1.0, 30.0);
        double intervalMs = 1000.0 / fps;

        using var capture = new VideoCapture(videoPath);
        if (!capture.IsOpened())
        {
            throw new MediaInvalidException($"OpenCV could not open video file '{videoPath}'.");
        }

        double sourceFps = capture.Get(VideoCaptureProperties.Fps);
        double frameCount = capture.Get(VideoCaptureProperties.FrameCount);
        double estimatedDurationMs = sourceFps > 0.1 && frameCount > 0
            ? (frameCount / sourceFps) * 1000.0
            : 0.0;

        double effectiveFps = sourceFps > 0.1 ? Math.Min(fps, sourceFps) : fps;
        using var frame = new Mat();

        double nextTargetMs = 0.0;
        double lastSampledMs = -1.0;
        int grabbedIndex = 0;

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

            bool shouldSample = lastSampledMs < 0.0 || posMsec >= nextTargetMs - 1.0;
            if (!shouldSample)
            {
                continue;
            }

            if (!capture.Retrieve(frame) || frame.Empty())
            {
                continue;
            }

            double timeSec = Math.Round(Math.Max(0.0, posMsec) / 1000.0, 3);
            lastSampledMs = posMsec;
            nextTargetMs = posMsec + intervalMs;

            onFrame(new SampledFrame(timeSec, frame, frame.Width, frame.Height));

            if (progress is not null && estimatedDurationMs > 1.0)
            {
                progress.Report(Math.Clamp(posMsec / estimatedDurationMs, 0.0, 0.99));
            }
        }

        progress?.Report(1.0);
        return Math.Round(effectiveFps, 2);
    }
}
