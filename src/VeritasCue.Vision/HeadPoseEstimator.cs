using OpenCvSharp;

namespace VeritasCue.Vision;

public sealed record HeadPose(double YawDeg, double PitchDeg, double RollDeg);

/// <summary>
/// Estimates 3D head pose (yaw, pitch, roll in degrees) using <see cref="Cv2.SolvePnP"/>
/// on 6 canonical 3D facial points from 68 landmarks (SPEC §3.3).
/// </summary>
public static class HeadPoseEstimator
{
    private static readonly Point3f[] ModelPoints3D =
    [
        new(0.0f, 0.0f, 0.0f),          // Nose tip (30)
        new(0.0f, -330.0f, -65.0f),     // Chin (8)
        new(-225.0f, 170.0f, -135.0f),  // Left eye outer corner (36)
        new(225.0f, 170.0f, -135.0f),   // Right eye outer corner (45)
        new(-150.0f, -150.0f, -125.0f), // Left mouth corner (48)
        new(150.0f, -150.0f, -125.0f),  // Right mouth corner (54)
    ];

    public static HeadPose? Estimate(IReadOnlyList<Point2f> landmarks, int frameWidth, int frameHeight)
    {
        if (landmarks.Count < 68 || frameWidth <= 0 || frameHeight <= 0)
        {
            return null;
        }

        Point2f[] imagePoints =
        [
            landmarks[30],
            landmarks[8],
            landmarks[36],
            landmarks[45],
            landmarks[48],
            landmarks[54],
        ];

        return EstimateFromCanonicalPoints(imagePoints, frameWidth, frameHeight);
    }

    public static HeadPose? EstimateFromCanonicalPoints(
        IReadOnlyList<Point2f> sixPoints,
        int frameWidth,
        int frameHeight)
    {
        if (sixPoints.Count != 6 || frameWidth <= 0 || frameHeight <= 0)
        {
            return null;
        }

        double focalLength = frameWidth;
        double cx = frameWidth * 0.5;
        double cy = frameHeight * 0.5;

        using var objPts = Mat.FromArray(ModelPoints3D);
        using var imgPts = Mat.FromArray(sixPoints.ToArray());
        using var cameraMatrix = new Mat(3, 3, MatType.CV_64FC1);
        cameraMatrix.Set(0, 0, focalLength);
        cameraMatrix.Set(0, 1, 0.0);
        cameraMatrix.Set(0, 2, cx);
        cameraMatrix.Set(1, 0, 0.0);
        cameraMatrix.Set(1, 1, focalLength);
        cameraMatrix.Set(1, 2, cy);
        cameraMatrix.Set(2, 0, 0.0);
        cameraMatrix.Set(2, 1, 0.0);
        cameraMatrix.Set(2, 2, 1.0);

        using var distCoeffs = Mat.Zeros(4, 1, MatType.CV_64FC1);
        using var rvec = new Mat();
        using var tvec = new Mat();

        Cv2.SolvePnP(
            objPts,
            imgPts,
            cameraMatrix,
            distCoeffs,
            rvec,
            tvec,
            useExtrinsicGuess: false,
            flags: SolvePnPMethod.Iterative);

        if (rvec.Empty() || tvec.Empty())
        {
            return null;
        }

        using var rotMat = new Mat();
        Cv2.Rodrigues(rvec, rotMat);

        double r00 = rotMat.At<double>(0, 0);
        double r10 = rotMat.At<double>(1, 0);
        double r20 = rotMat.At<double>(2, 0);
        double r21 = rotMat.At<double>(2, 1);
        double r22 = rotMat.At<double>(2, 2);

        double sy = Math.Sqrt((r00 * r00) + (r10 * r10));
        bool singular = sy < 1e-6;

        double pitchRad;
        double yawRad;
        double rollRad;
        if (!singular)
        {
            pitchRad = Math.Atan2(r21, r22);
            yawRad = Math.Atan2(-r20, sy);
            rollRad = Math.Atan2(r10, r00);
        }
        else
        {
            pitchRad = Math.Atan2(-rotMat.At<double>(1, 2), rotMat.At<double>(1, 1));
            yawRad = Math.Atan2(-r20, sy);
            rollRad = 0.0;
        }

        // Normalize angles to [-90, 90] deg to prevent +/-180 PnP sign flips.
        double pitchDeg = NormalizeAngleDeg(pitchRad * (180.0 / Math.PI));
        double yawDeg = NormalizeAngleDeg(yawRad * (180.0 / Math.PI));
        double rollDeg = NormalizeAngleDeg(rollRad * (180.0 / Math.PI));

        return new HeadPose(
            Math.Round(Math.Clamp(yawDeg, -90.0, 90.0), 2),
            Math.Round(Math.Clamp(pitchDeg, -90.0, 90.0), 2),
            Math.Round(Math.Clamp(rollDeg, -90.0, 90.0), 2));
    }

    public static double ComputeAngularDeltaDeg(HeadPose previous, HeadPose current)
    {
        double dy = current.YawDeg - previous.YawDeg;
        double dp = current.PitchDeg - previous.PitchDeg;
        double dr = current.RollDeg - previous.RollDeg;
        return Math.Round(Math.Sqrt((dy * dy) + (dp * dp) + (dr * dr)), 3);
    }

    private static double NormalizeAngleDeg(double deg)
    {
        while (deg > 90.0)
        {
            deg -= 180.0;
        }

        while (deg < -90.0)
        {
            deg += 180.0;
        }

        return deg;
    }
}
