using System.Diagnostics;
using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Options;
using VeritasCue.App.Services;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Settings;
using VeritasCue.Media;
using Xunit;

namespace VeritasCue.App.Tests;

public sealed class SetupCheckTests : IDisposable
{
    private const string DefaultModel = "ggml-large-v3-turbo-q5_0.bin";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vcue-setup-" + Guid.NewGuid().ToString("N"));

    public SetupCheckTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void FindMissing_EmptyInstall_ReportsRequiredAndOptionalComponents()
    {
        IReadOnlyList<MissingComponent> missing = SetupCheck.FindMissing(new EmptyLocator(), DefaultModel);

        missing.Where(m => m.Required).Select(m => m.Name)
            .Should().Equal("ffmpeg.exe", "ffprobe.exe", DefaultModel);
        missing.Where(m => !m.Required).Should().HaveCount(6);
    }

    [Fact]
    public void FindMissing_CompleteInstall_ReportsNothing()
    {
        foreach (string file in (string[])[
            "tools/ffmpeg.exe", "tools/ffprobe.exe", "tools/yt-dlp.exe", "tools/deno.exe",
            $"models/whisper/{DefaultModel}",
            "models/diarization/pyannote-segmentation-3-0.onnx",
            "models/diarization/wespeaker_en_voxceleb_resnet34.onnx",
            "models/vision/face_detection_yunet_2023mar.onnx", "models/vision/lbfmodel.yaml"])
        {
            CreateFile(file);
        }

        var locator = new ToolLocator(Options.Create(new ToolOptions()), _root);

        SetupCheck.FindMissing(locator, DefaultModel).Should().BeEmpty();
    }

    [Fact]
    public void FindScript_SearchesParentsAndNeedsManifest()
    {
        string appDir = Path.Combine(_root, "bin", "app");
        Directory.CreateDirectory(appDir);
        string script = CreateFile("setup.ps1");
        SetupCheck.FindScript(appDir).Should().BeNull("a setup.ps1 without tools/manifest.json is not ours");

        CreateFile("tools/manifest.json");

        SetupCheck.FindScript(appDir).Should().Be(script);
    }

    [Fact]
    public void BuildStartInfo_PrefersPwshFromPath()
    {
        string pwsh = CreateFile("pwsh.exe");

        ProcessStartInfo info = SetupCheck.BuildStartInfo(Path.Combine(_root, "setup.ps1"), "ggml-medium.bin", _root);

        info.FileName.Should().Be(pwsh);
        info.UseShellExecute.Should().BeTrue("the console window must be visible");
        info.ArgumentList.Should().Equal(
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(_root, "setup.ps1"), "-Pause",
            "-WhisperModel", "medium");
    }

    [Fact]
    public void BuildStartInfo_WithoutPwsh_FallsBackToWindowsPowerShell()
    {
        ProcessStartInfo info = SetupCheck.BuildStartInfo(Path.Combine(_root, "setup.ps1"), "custom.bin", _root);

        info.FileName.Should().EndWithEquivalentOf(@"\WindowsPowerShell\v1.0\powershell.exe");
        info.ArgumentList.Should().NotContain("-WhisperModel");
    }

    private string CreateFile(string relativePath)
    {
        string path = Path.GetFullPath(Path.Combine(_root, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    private sealed class EmptyLocator : IToolLocator
    {
        public string FindTool(string executableName) => throw new NotSupportedException();

        public string? TryFindTool(string executableName) => null;

        public string FindModel(string relativeModelPath) => throw new NotSupportedException();

        public string? TryFindModel(string relativeModelPath) => null;
    }
}
