using System.ComponentModel.DataAnnotations;

namespace VeritasCue.Core.Settings;

public sealed class VisionOptions
{
    public const string SectionName = "Vision";

    public const string DefaultFaceDetectorModel = "vision/face_detection_yunet_2023mar.onnx";
    public const string DefaultLandmarkModel = "vision/lbfmodel.yaml";

    [Range(1.0, 30.0)]
    public double SampleFps { get; set; } = 5.0;

    [Range(0.2, 5.0)]
    public double IdleSampleFps { get; set; } = 1.0;

    [Range(1.0, 60.0)]
    public double NoFaceIdleThresholdSec { get; set; } = 5.0;

    [Range(5.0, 60.0)]
    public double BlinkSampleFps { get; set; } = 15.0;

    [Required]
    public string FaceDetectorModel { get; set; } = DefaultFaceDetectorModel;

    [Required]
    public string LandmarkModel { get; set; } = DefaultLandmarkModel;

    [Range(0.1, 0.99)]
    public float ScoreThreshold { get; set; } = 0.7f;

    [Range(0.05, 0.95)]
    public float NmsThreshold { get; set; } = 0.3f;

    [Range(320, 1920)]
    public int MaxDetectionDimension { get; set; } = 640;

    [Range(16.0, 400.0)]
    public double MinFaceSizePx { get; set; } = 40.0;
}
