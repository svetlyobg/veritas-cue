using System.Globalization;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Common;
using VeritasCue.Core.Exceptions;

namespace VeritasCue.Media;

public sealed class FfmpegService : IAudioExtractor
{
    public const string RawAudioFileName = "audio.wav";
    public const string DenoisedAudioFileName = "audio-denoised.wav";
    private const string DenoiseFilter = "highpass=f=80,lowpass=f=7800,afftdn=nf=-25";

    private readonly IToolLocator _toolLocator;

    public FfmpegService(IToolLocator toolLocator)
    {
        _toolLocator = toolLocator;
    }

    public async Task<ExtractedAudio> ExtractAsync(
        string mediaPath,
        string jobDirectory,
        double durationSec,
        bool denoise,
        int audioStreamIndex = 0,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobDirectory);
        if (audioStreamIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(audioStreamIndex));
        }

        Directory.CreateDirectory(jobDirectory);
        string ffmpegPath = _toolLocator.FindTool("ffmpeg");

        string rawWavPath = Path.Combine(jobDirectory, RawAudioFileName);
        IProgress<double>? rawProgress = progress is null
            ? null
            : new Progress<double>(f => progress.Report(denoise ? f * 0.5 : f));

        await RunExtractPassAsync(
            ffmpegPath,
            mediaPath,
            rawWavPath,
            durationSec,
            audioStreamIndex,
            audioFilter: null,
            rawProgress,
            cancellationToken).ConfigureAwait(false);

        string? denoisedWavPath = null;
        if (denoise)
        {
            denoisedWavPath = Path.Combine(jobDirectory, DenoisedAudioFileName);
            IProgress<double>? denoiseProgress = progress is null
                ? null
                : new Progress<double>(f => progress.Report(0.5 + (f * 0.5)));

            await RunExtractPassAsync(
                ffmpegPath,
                mediaPath,
                denoisedWavPath,
                durationSec,
                audioStreamIndex,
                audioFilter: DenoiseFilter,
                denoiseProgress,
                cancellationToken).ConfigureAwait(false);
        }

        progress?.Report(1.0);
        return new ExtractedAudio(rawWavPath, denoisedWavPath);
    }

    private static async Task RunExtractPassAsync(
        string ffmpegPath,
        string mediaPath,
        string finalWavPath,
        double durationSec,
        int audioStreamIndex,
        string? audioFilter,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        string tempPath = $"{finalWavPath}.{Guid.NewGuid():N}.tmp";

        var args = new List<string>
        {
            "-hide_banner",
            "-nostdin",
            "-y",
            "-i", mediaPath,
            "-map", $"0:a:{audioStreamIndex}",
            "-vn",
            "-ac", "1",
            "-ar", "16000",
            "-c:a", "pcm_s16le",
        };

        if (!string.IsNullOrWhiteSpace(audioFilter))
        {
            args.Add("-af");
            args.Add(audioFilter);
        }

        args.AddRange([
            "-f", "wav",
            "-progress", "pipe:1",
            "-nostats",
            tempPath,
        ]);

        var request = new ProcessRunRequest(
            FileName: ffmpegPath,
            Arguments: args,
            OnStdoutLine: line => TryReportProgress(line, durationSec, progress),
            CaptureStdout: false);

        try
        {
            ProcessRunResult result = await ProcessRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                if (result.StandardErrorTail.Contains("matches no streams", StringComparison.OrdinalIgnoreCase) ||
                    result.StandardErrorTail.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase))
                {
                    throw new NoAudioStreamException(mediaPath);
                }

                throw new ToolFailedException("ffmpeg", result.ExitCode, result.StandardErrorTail);
            }

            File.Move(tempPath, finalWavPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    internal static void TryReportProgress(string line, double durationSec, IProgress<double>? progress)
    {
        if (progress is null || durationSec <= 0 || !line.StartsWith("out_time_us=", StringComparison.Ordinal))
        {
            return;
        }

        string rawUs = line["out_time_us=".Length..].Trim();
        if (long.TryParse(rawUs, NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && us >= 0)
        {
            double fraction = Math.Clamp(us / (durationSec * 1_000_000.0), 0.0, 1.0);
            progress.Report(fraction);
        }
    }

    private static void TryDelete(string path)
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
            // Best-effort cleanup.
        }
    }
}
