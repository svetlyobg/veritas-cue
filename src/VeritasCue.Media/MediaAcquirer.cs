using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;

namespace VeritasCue.Media;

public sealed class MediaAcquirer : IMediaAcquirer
{
    public static readonly IReadOnlySet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4",
        ".mov",
        ".mkv",
        ".webm",
    };

    private readonly YtDlpService _ytDlpService;

    public MediaAcquirer(YtDlpService ytDlpService)
    {
        _ytDlpService = ytDlpService;
    }

    public Task<MediaSource> AcquireAsync(
        string input,
        string jobDirectory,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobDirectory);

        if (YtDlpService.IsHttpUrl(input))
        {
            return _ytDlpService.DownloadAsync(input, jobDirectory, progress, cancellationToken);
        }

        string fullPath = Path.GetFullPath(input);
        if (!File.Exists(fullPath))
        {
            throw new MediaInvalidException($"Input file not found: '{input}'.");
        }

        string extension = Path.GetExtension(fullPath);
        if (!SupportedExtensions.Contains(extension))
        {
            throw new MediaInvalidException(
                $"Unsupported file extension '{extension}'. Allowed: .mp4, .mov, .mkv, .webm.");
        }

        progress?.Report(1.0);
        var source = new MediaSource(
            Kind: SourceKind.LocalFile,
            OriginalInput: input,
            LocalPath: fullPath,
            Title: Path.GetFileNameWithoutExtension(fullPath),
            Uploader: null,
            VideoId: null,
            AcquiredUtc: DateTimeOffset.UtcNow);

        return Task.FromResult(source);
    }
}
