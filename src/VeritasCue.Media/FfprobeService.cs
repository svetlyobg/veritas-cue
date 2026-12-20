using System.Globalization;
using System.Text.Json;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Common;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;

namespace VeritasCue.Media;

public sealed class FfprobeService : IMediaProbe
{
    private readonly IToolLocator _toolLocator;

    public FfprobeService(IToolLocator toolLocator)
    {
        _toolLocator = toolLocator;
    }

    public async Task<MediaProbe> ProbeAsync(string mediaPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        if (!File.Exists(mediaPath))
        {
            throw new MediaInvalidException($"Input file not found: '{mediaPath}'.");
        }

        string ffprobePath = _toolLocator.FindTool("ffprobe");
        var request = new ProcessRunRequest(
            FileName: ffprobePath,
            Arguments:
            [
                "-v", "error",
                "-print_format", "json",
                "-show_format",
                "-show_streams",
                mediaPath,
            ],
            Timeout: TimeSpan.FromSeconds(30));

        ProcessRunResult result = await ProcessRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            throw new MediaInvalidException(
                $"File is not a valid or supported media file: '{Path.GetFileName(mediaPath)}'.",
                $"ffprobe exit={result.ExitCode}; stderr={result.StandardErrorTail}");
        }

        try
        {
            return ParseProbeJson(result.StandardOutput);
        }
        catch (JsonException ex)
        {
            throw new MediaInvalidException(
                $"Could not read media metadata for '{Path.GetFileName(mediaPath)}'.",
                ex.Message,
                ex);
        }
    }

    internal static MediaProbe ParseProbeJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        double durationSec = 0;
        if (root.TryGetProperty("format", out JsonElement formatEl) &&
            formatEl.TryGetProperty("duration", out JsonElement durEl) &&
            TryParseDouble(durEl, out double parsedFormatDuration))
        {
            durationSec = parsedFormatDuration;
        }

        bool hasVideo = false;
        bool hasAudio = false;
        string? videoCodec = null;
        int? width = null;
        int? height = null;
        double? fps = null;
        string? audioCodec = null;
        int? audioSampleRate = null;
        int? audioChannels = null;

        if (root.TryGetProperty("streams", out JsonElement streamsEl) &&
            streamsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement stream in streamsEl.EnumerateArray())
            {
                string? codecType = stream.TryGetProperty("codec_type", out JsonElement ct)
                    ? ct.GetString()
                    : null;

                if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase) && !hasVideo)
                {
                    hasVideo = true;
                    videoCodec = GetOptionalString(stream, "codec_name");
                    width = GetOptionalInt(stream, "width");
                    height = GetOptionalInt(stream, "height");
                    fps = ParseFrameRate(GetOptionalString(stream, "avg_frame_rate"))
                          ?? ParseFrameRate(GetOptionalString(stream, "r_frame_rate"));

                    if (durationSec <= 0 &&
                        stream.TryGetProperty("duration", out JsonElement sd) &&
                        TryParseDouble(sd, out double vDur))
                    {
                        durationSec = vDur;
                    }
                }
                else if (string.Equals(codecType, "audio", StringComparison.OrdinalIgnoreCase) && !hasAudio)
                {
                    hasAudio = true;
                    audioCodec = GetOptionalString(stream, "codec_name");
                    audioSampleRate = GetOptionalInt(stream, "sample_rate");
                    audioChannels = GetOptionalInt(stream, "channels");

                    if (durationSec <= 0 &&
                        stream.TryGetProperty("duration", out JsonElement sd) &&
                        TryParseDouble(sd, out double aDur))
                    {
                        durationSec = aDur;
                    }
                }
            }
        }

        return new MediaProbe(
            DurationSec: Math.Round(Math.Max(0, durationSec), 3),
            HasAudio: hasAudio,
            HasVideo: hasVideo,
            VideoCodec: videoCodec,
            Width: width,
            Height: height,
            Fps: fps.HasValue ? Math.Round(fps.Value, 3) : null,
            AudioCodec: audioCodec,
            AudioSampleRate: audioSampleRate,
            AudioChannels: audioChannels);
    }

    private static string? GetOptionalString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out JsonElement val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;
    }

    private static int? GetOptionalInt(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out JsonElement val))
        {
            return null;
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int num))
        {
            return num;
        }

        if (val.ValueKind == JsonValueKind.String &&
            int.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool TryParseDouble(JsonElement element, out double value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.String &&
            double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static double? ParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        int slash = raw.IndexOf('/');
        if (slash > 0)
        {
            if (double.TryParse(raw[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                double.TryParse(raw[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
                den > 0 && num > 0)
            {
                return num / den;
            }
            return null;
        }

        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain) && plain > 0
            ? plain
            : null;
    }
}
