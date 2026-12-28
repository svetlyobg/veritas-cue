using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;

namespace VeritasCue.Core.Pipeline;

public sealed record StageHashContext(
    int AudioStreamIndex = 0,
    long? WhisperModelSizeBytes = null,
    string? TranscriptHash = null,
    string? PromptFilesHash = null,
    string? SegmentationModelName = null,
    long? SegmentationModelSizeBytes = null,
    string? EmbeddingModelName = null,
    long? EmbeddingModelSizeBytes = null,
    string? SpeakerEditsHash = null,
    string? ImportedSrtIdentity = null,
    double? VisionSampleFps = null,
    string? FaceDetectorModelName = null,
    long? FaceDetectorModelSizeBytes = null,
    string? LandmarkModelName = null,
    long? LandmarkModelSizeBytes = null);

public sealed class JobStore
{
    public const string ManifestFileName = "job.json";

    private readonly string _jobsRootDirectory;

    public JobStore(string? jobsRootDirectory = null)
    {
        _jobsRootDirectory = string.IsNullOrWhiteSpace(jobsRootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VeritasCue",
                "jobs")
            : jobsRootDirectory;
    }

    public string JobsRootDirectory => _jobsRootDirectory;

    public string GetJobDirectory(string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        return Path.Combine(_jobsRootDirectory, jobId);
    }

    public static string ComputeLocalSourceIdentity(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string fullPath = Path.GetFullPath(filePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException("Input media file not found.", fullPath);
        }

        return $"local|{fullPath.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    public static string ComputeUrlSourceIdentity(string canonicalVideoIdOrUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalVideoIdOrUrl);
        return $"url|{canonicalVideoIdOrUrl.Trim()}";
    }

    public static string ComputeSettingsHash(AnalysisSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string json = JsonSerializer.Serialize(settings, VeritasJson.Context.AnalysisSettings);
        return ComputeSha256Hex(json);
    }

    /// <summary>
    /// Computes the job ID as the first 16 lowercase hex chars of SHA-256 over source identity only (SPEC §1.3).
    /// </summary>
    public static string ComputeJobId(string sourceIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceIdentity);
        return ComputeSha256Hex(sourceIdentity)[..16];
    }

    /// <summary>
    /// Computes the per-stage settings hash from only the settings that stage depends on,
    /// cumulatively incorporating upstream stage hashes (SPEC §1.3).
    /// </summary>
    public static string ComputeStageSettingsHash(
        PipelineStage stage,
        AnalysisSettings settings,
        StageHashContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        StageHashContext ctx = context ?? new StageHashContext();

        return stage switch
        {
            PipelineStage.Acquire or PipelineStage.Probe =>
                ComputeSha256Hex("stage:source-only"),

            PipelineStage.ExtractAudio =>
                ComputeSha256Hex($"extract|denoise={settings.Denoise}|stream={ctx.AudioStreamIndex}"),

            PipelineStage.Transcribe =>
                ComputeSha256Hex(string.Join('|',
                    "transcribe",
                    ComputeStageSettingsHash(PipelineStage.ExtractAudio, settings, ctx),
                    $"lang={settings.LanguageMode}",
                    $"model={Path.GetFileName(settings.WhisperModel)}",
                    $"size={ctx.WhisperModelSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}",
                    $"srt={ctx.ImportedSrtIdentity ?? settings.ImportedSrtPath ?? "none"}")),

            PipelineStage.Diarize =>
                ComputeSha256Hex(string.Join('|',
                    "diarize",
                    ComputeStageSettingsHash(PipelineStage.Transcribe, settings, ctx),
                    $"enabled={settings.EnableDiarization}",
                    $"numSpeakers={settings.NumSpeakers?.ToString(CultureInfo.InvariantCulture) ?? "auto"}",
                    $"threshold={settings.DiarizationThreshold.ToString("R", CultureInfo.InvariantCulture)}",
                    $"segModel={ctx.SegmentationModelName ?? "pyannote-segmentation-3-0.onnx"}",
                    $"segSize={ctx.SegmentationModelSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}",
                    $"embModel={ctx.EmbeddingModelName ?? "wespeaker_en_voxceleb_resnet34.onnx"}",
                    $"embSize={ctx.EmbeddingModelSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}")),

            PipelineStage.Acoustics =>
                ComputeSha256Hex(string.Join('|',
                    "acoustics",
                    ComputeStageSettingsHash(PipelineStage.Diarize, settings, ctx),
                    $"edits={ctx.SpeakerEditsHash ?? "none"}",
                    $"subject={settings.SubjectSpeaker ?? "auto"}",
                    $"baseline={settings.BaselineSec.ToString("R", CultureInfo.InvariantCulture)}",
                    $"ranges={FormatRanges(settings.SubjectRanges)}",
                    $"pitchZ={settings.Thresholds.PitchRobustZ.ToString("R", CultureInfo.InvariantCulture)}",
                    $"energyZ={settings.Thresholds.EnergyRobustZ.ToString("R", CultureInfo.InvariantCulture)}",
                    $"rateZ={settings.Thresholds.RateRobustZ.ToString("R", CultureInfo.InvariantCulture)}",
                    $"minPause={settings.Thresholds.MinPauseSec.ToString("R", CultureInfo.InvariantCulture)}",
                    $"pauseFactor={settings.Thresholds.PauseVsBaselineFactor.ToString("R", CultureInfo.InvariantCulture)}")),

            PipelineStage.Vision =>
                ComputeSha256Hex(string.Join('|',
                    "vision",
                    "linking=4", // Bump when face↔speaker linking output changes so old vision.json is recomputed.
                    $"enabled={settings.EnableVision}",
                    ComputeStageSettingsHash(PipelineStage.Diarize, settings, ctx),
                    $"edits={ctx.SpeakerEditsHash ?? "none"}",
                    $"subject={settings.SubjectSpeaker ?? "auto"}",
                    $"baseline={settings.BaselineSec.ToString("R", CultureInfo.InvariantCulture)}",
                    $"ranges={FormatRanges(settings.SubjectRanges)}",
                    $"fps={(ctx.VisionSampleFps ?? 5.0).ToString("R", CultureInfo.InvariantCulture)}",
                    $"faceModel={ctx.FaceDetectorModelName ?? "face_detection_yunet_2023mar.onnx"}",
                    $"faceSize={ctx.FaceDetectorModelSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}",
                    $"lbfModel={ctx.LandmarkModelName ?? "lbfmodel.yaml"}",
                    $"lbfSize={ctx.LandmarkModelSizeBytes?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}",
                    $"blinkZ={settings.Thresholds.BlinkRateRobustZ.ToString("R", CultureInfo.InvariantCulture)}",
                    $"gazeDeg={settings.Thresholds.GazeShiftDeg.ToString("R", CultureInfo.InvariantCulture)}",
                    $"headZ={settings.Thresholds.HeadMotionRobustZ.ToString("R", CultureInfo.InvariantCulture)}")),

            PipelineStage.Linguistics =>
                ComputeSha256Hex(string.Join('|',
                    "linguistics",
                    $"transcript={ctx.TranscriptHash ?? ComputeStageSettingsHash(PipelineStage.Diarize, settings, ctx)}",
                    $"edits={ctx.SpeakerEditsHash ?? "none"}",
                    $"subject={settings.SubjectSpeaker ?? "auto"}",
                    $"ranges={FormatRanges(settings.SubjectRanges)}",
                    $"enabled={settings.EnableLlm}",
                    $"llm={FormatLlm(settings.Llm)}",
                    $"minConf={settings.Thresholds.LlmMinConfidence.ToString("R", CultureInfo.InvariantCulture)}",
                    $"maxCues={settings.Thresholds.LlmMaxCuesPerWindow.ToString(CultureInfo.InvariantCulture)}",
                    $"prompts={ctx.PromptFilesHash ?? string.Empty}")),

            PipelineStage.Fusion =>
                ComputeSha256Hex(string.Join('|',
                    "fusion",
                    ComputeStageSettingsHash(PipelineStage.Diarize, settings, ctx),
                    ComputeStageSettingsHash(PipelineStage.Acoustics, settings, ctx),
                    ComputeStageSettingsHash(PipelineStage.Vision, settings, ctx),
                    ComputeStageSettingsHash(PipelineStage.Linguistics, settings, ctx))),

            PipelineStage.Export =>
                ComputeSha256Hex(string.Join('|',
                    "export",
                    ComputeStageSettingsHash(PipelineStage.Fusion, settings, ctx))),

            _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unsupported pipeline stage."),
        };
    }

    public string EnsureJobDirectory(string jobId)
    {
        string dir = GetJobDirectory(jobId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public async Task SaveManifestAsync(
        string jobId,
        JobManifest manifest,
        CancellationToken cancellationToken = default)
    {
        string dir = EnsureJobDirectory(jobId);
        string path = Path.Combine(dir, ManifestFileName);
        await WriteJsonAtomicAsync(path, manifest, VeritasJson.Context.JobManifest, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<JobManifest?> LoadManifestAsync(
        string jobId,
        CancellationToken cancellationToken = default)
    {
        string path = Path.Combine(GetJobDirectory(jobId), ManifestFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        await using FileStream stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(stream, VeritasJson.Context.JobManifest, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task WriteArtifactAsync<T>(
        string jobId,
        string fileName,
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        string dir = EnsureJobDirectory(jobId);
        string path = Path.Combine(dir, fileName);
        await WriteJsonAtomicAsync(path, value, jsonTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    public async Task<T?> ReadArtifactAsync<T>(
        string jobId,
        string fileName,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        string path = Path.Combine(GetJobDirectory(jobId), fileName);
        if (!File.Exists(path))
        {
            return default;
        }

        await using FileStream stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(stream, jsonTypeInfo, cancellationToken)
            .ConfigureAwait(false);
    }

    public static async Task WriteJsonAtomicAsync<T>(
        string finalPath,
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken = default)
    {
        string json = JsonSerializer.Serialize(value, jsonTypeInfo);
        await WriteTextAtomicAsync(finalPath, json, cancellationToken).ConfigureAwait(false);
    }

    public static async Task WriteTextAtomicAsync(
        string finalPath,
        string content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(finalPath);
        string? directory = Path.GetDirectoryName(finalPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{finalPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, content, VeritasJson.Utf8NoBom, cancellationToken)
                .ConfigureAwait(false);
            File.Move(tempPath, finalPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public void CleanupTempFiles(string jobId)
    {
        string dir = GetJobDirectory(jobId);
        if (!Directory.Exists(dir))
        {
            return;
        }

        foreach (string tmp in Directory.EnumerateFiles(dir, "*.tmp"))
        {
            TryDeleteFile(tmp);
        }
    }

    public static string ComputeSha256Hex(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }

    private static string FormatRanges(IReadOnlyList<TimeRange>? ranges)
    {
        if (ranges is null || ranges.Count == 0)
        {
            return "none";
        }

        return string.Join(',', ranges.Select(r =>
            $"{r.StartSec.ToString("R", CultureInfo.InvariantCulture)}-{r.EndSec.ToString("R", CultureInfo.InvariantCulture)}"));
    }

    private static string FormatLlm(LlmSettingsSnapshot? llm)
    {
        if (llm is null)
        {
            return "none";
        }

        return string.Join(';',
            llm.Provider,
            llm.Endpoint,
            llm.Model,
            llm.Temperature.ToString("R", CultureInfo.InvariantCulture),
            llm.NumCtx.ToString(CultureInfo.InvariantCulture));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
