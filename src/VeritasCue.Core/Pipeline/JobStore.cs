using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;

namespace VeritasCue.Core.Pipeline;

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

    public static string ComputeJobId(string sourceIdentity, AnalysisSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceIdentity);
        ArgumentNullException.ThrowIfNull(settings);
        string settingsHash = ComputeSettingsHash(settings);
        string combined = $"{sourceIdentity}\n{settingsHash}";
        return ComputeSha256Hex(combined)[..16];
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

    private static string ComputeSha256Hex(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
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
