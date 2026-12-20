namespace VeritasCue.Diarization;

public sealed class DiarizationOptions
{
    public const string SectionName = "Diarization";

    public string SegmentationModelPath { get; set; } = "diarization/pyannote-segmentation-3-0.onnx";

    public string EmbeddingModelPath { get; set; } = "diarization/wespeaker_en_voxceleb_resnet34.onnx";

    public int? NumSpeakers { get; set; }

    /// <summary>
    /// Fast-clustering threshold when <see cref="NumSpeakers"/> is null.
    /// Calibrated to 0.7 in M3.5 spike on bg/en single- and multi-speaker clips.
    /// </summary>
    public double Threshold { get; set; } = 0.7;

    public double MinDurationOnSec { get; set; } = 0.3;

    public double MinDurationOffSec { get; set; } = 0.5;

    public double WindowShiftRatio { get; set; } = 0.1;

    public int NumThreads { get; set; } = Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2));
}
