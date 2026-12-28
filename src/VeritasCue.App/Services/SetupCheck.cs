using System.Diagnostics;
using System.IO;
using VeritasCue.Core.Abstractions;

namespace VeritasCue.App.Services;

public sealed record MissingComponent(string Name, string Purpose, bool Required);

/// <summary>
/// First-run check: finds external tools and models that <c>setup.ps1</c> installs and starts that script.
/// </summary>
public static class SetupCheck
{
    private const string ScriptName = "setup.ps1";

    private static readonly string[] InstallableWhisperModels = ["large-v3-turbo-q5_0", "large-v3-turbo", "medium"];

    public static IReadOnlyList<MissingComponent> FindMissing(IToolLocator locator, string whisperModel)
    {
        ArgumentNullException.ThrowIfNull(locator);
        ArgumentException.ThrowIfNullOrWhiteSpace(whisperModel);
        var missing = new List<MissingComponent>();

        CheckTool("ffmpeg", "reads audio and video", required: true);
        CheckTool("ffprobe", "reads media information", required: true);
        if (locator.TryFindModel(Path.Combine("whisper", whisperModel)) is null &&
            locator.TryFindModel(whisperModel) is null)
        {
            missing.Add(new MissingComponent(whisperModel, "speech recognition model", Required: true));
        }

        CheckTool("yt-dlp", "YouTube links", required: false);
        CheckTool("deno", "YouTube links", required: false);
        CheckModel("diarization/pyannote-segmentation-3-0.onnx", "speaker separation");
        CheckModel("diarization/wespeaker_en_voxceleb_resnet34.onnx", "speaker separation");
        CheckModel("vision/face_detection_yunet_2023mar.onnx", "facial cues");
        CheckModel("vision/lbfmodel.yaml", "facial cues");
        return missing;

        void CheckTool(string name, string purpose, bool required)
        {
            if (locator.TryFindTool(name) is null)
            {
                missing.Add(new MissingComponent($"{name}.exe", purpose, required));
            }
        }

        void CheckModel(string relativePath, string purpose)
        {
            if (locator.TryFindModel(relativePath) is null)
            {
                missing.Add(new MissingComponent(Path.GetFileName(relativePath), purpose, Required: false));
            }
        }
    }

    /// <summary>Finds setup.ps1 next to the app, or in the repository root for development builds.</summary>
    public static string? FindScript(string startDirectory)
    {
        for (DirectoryInfo? dir = new(startDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, ScriptName);
            if (File.Exists(candidate) && File.Exists(Path.Combine(dir.FullName, "tools", "manifest.json")))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Builds the command that runs setup.ps1 in its own console window: PowerShell 7 when it is on
    /// <paramref name="pathVariable"/>, otherwise the Windows PowerShell that is part of Windows.
    /// </summary>
    public static ProcessStartInfo BuildStartInfo(string scriptPath, string whisperModel, string? pathVariable)
    {
        string shell = FindOnPath("pwsh.exe", pathVariable) ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");

        var startInfo = new ProcessStartInfo(shell)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(scriptPath) ?? string.Empty,
        };
        foreach (string arg in (string[])["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath, "-Pause"])
        {
            startInfo.ArgumentList.Add(arg);
        }

        string? modelKey = InstallableWhisperModels.FirstOrDefault(
            key => string.Equals($"ggml-{key}.bin", whisperModel, StringComparison.OrdinalIgnoreCase));
        if (modelKey is not null)
        {
            startInfo.ArgumentList.Add("-WhisperModel");
            startInfo.ArgumentList.Add(modelKey);
        }

        return startInfo;
    }

    private static string? FindOnPath(string fileName, string? pathVariable) =>
        (pathVariable ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(dir => dir.Trim('"'))
            .Where(Path.IsPathFullyQualified)
            .Select(dir => Path.Combine(dir, fileName))
            .FirstOrDefault(File.Exists);
}
