using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenCvSharp;
using VeritasCue.Core.Models;
using VeritasCue.Vision;

namespace VeritasCue.App.ViewModels;

public enum FaceCamMode
{
    Subject,
    ActiveSpeaker,
}

/// <summary>One face track box in video pixels, for the debug overlay.</summary>
public sealed record FaceTrackOverlayItem(double X, double Y, double Width, double Height, string Label);

/// <summary>
/// Renders a zoomed, 0.5 s-smoothed crop of the subject's (or currently speaking person's) face from OpenCV frames into a separate WPF
/// <see cref="BitmapSource"/> (outside LibVLC), with simple neutral markers for blink, approximate gaze,
/// and head pose (SPEC §7 M8, §8).
/// </summary>
public sealed partial class FaceCamViewModel : ObservableObject, IDisposable
{
    public const double SmoothingWindowSec = 0.5;
    private const int OutputSizePx = 220;

    private readonly object _captureLock = new();
    private VideoCapture? _capture;
    private string? _loadedVideoPath;
    private double _lastCapturePosSec = -10.0;
    private IReadOnlyList<VisionSample> _samples = [];
    private int _renderInFlight;
    private double _pendingTimeSec = double.NaN;
    private bool _disposed;

    [ObservableProperty] private bool _showFaceCam = true;
    [ObservableProperty] private bool _hasVisionData;
    [ObservableProperty] private bool _hasFaceAtCurrentTime;
    [ObservableProperty] private BitmapSource? _frameImage;
    [ObservableProperty] private string _statusReadout = string.Empty;

    [ObservableProperty] private FaceCamMode _mode = FaceCamMode.Subject;
    [ObservableProperty] private bool _hasFaceTracks;
    [ObservableProperty] private bool _showTrackOverlay;
    [ObservableProperty] private IReadOnlyList<FaceTrackOverlayItem> _overlayItems = [];
    [ObservableProperty] private double _videoWidth = 1920;
    [ObservableProperty] private double _videoHeight = 1080;

    private IReadOnlyList<FaceTrackInfo> _tracks = [];
    private Dictionary<string, IReadOnlyList<VisionSample>> _samplesByTrack = [];
    private Dictionary<string, string> _speakerByTrack = [];
    private IReadOnlyDictionary<string, string?> _speakerLabels = new Dictionary<string, string?>();
    private IReadOnlyList<double> _shotCuts = [];
    private ActiveSpeakerTimeline? _activeSpeaker;
    private string? _shownTrackId;
    private double _currentTimeSec;

    public bool IsFaceCamVisible => ShowFaceCam && HasVisionData && (HasFaceAtCurrentTime || Mode == FaceCamMode.ActiveSpeaker);

    /// <summary>In active-speaker mode an unknown speaker is shown as "not on screen", never as a guessed face.</summary>
    public bool IsPlaceholderVisible => Mode == FaceCamMode.ActiveSpeaker && !HasFaceAtCurrentTime;

    public string Title => Mode == FaceCamMode.ActiveSpeaker ? "Face Cam (active speaker)" : "Face Cam (subject)";

    public bool IsSubjectMode
    {
        get => Mode == FaceCamMode.Subject;
        set => Mode = value ? FaceCamMode.Subject : FaceCamMode.ActiveSpeaker;
    }

    public bool IsActiveSpeakerMode
    {
        get => Mode == FaceCamMode.ActiveSpeaker;
        set => Mode = value ? FaceCamMode.ActiveSpeaker : FaceCamMode.Subject;
    }

    partial void OnModeChanged(FaceCamMode value)
    {
        OnPropertyChanged(nameof(IsSubjectMode));
        OnPropertyChanged(nameof(IsActiveSpeakerMode));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(IsFaceCamVisible));
        OnPropertyChanged(nameof(IsPlaceholderVisible));
        FrameImage = null;
        UpdateAtTime(_currentTimeSec);
    }

    partial void OnShowTrackOverlayChanged(bool value) => UpdateOverlay(_currentTimeSec);

    public void UpdateSpeakerLabels(IReadOnlyDictionary<string, string?> labels)
    {
        _speakerLabels = labels;
        UpdateAtTime(_currentTimeSec);
    }

    partial void OnShowFaceCamChanged(bool value)
    {
        OnPropertyChanged(nameof(IsFaceCamVisible));
        if (value && HasVisionData && !double.IsNaN(_pendingTimeSec))
        {
            RequestFrameAt(_pendingTimeSec);
        }
    }

    partial void OnHasVisionDataChanged(bool value) => OnPropertyChanged(nameof(IsFaceCamVisible));
    partial void OnHasFaceAtCurrentTimeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsFaceCamVisible));
        OnPropertyChanged(nameof(IsPlaceholderVisible));
    }

    public void LoadFromReport(AnalysisReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        string? videoPath = !string.IsNullOrWhiteSpace(report.Source.LocalPath) && File.Exists(report.Source.LocalPath)
            ? report.Source.LocalPath
            : null;

        IReadOnlyList<VisionSample> samples = report.Vision?.Samples ?? [];
        _tracks = report.Vision?.FaceTracks ?? [];
        _shotCuts = report.Vision?.ShotCuts ?? [];
        IReadOnlyList<FaceSpeakerLink> links = report.Vision?.FaceSpeakerLinks ?? [];
        _samplesByTrack = _tracks.ToDictionary(
            t => t.TrackId,
            t => (IReadOnlyList<VisionSample>)t.Samples
                .Select(s => new VisionSample(s.TimeSec, true, null, null, null, null, null, null, s.Box))
                .ToList(),
            StringComparer.Ordinal);
        _speakerByTrack = links
            .Where(l => l.IsReliable)
            .GroupBy(l => l.TrackId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().SpeakerId, StringComparer.Ordinal);
        _speakerLabels = (report.Diarization?.Speakers ?? [])
            .ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal);
        _activeSpeaker = _tracks.Count > 0
            ? ActiveSpeakerTimeline.Build(_tracks, links, report.Diarization?.Turns ?? [], report.Probe.DurationSec, _shotCuts)
            : null;
        VideoWidth = report.Probe.Width is > 0 ? report.Probe.Width.Value : 1920;
        VideoHeight = report.Probe.Height is > 0 ? report.Probe.Height.Value : 1080;
        HasFaceTracks = _tracks.Count > 0;
        _currentTimeSec = 0.0;
        _shownTrackId = null;
        if (!HasFaceTracks)
        {
            Mode = FaceCamMode.Subject;
        }

        bool hasAnyFace = videoPath is not null && samples.Any(s => s.FaceFound && s.FaceBox is not null);

        lock (_captureLock)
        {
            if (!string.Equals(_loadedVideoPath, videoPath, StringComparison.OrdinalIgnoreCase))
            {
                _capture?.Dispose();
                _capture = null;
                _loadedVideoPath = videoPath;
                _lastCapturePosSec = -10.0;
            }
        }

        _samples = samples;
        HasVisionData = hasAnyFace;
        HasFaceAtCurrentTime = false;
        FrameImage = null;
        StatusReadout = string.Empty;

        UpdateAtTime(0.0);
    }

    public void UpdateAtTime(double timeSec)
    {
        _currentTimeSec = timeSec;
        UpdateOverlay(timeSec);

        if (_disposed || !HasVisionData || _samples.Count == 0)
        {
            HasFaceAtCurrentTime = false;
            return;
        }

        ActiveFaceSpan? active = Mode == FaceCamMode.ActiveSpeaker ? _activeSpeaker?.At(timeSec) : null;
        if (active?.TrackId != _shownTrackId)
        {
            // Never leave the previous person's picture up while the new crop is being decoded.
            _shownTrackId = active?.TrackId;
            FrameImage = null;
        }

        VisionSample? nearest = FindNearestSample(SamplesFor(timeSec), timeSec, maxDistanceSec: 0.45, _shotCuts);
        if (nearest is null || !nearest.FaceFound || nearest.FaceBox is null)
        {
            HasFaceAtCurrentTime = false;
            StatusReadout = string.Empty;
            return;
        }

        HasFaceAtCurrentTime = true;
        StatusReadout = active?.TrackId is not null ? FormatActiveReadout(active) : FormatNeutralReadout(nearest);

        if (!ShowFaceCam)
        {
            _pendingTimeSec = timeSec;
            return;
        }

        RequestFrameAt(timeSec);
    }

    /// <summary>Samples of the face to show at a given time: the subject, or whoever is speaking then.</summary>
    private IReadOnlyList<VisionSample> SamplesFor(double timeSec)
    {
        if (Mode == FaceCamMode.Subject)
        {
            return _samples;
        }

        return _activeSpeaker?.At(timeSec)?.TrackId is string trackId &&
               _samplesByTrack.TryGetValue(trackId, out IReadOnlyList<VisionSample>? samples)
            ? samples
            : [];
    }

    private void UpdateOverlay(double timeSec)
    {
        if (!ShowTrackOverlay)
        {
            OverlayItems = [];
            return;
        }

        var items = new List<FaceTrackOverlayItem>(_tracks.Count);
        foreach (FaceTrackInfo track in _tracks)
        {
            if (ActiveSpeakerTimeline.FindSample(track, timeSec, _shotCuts) is { } sample)
            {
                items.Add(new FaceTrackOverlayItem(
                    sample.Box.X,
                    sample.Box.Y,
                    sample.Box.Width,
                    sample.Box.Height,
                    $"{track.TrackId} → {SpeakerName(track.TrackId) ?? "—"}"));
            }
        }

        OverlayItems = items;
    }

    private string? SpeakerName(string trackId)
    {
        if (!_speakerByTrack.TryGetValue(trackId, out string? speakerId))
        {
            return null;
        }

        return _speakerLabels.TryGetValue(speakerId, out string? label) && !string.IsNullOrWhiteSpace(label)
            ? label.Trim()
            : speakerId;
    }

    private string FormatActiveReadout(ActiveFaceSpan active) => active.Basis == ActiveFaceBasis.SpeakerLink
        ? $"{SpeakerName(active.TrackId!)} · {active.TrackId}"
        : $"{active.TrackId} · by lip motion only";

    /// <summary>
    /// Computes the subject face crop box smoothed over the trailing <paramref name="windowSec"/> window (default 0.5 s).
    /// </summary>
    public static FaceBox? ComputeSmoothedFaceBox(
        IReadOnlyList<VisionSample> samples,
        double timeSec,
        double windowSec = SmoothingWindowSec,
        IReadOnlyList<double>? shotCuts = null)
    {
        if (samples.Count == 0)
        {
            return null;
        }

        double winStart = timeSec - Math.Max(0.05, windowSec);
        int idx = FindSampleIndexAtOrBefore(samples, timeSec);
        if (idx < 0)
        {
            idx = 0;
        }

        double sumX = 0.0;
        double sumY = 0.0;
        double sumW = 0.0;
        double sumH = 0.0;
        double totalWeight = 0.0;

        for (int i = idx; i >= 0; i--)
        {
            VisionSample s = samples[i];
            if (s.TimeSec < winStart || !ShotCutDetector.IsSameShot(shotCuts, s.TimeSec, timeSec))
            {
                break;
            }

            if (!s.FaceFound || s.FaceBox is null)
            {
                continue;
            }

            double age = Math.Max(0.0, timeSec - s.TimeSec);
            double weight = Math.Max(0.2, 1.0 - (age / Math.Max(0.05, windowSec)));
            sumX += s.FaceBox.X * weight;
            sumY += s.FaceBox.Y * weight;
            sumW += s.FaceBox.Width * weight;
            sumH += s.FaceBox.Height * weight;
            totalWeight += weight;
        }

        if (totalWeight <= 0.0)
        {
            VisionSample? nearest = FindNearestSample(samples, timeSec, maxDistanceSec: 0.45, shotCuts);
            return nearest?.FaceBox;
        }

        return new FaceBox(
            Math.Round(sumX / totalWeight, 1),
            Math.Round(sumY / totalWeight, 1),
            Math.Round(sumW / totalWeight, 1),
            Math.Round(sumH / totalWeight, 1));
    }

    public static VisionSample? FindNearestSample(
        IReadOnlyList<VisionSample> samples,
        double timeSec,
        double maxDistanceSec = 0.45,
        IReadOnlyList<double>? shotCuts = null)
    {
        if (samples.Count == 0)
        {
            return null;
        }

        int idx = FindSampleIndexAtOrBefore(samples, timeSec);
        VisionSample? best = null;
        double bestDist = maxDistanceSec + 1e-6;

        for (int candidate = Math.Max(0, idx); candidate <= Math.Min(samples.Count - 1, idx + 1); candidate++)
        {
            double dist = Math.Abs(samples[candidate].TimeSec - timeSec);
            if (dist < bestDist && ShotCutDetector.IsSameShot(shotCuts, samples[candidate].TimeSec, timeSec))
            {
                bestDist = dist;
                best = samples[candidate];
            }
        }

        return best;
    }

    private void RequestFrameAt(double timeSec)
    {
        _pendingTimeSec = timeSec;
        if (Interlocked.CompareExchange(ref _renderInFlight, 1, 0) != 0)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        _ = Task.Run(() =>
        {
            try
            {
                while (!_disposed)
                {
                    double targetTime = Interlocked.Exchange(ref _pendingTimeSec, double.NaN);
                    if (double.IsNaN(targetTime))
                    {
                        break;
                    }

                    FaceCamMode mode = Mode;
                    string? trackId = mode == FaceCamMode.ActiveSpeaker ? _activeSpeaker?.At(targetTime)?.TrackId : null;
                    BitmapSource? bmp = RenderFaceCropFrame(targetTime);
                    if (bmp is not null && !_disposed)
                    {
                        dispatcher?.BeginInvoke(() =>
                        {
                            // Drop a crop that finished after the shown person changed.
                            if (!_disposed && mode == Mode && trackId == _shownTrackId)
                            {
                                FrameImage = bmp;
                            }
                        });
                    }
                }
            }
            catch
            {
                // Best-effort face cam preview; never crash UI on frame decode error.
            }
            finally
            {
                Interlocked.Exchange(ref _renderInFlight, 0);
                if (!_disposed && !double.IsNaN(_pendingTimeSec))
                {
                    RequestFrameAt(_pendingTimeSec);
                }
            }
        });
    }

    private BitmapSource? RenderFaceCropFrame(double timeSec)
    {
        IReadOnlyList<VisionSample> samples = SamplesFor(timeSec);
        FaceBox? smoothed = ComputeSmoothedFaceBox(samples, timeSec, shotCuts: _shotCuts);
        VisionSample? sample = FindNearestSample(samples, timeSec, maxDistanceSec: 0.45, _shotCuts);
        if (smoothed is null || sample is null || !sample.FaceFound)
        {
            return null;
        }

        using var frame = new Mat();
        lock (_captureLock)
        {
            if (_disposed || string.IsNullOrWhiteSpace(_loadedVideoPath))
            {
                return null;
            }

            if (_capture is null)
            {
                _capture = new VideoCapture(_loadedVideoPath);
                if (!_capture.IsOpened())
                {
                    _capture.Dispose();
                    _capture = null;
                    return null;
                }
            }

            double delta = timeSec - _lastCapturePosSec;
            if (delta < -0.05 || delta > 0.40)
            {
                _capture.Set(VideoCaptureProperties.PosMsec, Math.Max(0.0, timeSec * 1000.0));
                if (!_capture.Read(frame) || frame.Empty())
                {
                    return null;
                }

                _lastCapturePosSec = _capture.Get(VideoCaptureProperties.PosMsec) / 1000.0;
            }
            else
            {
                bool readAny = false;
                while (_lastCapturePosSec < timeSec - 0.03)
                {
                    if (!_capture.Grab())
                    {
                        break;
                    }

                    _lastCapturePosSec = _capture.Get(VideoCaptureProperties.PosMsec) / 1000.0;
                    readAny = true;
                }

                if (readAny)
                {
                    if (!_capture.Retrieve(frame) || frame.Empty())
                    {
                        return null;
                    }
                }
                else
                {
                    if (!_capture.Read(frame) || frame.Empty())
                    {
                        return null;
                    }

                    _lastCapturePosSec = _capture.Get(VideoCaptureProperties.PosMsec) / 1000.0;
                }
            }
        }

        // Compute square padded crop around smoothed subject face box
        double cx = smoothed.X + (smoothed.Width * 0.5);
        double cy = smoothed.Y + (smoothed.Height * 0.5);
        double side = Math.Max(smoothed.Width, smoothed.Height) * 1.55;
        int cropSize = Math.Clamp((int)Math.Round(side), 48, Math.Min(frame.Width, frame.Height));

        int cropX = Math.Clamp((int)Math.Round(cx - (cropSize * 0.5)), 0, Math.Max(0, frame.Width - cropSize));
        int cropY = Math.Clamp((int)Math.Round(cy - (cropSize * 0.5)), 0, Math.Max(0, frame.Height - cropSize));
        int safeW = Math.Min(cropSize, frame.Width - cropX);
        int safeH = Math.Min(cropSize, frame.Height - cropY);
        if (safeW < 16 || safeH < 16)
        {
            return null;
        }

        using var roi = new Mat(frame, new OpenCvSharp.Rect(cropX, cropY, safeW, safeH));
        using var resized = new Mat();
        Cv2.Resize(roi, resized, new OpenCvSharp.Size(OutputSizePx, OutputSizePx), 0, 0, InterpolationFlags.Linear);

        DrawNeutralMarkers(resized, sample);

        int stride = resized.Width * 3;
        byte[] pixels = new byte[stride * resized.Height];
        Marshal.Copy(resized.Data, pixels, 0, pixels.Length);

        BitmapSource bmp = BitmapSource.Create(
            resized.Width,
            resized.Height,
            96,
            96,
            PixelFormats.Bgr24,
            null,
            pixels,
            stride);
        bmp.Freeze();
        return bmp;
    }

    private static void DrawNeutralMarkers(Mat canvas, VisionSample sample)
    {
        int w = canvas.Width;
        int h = canvas.Height;

        // 1. Head pose direction vector (top-left dial)
        if (sample.YawDeg.HasValue && sample.PitchDeg.HasValue)
        {
            var origin = new OpenCvSharp.Point(28, 28);
            Cv2.Circle(canvas, origin, 18, new Scalar(70, 78, 92), 1, LineTypes.AntiAlias);
            int dx = Math.Clamp((int)Math.Round(sample.YawDeg.Value * 0.45), -16, 16);
            int dy = Math.Clamp((int)Math.Round(sample.PitchDeg.Value * 0.45), -16, 16);
            Cv2.ArrowedLine(
                canvas,
                origin,
                new OpenCvSharp.Point(origin.X + dx, origin.Y + dy),
                new Scalar(240, 201, 76), // #4CC9F0 in BGR
                2,
                LineTypes.AntiAlias,
                0,
                0.35);
        }

        // 2. Approximate gaze direction vector (top-right dial)
        if (sample.GazeX.HasValue && sample.GazeY.HasValue)
        {
            var origin = new OpenCvSharp.Point(w - 28, 28);
            Cv2.Circle(canvas, origin, 18, new Scalar(70, 78, 92), 1, LineTypes.AntiAlias);
            int dx = Math.Clamp((int)Math.Round(sample.GazeX.Value * 0.45), -16, 16);
            int dy = Math.Clamp((int)Math.Round(sample.GazeY.Value * 0.45), -16, 16);
            Cv2.ArrowedLine(
                canvas,
                origin,
                new OpenCvSharp.Point(origin.X + dx, origin.Y + dy),
                new Scalar(255, 125, 199), // #C77DFF in BGR
                2,
                LineTypes.AntiAlias,
                0,
                0.35);
        }

        // 3. Blink highlight frame & badge
        if (sample.IsBlink)
        {
            Cv2.Rectangle(canvas, new OpenCvSharp.Rect(2, 2, w - 4, h - 4), new Scalar(158, 23, 181), 3);
            Cv2.Rectangle(canvas, new OpenCvSharp.Rect(8, h - 26, 56, 18), new Scalar(158, 23, 181), -1);
            Cv2.PutText(
                canvas,
                "BLINK",
                new OpenCvSharp.Point(13, h - 13),
                HersheyFonts.HersheySimplex,
                0.42,
                new Scalar(255, 255, 255),
                1,
                LineTypes.AntiAlias);
        }
    }

    private static string FormatNeutralReadout(VisionSample s)
    {
        var parts = new List<string>(3);
        if (s.Ear.HasValue)
        {
            parts.Add(s.IsBlink
                ? FormattableString.Invariant($"BLINK · EAR {s.Ear.Value:0.00}")
                : FormattableString.Invariant($"EAR {s.Ear.Value:0.00}"));
        }

        if (!string.IsNullOrWhiteSpace(s.GazeDirection))
        {
            parts.Add($"Gaze {s.GazeDirection}");
        }

        if (s.YawDeg.HasValue && s.PitchDeg.HasValue)
        {
            parts.Add(FormattableString.Invariant($"Yaw {s.YawDeg.Value:+0;-0;0}° Pitch {s.PitchDeg.Value:+0;-0;0}°"));
        }

        return string.Join(" · ", parts);
    }

    private static int FindSampleIndexAtOrBefore(IReadOnlyList<VisionSample> samples, double timeSec)
    {
        int lo = 0;
        int hi = samples.Count - 1;
        int best = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (samples[mid].TimeSec <= timeSec)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_captureLock)
        {
            _capture?.Dispose();
            _capture = null;
        }
    }
}
