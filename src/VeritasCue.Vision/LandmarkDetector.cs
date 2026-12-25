using OpenCvSharp;
using OpenCvSharp.Face;
using VeritasCue.Core.Models;

namespace VeritasCue.Vision;

/// <summary>
/// Detects 68 facial landmarks using OpenCV <see cref="FacemarkLBF"/> (<c>lbfmodel.yaml</c>).
/// Crops a padded ROI around the face box before fitting for CPU speed, then maps points back to frame coordinates.
/// </summary>
public sealed class LandmarkDetector : IDisposable
{
    private readonly FacemarkLBF _facemark;

    public LandmarkDetector(string lbfModelPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lbfModelPath);
        if (!File.Exists(lbfModelPath))
        {
            throw new FileNotFoundException("FacemarkLBF landmark model not found.", lbfModelPath);
        }

        _facemark = FacemarkLBF.Create();
        _facemark.LoadModel(lbfModelPath);
    }

    public Point2f[]? Detect(Mat grayFrame, FaceBox faceBox)
    {
        ArgumentNullException.ThrowIfNull(grayFrame);
        if (grayFrame.Empty() || faceBox.Width < 10 || faceBox.Height < 10)
        {
            return null;
        }

        return DetectCore(grayFrame, faceBox, isBgr: false);
    }

    /// <summary>
    /// Crops only the padded face ROI from a BGR frame and converts that small ROI to grayscale
    /// before fitting 68 landmarks. Avoids full-frame color conversion on dense blink frames.
    /// </summary>
    public Point2f[]? DetectFromBgr(Mat bgrFrame, FaceBox faceBox)
    {
        ArgumentNullException.ThrowIfNull(bgrFrame);
        if (bgrFrame.Empty() || faceBox.Width < 10 || faceBox.Height < 10)
        {
            return null;
        }

        return DetectCore(bgrFrame, faceBox, isBgr: true);
    }

    private Point2f[]? DetectCore(Mat frame, FaceBox faceBox, bool isBgr)
    {
        int padX = (int)Math.Round(faceBox.Width * 0.35);
        int padY = (int)Math.Round(faceBox.Height * 0.35);
        int roiX = Math.Max(0, (int)Math.Floor(faceBox.X) - padX);
        int roiY = Math.Max(0, (int)Math.Floor(faceBox.Y) - padY);
        int roiRight = Math.Min(frame.Width, (int)Math.Ceiling(faceBox.X + faceBox.Width) + padX);
        int roiBottom = Math.Min(frame.Height, (int)Math.Ceiling(faceBox.Y + faceBox.Height) + padY);
        int roiW = roiRight - roiX;
        int roiH = roiBottom - roiY;
        if (roiW < 16 || roiH < 16)
        {
            return null;
        }

        using var roiSlice = new Mat(frame, new Rect(roiX, roiY, roiW, roiH));
        Mat? grayRoi = null;
        try
        {
            Mat fitInput = roiSlice;
            if (isBgr)
            {
                grayRoi = new Mat();
                Cv2.CvtColor(roiSlice, grayRoi, ColorConversionCodes.BGR2GRAY);
                fitInput = grayRoi;
            }

            var localRect = new Rect(
                Math.Clamp((int)Math.Round(faceBox.X) - roiX, 0, roiW - 1),
                Math.Clamp((int)Math.Round(faceBox.Y) - roiY, 0, roiH - 1),
                Math.Clamp((int)Math.Round(faceBox.Width), 1, roiW),
                Math.Clamp((int)Math.Round(faceBox.Height), 1, roiH));

            using InputArray facesArray = InputArray.Create(new[] { localRect });
            bool ok = _facemark.Fit(fitInput, facesArray, out Point2f[][] landmarks);
            if (!ok || landmarks.Length == 0 || landmarks[0].Length < 68)
            {
                return null;
            }

            Point2f[] pts = landmarks[0];
            var mapped = new Point2f[68];
            for (int i = 0; i < 68; i++)
            {
                mapped[i] = new Point2f(pts[i].X + roiX, pts[i].Y + roiY);
            }

            return mapped;
        }
        finally
        {
            grayRoi?.Dispose();
        }
    }

    public void Dispose()
    {
        _facemark.Dispose();
    }
}
