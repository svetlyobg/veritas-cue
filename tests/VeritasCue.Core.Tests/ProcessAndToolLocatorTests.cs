using FluentAssertions;
using Microsoft.Extensions.Options;
using VeritasCue.Core.Common;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Settings;
using VeritasCue.Media;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class ProcessAndToolLocatorTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "veritas-cue-tools-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ToolLocator_ResolvesOverrideBeforeToolsDirectory()
    {
        string overrideDir = Path.Combine(_tempRoot, "override");
        string toolsDir = Path.Combine(_tempRoot, "tools");
        Directory.CreateDirectory(overrideDir);
        Directory.CreateDirectory(toolsDir);

        string overrideExe = Path.Combine(overrideDir, "fake-tool.exe");
        string fallbackExe = Path.Combine(toolsDir, "fake-tool.exe");
        File.WriteAllText(overrideExe, string.Empty);
        File.WriteAllText(fallbackExe, string.Empty);

        var options = Options.Create(new ToolOptions
        {
            ToolsDirectory = toolsDir,
            ToolOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["fake-tool"] = overrideExe,
            },
        });

        var locator = new ToolLocator(options, appBaseDirectory: _tempRoot);
        locator.FindTool("fake-tool").Should().Be(Path.GetFullPath(overrideExe));
    }

    [Fact]
    public void ToolLocator_ThrowsToolNotFoundException_WhenMissing()
    {
        var locator = new ToolLocator(Options.Create(new ToolOptions()), appBaseDirectory: _tempRoot);
        Action act = () => locator.FindTool("definitely-nonexistent-veritas-tool-xyz");
        act.Should().Throw<ToolNotFoundException>();
    }

    [Fact]
    public async Task ProcessRunner_RunsProcessAndCapturesStdout()
    {
        var lines = new List<string>();
        var request = new ProcessRunRequest(
            FileName: "cmd.exe",
            Arguments: ["/c", "echo", "veritas-cue-ok"],
            OnStdoutLine: line => lines.Add(line));

        ProcessRunResult result = await ProcessRunner.RunAsync(request);

        result.ExitCode.Should().Be(0);
        result.StandardOutput.Trim().Should().Be("veritas-cue-ok");
        lines.Should().Contain(l => l.Trim() == "veritas-cue-ok");
    }
}
