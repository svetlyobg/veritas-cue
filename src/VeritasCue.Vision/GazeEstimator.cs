using OpenCvSharp;

namespace VeritasCue.Vision;

public sealed record GazeEstimate(double GazeXDeg, double GazeYDeg, string Direction);

/// <summary>
/// Estimates coarse approximate gaze direction by combining head yaw/pitch with the
/// dark-region centroid offset inside each eye ROI (SPEC §3.3, §6.8).
/// Strictly §8 compliant: never measures or reports pupil size or dilation.
/// </summary>
public static class GazeEstimator
{
    public const double EyeOffsetScaleDeg = 18.0;

    public static GazeEstimate? Estimate(Mat grayFrame, IReadOnlyList<Point2f> landmarks, HeadPose? pose)
    {
        if (grayFrame.Empty() || landmarks.Count < 48)
        {
            return null;
        }

        (double dx, double dy)? leftOffset = EstimateEyeDarkCentroidOffset(grayFrame, landmarks, 36, 41);
        (double dx, double dy)? rightOffset = EstimateEyeDarkCentroidOffset(grayFrame, landmarks, 42, 47);

        double eyeDx = 0.0;
        double eyeDy = 0.0;
        int count = 0;
        if (leftOffset is not null)
        {
            eyeDx += leftOffset.Value.dx;
            eyeDy += leftOffset.Value.dy;
            count++;
        }

        if (rightOffset is not null)
        {
            eyeDx += rightOffset.Value.dx;
            eyeDy += rightOffset.Value.dy;
            count++;
        }

        if (count > 0)
        {
            eyeDx /= count;
            eyeDy /= count;
        }

        double headYaw = pose?.YawDeg ?? 0.0;
        double headPitch = pose?.PitchDeg ?? 0.0;

        double gazeXDeg = Math.Round(Math.Clamp((0.65 * headYaw) + (eyeDx * EyeOffsetScaleDeg), -60.0, 60.0), 2);
        double gazeYDeg = Math.Round(Math.Clamp((0.65 * headPitch) + (eyeDy * EyeOffsetScaleDeg), -45.0, 45.0), 2);
        string direction = ClassifyDirection(gazeXDeg, gazeYDeg);

        return new GazeEstimate(gazeXDeg, gazeYDeg, direction);
    }

    public static string ClassifyDirection(double gazeXDeg, double gazeYDeg, double thresholdDeg = 12.0)
    {
        string horiz = gazeXDeg <= -thresholdDeg
            ? "left"
            : gazeXDeg >= thresholdDeg
                ? "right"
                : string.Empty;

        string vert = gazeYDeg <= -thresholdDeg
            ? "up"
            : gazeYDeg >= thresholdDeg
                ? "down"
                : string.Empty;

        if (horiz.Length == 0 && vert.Length == 0)
        {
            return "center";
        }

        if (horiz.Length == 0)
        {
            return vert;
        }

        if (vert.Length == 0)
        {
            return horiz;
        }

        return $"{vert}-{horiz}";
    }

    internal static (double Dx, double Dy)? EstimateEyeDarkCentroidOffset(
        Mat grayFrame,
        IReadOnlyList<Point2f> landmarks,
        int startIdx,
        int endIdx)
    {
        float minX = float.MaxValue;
        float minY = float.MaxValue;
        float maxX = float.MinValue;
        float maxY = float.MinValue;

        for (int i = startIdx; i <= endIdx; i++)
        {
            Point2f p = landmarks[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }

        int x = Math.Clamp((int)Math.Floor(minX), 0, grayFrame.Width - 1);
        int y = Math.Clamp((int)Math.Floor(minY), 0, grayFrame.Height - 1);
        int w = Math.Clamp((int)Math.Ceiling(maxX - minX), 1, grayFrame.Width - x);
        int h = Math.Clamp((int)Math.Ceiling(maxY - minY), 1, grayFrame.Height - y);

        if (w < 6 || h < 4)
        {
            return null;
        }

        using var eyeRoi = new Mat(grayFrame, new Rect(x, y, w, h));

        // Find weighted centroid of the darkest 25% pixels in the eye ROI (coarse gaze only).
        double minVal = 255.0;
        double maxVal = 0.0;
        Cv2.MinMaxLoc(eyeRoi, out minVal, out maxVal);
        double darkCutoff = minVal + ((maxVal - minVal) * 0.25);

        double sumX = 0.0;
        double sumY = 0.0;
        double totalWeight = 0.0;

        for (int row = 0; row < h; row++)
        {
            for (int col = 0; col < w; col++)
            {
                byte intensity = eyeRoi.At<byte>(row, col);
                if (intensity <= darkCutoff)
                {
                    double weight = Math.Max(1.0, (darkCutoff - intensity) + 1.0);
                    sumX += col * weight;
                    sumY += row * weight;
                    totalWeight += weight;
                }
            }
        }

        if (totalWeight <= 0.0)
        {
            return (0.0, 0.0);
        }

        double cx = sumX / totalWeight;
        double cy = sumY / totalWeight;
        double normX = Math.Clamp(((cx / (w - 1.0)) * 2.0) - 1.0, -1.0, 1.0);
        double normY = Math.Clamp(((cy / (h - 1.0)) * 2.0) - 1.0, -1.0, 1.0);
        return (normX, normY);
    }
}
