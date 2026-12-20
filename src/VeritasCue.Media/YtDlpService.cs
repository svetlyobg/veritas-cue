using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Common;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Settings;

namespace VeritasCue.Media;

public sealed partial class YtDlpService
{
    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "youtube.com",
        "www.youtube.com",
        "m.youtube.com",
        "youtu.be",
        "music.youtube.com",
    };

    private readonly IToolLocator _toolLocator;
    private readonly YtDlpOptions _options;

    public YtDlpService(IToolLocator toolLocator, IOptions<YtDlpOptions>? options = null)
    {
        _toolLocator = toolLocator;
        _options = options?.Value ?? new YtDlpOptions();
    }

    public static bool IsHttpUrl(string input)
    {
        return Uri.TryCreate(input, UriKind.Absolute, out Uri? uri) &&
               (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
    }

    public static (string SanitizedUrl, string? VideoId) ValidateAndSanitizeYouTubeUrl(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri) ||
            (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new MediaInvalidException($"Invalid URL: '{rawUrl}'.");
        }

        if (!AllowedHosts.Contains(uri.Host))
        {
            throw new MediaInvalidException(
                $"Unsupported URL host '{uri.Host}'. Only YouTube URLs are supported.");
        }

        string? videoId = ExtractVideoId(uri);
        string sanitized = StripListParameter(uri);
        return (sanitized, videoId);
    }

    public async Task<MediaSource> DownloadAsync(
        string rawUrl,
        string jobDirectory,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        (string sanitizedUrl, string? parsedVideoId) = ValidateAndSanitizeYouTubeUrl(rawUrl);
        Directory.CreateDirectory(jobDirectory);

        string ytDlpPath = _toolLocator.FindTool("yt-dlp");
        string ffmpegPath = _toolLocator.FindTool("ffmpeg");
        string denoPath = _toolLocator.FindTool("deno");
        string toolsDir = Path.GetDirectoryName(ffmpegPath) ?? AppContext.BaseDirectory;

        string outputTemplate = Path.Combine(jobDirectory, "source.%(ext)s");
        string? metadataJsonLine = null;

        var args = new List<string>
        {
            "--no-playlist",
            "--newline",
            "--encoding", "utf-8",
            "--ffmpeg-location", toolsDir,
            "--no-js-runtimes",
            "--js-runtimes", $"deno:{denoPath}",
        };

        if (!string.IsNullOrWhiteSpace(_options.CookiesFromBrowser))
        {
            args.Add("--cookies-from-browser");
            args.Add(_options.CookiesFromBrowser.Trim());
        }

        args.AddRange([
            "-f", "bv*[height<=720]+ba/b[height<=720]",
            "--merge-output-format", "mkv",
            "-o", outputTemplate,
            "--print-json",
            sanitizedUrl,
        ]);

        var request = new ProcessRunRequest(
            FileName: ytDlpPath,
            Arguments: args,
            Environment: new Dictionary<string, string>
            {
                ["PYTHONIOENCODING"] = "utf-8",
                ["PYTHONUTF8"] = "1",
            },
            OnStdoutLine: line =>
            {
                if (line.StartsWith('{'))
                {
                    metadataJsonLine = line;
                }
                else
                {
                    TryReportDownloadProgress(line, progress);
                }
            },
            OnStderrLine: line => TryReportDownloadProgress(line, progress));

        ProcessRunResult result = await ProcessRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw MapYtDlpError(result.ExitCode, result.StandardErrorTail);
        }

        string? title = null;
        string? uploader = null;
        string? videoId = parsedVideoId;

        if (!string.IsNullOrWhiteSpace(metadataJsonLine))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(metadataJsonLine);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("title", out JsonElement t) && t.ValueKind == JsonValueKind.String)
                {
                    title = t.GetString();
                }
                if (root.TryGetProperty("uploader", out JsonElement u) && u.ValueKind == JsonValueKind.String)
                {
                    uploader = u.GetString();
                }
                if (root.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String)
                {
                    videoId = id.GetString();
                }
            }
            catch (JsonException)
            {
                // Non-fatal: continue with file discovery.
            }
        }

        string? downloadedFile = Directory.EnumerateFiles(jobDirectory, "source.*")
            .Where(f => !f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                        !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => new FileInfo(f).Length)
            .FirstOrDefault();

        if (downloadedFile is null)
        {
            throw new ToolFailedException("yt-dlp", result.ExitCode, "yt-dlp finished but no downloaded media file was found.");
        }

        progress?.Report(1.0);
        return new MediaSource(
            Kind: SourceKind.YouTube,
            OriginalInput: sanitizedUrl,
            LocalPath: downloadedFile,
            Title: title,
            Uploader: uploader,
            VideoId: videoId,
            AcquiredUtc: DateTimeOffset.UtcNow);
    }

    internal static VeritasCueException MapYtDlpError(int exitCode, string stderrTail)
    {
        if (stderrTail.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase))
        {
            return new MediaInvalidException(
                "YouTube requested sign-in / bot verification for this video. Try another video or download it locally first.",
                stderrTail);
        }

        if (stderrTail.Contains("Private video", StringComparison.OrdinalIgnoreCase))
        {
            return new MediaInvalidException(
                "This YouTube video is private and cannot be downloaded.",
                stderrTail);
        }

        if (stderrTail.Contains("Video unavailable", StringComparison.OrdinalIgnoreCase))
        {
            return new MediaInvalidException(
                "This YouTube video is unavailable or has been removed.",
                stderrTail);
        }

        if (stderrTail.Contains("HTTP Error 429", StringComparison.OrdinalIgnoreCase))
        {
            return new MediaInvalidException(
                "YouTube rate-limited the download request (HTTP 429). Please try again later.",
                stderrTail);
        }

        return new ToolFailedException(
            "yt-dlp",
            exitCode,
            $"{stderrTail}\nTip: run 'tools\\yt-dlp.exe -U' to update yt-dlp.");
    }

    internal static void TryReportDownloadProgress(string line, IProgress<double>? progress)
    {
        if (progress is null)
        {
            return;
        }

        Match match = DownloadProgressRegex().Match(line);
        if (match.Success &&
            double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
        {
            progress.Report(Math.Clamp(pct / 100.0, 0.0, 1.0));
        }
    }

    private static string StripListParameter(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Query))
        {
            return uri.AbsoluteUri;
        }

        string query = uri.Query.TrimStart('?');
        string[] kept = query
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith("list=", StringComparison.OrdinalIgnoreCase) &&
                           !part.Equals("list", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var builder = new UriBuilder(uri)
        {
            Query = string.Join('&', kept),
        };
        return builder.Uri.AbsoluteUri;
    }

    private static string? ExtractVideoId(Uri uri)
    {
        if (uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            string seg = uri.AbsolutePath.Trim('/');
            int slash = seg.IndexOf('/');
            string id = slash >= 0 ? seg[..slash] : seg;
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }

        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("v=", StringComparison.OrdinalIgnoreCase))
                {
                    string id = Uri.UnescapeDataString(part[2..]);
                    return string.IsNullOrWhiteSpace(id) ? null : id;
                }
            }
        }

        string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 &&
            (segments[0].Equals("shorts", StringComparison.OrdinalIgnoreCase) ||
             segments[0].Equals("live", StringComparison.OrdinalIgnoreCase) ||
             segments[0].Equals("embed", StringComparison.OrdinalIgnoreCase)))
        {
            return segments[1];
        }

        return null;
    }

    [GeneratedRegex(@"\[download\]\s+(\d+(?:\.\d+)?)%", RegexOptions.CultureInvariant)]
    private static partial Regex DownloadProgressRegex();
}
