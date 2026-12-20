using Microsoft.Extensions.Options;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Settings;

namespace VeritasCue.Media;

public sealed class ToolLocator : IToolLocator
{
    private readonly ToolOptions _options;
    private readonly string _appBaseDirectory;

    public ToolLocator(IOptions<ToolOptions> options, string? appBaseDirectory = null)
    {
        _options = options?.Value ?? new ToolOptions();
        _appBaseDirectory = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory;
    }

    public string FindTool(string executableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executableName);
        var searched = new List<string>();
        string? found = ResolveTool(executableName, searched);
        return found ?? throw new ToolNotFoundException(executableName, searched);
    }

    public string? TryFindTool(string executableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executableName);
        return ResolveTool(executableName, searched: null);
    }

    public string FindModel(string relativeModelPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeModelPath);
        var searched = new List<string>();
        string? found = ResolveModel(relativeModelPath, searched);
        return found ?? throw new ModelNotFoundException(relativeModelPath, string.Join("; ", searched));
    }

    public string? TryFindModel(string relativeModelPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeModelPath);
        return ResolveModel(relativeModelPath, searched: null);
    }

    private string? ResolveTool(string executableName, List<string>? searched)
    {
        string fileName = NormalizeWindowsExecutable(executableName);

        // 1. Explicit per-tool override
        if (_options.ToolOverrides.TryGetValue(executableName, out string? overridePath) ||
            _options.ToolOverrides.TryGetValue(fileName, out overridePath))
        {
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                string full = Path.GetFullPath(overridePath);
                searched?.Add(full);
                if (File.Exists(full))
                {
                    return full;
                }
            }
        }

        // 2. Configured ToolsDirectory
        if (!string.IsNullOrWhiteSpace(_options.ToolsDirectory))
        {
            string candidate = Path.Combine(Path.GetFullPath(_options.ToolsDirectory), fileName);
            searched?.Add(candidate);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // 3. <appdir>/tools
        string appToolsCandidate = Path.Combine(_appBaseDirectory, "tools", fileName);
        searched?.Add(appToolsCandidate);
        if (File.Exists(appToolsCandidate))
        {
            return appToolsCandidate;
        }

        // 4. Repo-root tools/ (dev mode)
        string? repoRoot = FindRepoRoot(_appBaseDirectory);
        if (repoRoot is not null)
        {
            string repoToolsCandidate = Path.Combine(repoRoot, "tools", fileName);
            searched?.Add(repoToolsCandidate);
            if (File.Exists(repoToolsCandidate))
            {
                return repoToolsCandidate;
            }
        }

        // 5. PATH
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(dir))
                {
                    continue;
                }

                string candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }

            searched?.Add($"PATH ({fileName})");
        }

        return null;
    }

    private string? ResolveModel(string relativeModelPath, List<string>? searched)
    {
        if (Path.IsPathRooted(relativeModelPath))
        {
            string full = Path.GetFullPath(relativeModelPath);
            searched?.Add(full);
            return File.Exists(full) ? full : null;
        }

        // 1. Configured ModelsDirectory
        if (!string.IsNullOrWhiteSpace(_options.ModelsDirectory))
        {
            string candidate = Path.Combine(Path.GetFullPath(_options.ModelsDirectory), relativeModelPath);
            searched?.Add(candidate);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // 2. <appdir>/models
        string appModelsCandidate = Path.Combine(_appBaseDirectory, "models", relativeModelPath);
        searched?.Add(appModelsCandidate);
        if (File.Exists(appModelsCandidate))
        {
            return appModelsCandidate;
        }

        // 3. Repo-root models/
        string? repoRoot = FindRepoRoot(_appBaseDirectory);
        if (repoRoot is not null)
        {
            string repoModelsCandidate = Path.Combine(repoRoot, "models", relativeModelPath);
            searched?.Add(repoModelsCandidate);
            if (File.Exists(repoModelsCandidate))
            {
                return repoModelsCandidate;
            }
        }

        return null;
    }

    private static string NormalizeWindowsExecutable(string executableName)
    {
        if (OperatingSystem.IsWindows() && !Path.HasExtension(executableName))
        {
            return executableName + ".exe";
        }

        return executableName;
    }

    private static string? FindRepoRoot(string startDir)
    {
        DirectoryInfo? current = new(startDir);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "VeritasCue.sln")) ||
                File.Exists(Path.Combine(current.FullName, "tools", "manifest.json")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }
}
