using OpenCvSharp;
using VeritasCue.Core.Models;

namespace VeritasCue.Vision;

public sealed record DetectedFace(
    FaceBox Box,
    float Confidence,
    Point2f RightEye,
    Point2f LeftEye,
    Point2f NoseTip,
    Point2f RightMouth,
    Point2f LeftMouth);

public sealed record SubjectFaceSelection(
    DetectedFace? Subject,
    int FaceCount,
    bool IsUncertain);

/// <summary>
/// Wraps OpenCV <see cref="FaceDetectorYN"/> (YuNet ONNX) and tracks the subject's face
/// (largest/most central stable face) while reporting multi-face uncertainty (SPEC §3.3, §6.8).
/// </summary>
public sealed class FaceDetector : IDisposable
{
    public const double DefaultMinFaceSizePx = 40.0;
    public const double MinAspectRatio = 0.45;
    public const double MaxAspectRatio = 2.20;

    private readonly string _yunetModelPath;
    private readonly float _scoreThreshold;
    private readonly float _nmsThreshold;
    private readonly int _maxDetectionDimension;
    private readonly double _minFaceSizePx;
    private FaceDetectorYN? _detector;
    private Size _configuredInputSize;

    public FaceDetector(
        string yunetModelPath,
        float scoreThreshold = 0.7f,
        float nmsThreshold = 0.3f,
        int maxDetectionDimension = 640,
        double minFaceSizePx = DefaultMinFaceSizePx)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(yunetModelPath);
        if (!File.Exists(yunetModelPath))
        {
            throw new FileNotFoundException("YuNet face detection model not found.", yunetModelPath);
        }

        _yunetModelPath = yunetModelPath;
        _scoreThreshold = scoreThreshold;
        _nmsThreshold = nmsThreshold;
        _maxDetectionDimension = Math.Clamp(maxDetectionDimension, 320, 1920);
        _minFaceSizePx = Math.Clamp(minFaceSizePx, 16.0, 400.0);
        _configuredInputSize = default;
    }

    public static bool IsValidFaceBox(FaceBox box, double minFaceSizePx = DefaultMinFaceSizePx)
    {
        if (box.Width < minFaceSizePx || box.Height < minFaceSizePx)
        {
            return false;
        }

        double aspect = box.Width / box.Height;
        return aspect >= MinAspectRatio && aspect <= MaxAspectRatio;
    }

    public IReadOnlyList<DetectedFace> Detect(Mat bgrFrame)
    {
        ArgumentNullException.ThrowIfNull(bgrFrame);
        if (bgrFrame.Empty())
        {
            return [];
        }

        int origW = bgrFrame.Width;
        int origH = bgrFrame.Height;
        double scale = 1.0;
        Mat inputMat = bgrFrame;
        Mat? resized = null;

        try
        {
            int maxDim = Math.Max(origW, origH);
            if (maxDim > _maxDetectionDimension)
            {
                scale = (double)_maxDetectionDimension / maxDim;
                int newW = Math.Max(64, (int)Math.Round(origW * scale));
                int newH = Math.Max(64, (int)Math.Round(origH * scale));
                resized = new Mat();
                Cv2.Resize(bgrFrame, resized, new Size(newW, newH), 0, 0, InterpolationFlags.Area);
                inputMat = resized;
            }

            var inputSize = new Size(inputMat.Width, inputMat.Height);
            if (_detector is null || inputSize != _configuredInputSize)
            {
                _detector?.Dispose();
                _detector = FaceDetectorYN.Create(
                    _yunetModelPath,
                    string.Empty,
                    inputSize,
                    _scoreThreshold,
                    _nmsThreshold,
                    topK: 50);
                _configuredInputSize = inputSize;
            }

            using var faces = new Mat();
            _detector.Detect(inputMat, faces);
            int rows = faces.Rows;
            if (faces.Empty() || rows == 0)
            {
                return [];
            }

            double invScale = 1.0 / scale;
            var results = new List<DetectedFace>(rows);
            for (int i = 0; i < rows; i++)
            {
                double x = Math.Clamp(faces.At<float>(i, 0) * invScale, 0.0, origW - 1.0);
                double y = Math.Clamp(faces.At<float>(i, 1) * invScale, 0.0, origH - 1.0);
                double w = Math.Clamp(faces.At<float>(i, 2) * invScale, 1.0, origW - x);
                double h = Math.Clamp(faces.At<float>(i, 3) * invScale, 1.0, origH - y);

                var rightEye = new Point2f((float)(faces.At<float>(i, 4) * invScale), (float)(faces.At<float>(i, 5) * invScale));
                var leftEye = new Point2f((float)(faces.At<float>(i, 6) * invScale), (float)(faces.At<float>(i, 7) * invScale));
                var nose = new Point2f((float)(faces.At<float>(i, 8) * invScale), (float)(faces.At<float>(i, 9) * invScale));
                var rightMouth = new Point2f((float)(faces.At<float>(i, 10) * invScale), (float)(faces.At<float>(i, 11) * invScale));
                var leftMouth = new Point2f((float)(faces.At<float>(i, 12) * invScale), (float)(faces.At<float>(i, 13) * invScale));
                float score = faces.At<float>(i, 14);

                var box = new FaceBox(Math.Round(x, 1), Math.Round(y, 1), Math.Round(w, 1), Math.Round(h, 1));
                if (!IsValidFaceBox(box, _minFaceSizePx))
                {
                    continue;
                }

                results.Add(new DetectedFace(
                    box,
                    score,
                    rightEye,
                    leftEye,
                    nose,
                    rightMouth,
                    leftMouth));
            }

            return results;
        }
        finally
        {
            resized?.Dispose();
        }
    }

    public void Dispose()
    {
        _detector?.Dispose();
    }
}

/// <summary>
/// Pure tracking heuristic: picks the largest / most central stable face and detects
/// when multiple comparable faces make subject selection uncertain.
/// </summary>
public sealed class SubjectFaceTracker
{
    private FaceBox? _previousBox;

    /// <summary>Forgets the previous position, e.g. after a shot cut.</summary>
    public void Reset() => _previousBox = null;

    public SubjectFaceSelection Select(IReadOnlyList<DetectedFace> faces, int frameWidth, int frameHeight)
    {
        if (faces.Count == 0)
        {
            return new SubjectFaceSelection(null, 0, IsUncertain: false);
        }

        if (faces.Count == 1)
        {
            _previousBox = faces[0].Box;
            return new SubjectFaceSelection(faces[0], 1, IsUncertain: false);
        }

        double frameArea = Math.Max(1.0, (double)frameWidth * frameHeight);
        double centerX = frameWidth * 0.5;
        double centerY = frameHeight * 0.5;
        double maxDist = Math.Sqrt((centerX * centerX) + (centerY * centerY));

        var scored = new List<(DetectedFace Face, double Score, double BaseScore)>(faces.Count);
        foreach (DetectedFace face in faces)
        {
            double areaRatio = (face.Box.Width * face.Box.Height) / frameArea;
            double fcx = face.Box.X + (face.Box.Width * 0.5);
            double fcy = face.Box.Y + (face.Box.Height * 0.5);
            double distNorm = maxDist > 0 ? Math.Sqrt(((fcx - centerX) * (fcx - centerX)) + ((fcy - centerY) * (fcy - centerY))) / maxDist : 0.0;
            double centrality = Math.Clamp(1.0 - (0.45 * distNorm), 0.35, 1.0);
            double baseScore = areaRatio * centrality;

            double continuityBonus = 1.0;
            if (_previousBox is not null)
            {
                double iou = ComputeIoU(_previousBox, face.Box);
                continuityBonus = 1.0 + (1.5 * iou);
            }

            scored.Add((face, baseScore * continuityBonus, baseScore));
        }

        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        DetectedFace best = scored[0].Face;

        // Uncertain when a second face has comparable size/centrality (>= 70% of best base score).
        double bestBase = Math.Max(1e-9, scored[0].BaseScore);
        double runnerUpBase = scored[1].BaseScore;
        bool isUncertain = (runnerUpBase / bestBase) >= 0.70;

        _previousBox = best.Box;
        return new SubjectFaceSelection(best, faces.Count, isUncertain);
    }

    public static double ComputeIoU(FaceBox a, FaceBox b)
    {
        double x1 = Math.Max(a.X, b.X);
        double y1 = Math.Max(a.Y, b.Y);
        double x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        double y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);

        double interW = Math.Max(0.0, x2 - x1);
        double interH = Math.Max(0.0, y2 - y1);
        double interArea = interW * interH;
        if (interArea <= 0.0)
        {
            return 0.0;
        }

        double unionArea = (a.Width * a.Height) + (b.Width * b.Height) - interArea;
        return unionArea > 0.0 ? interArea / unionArea : 0.0;
    }
}
