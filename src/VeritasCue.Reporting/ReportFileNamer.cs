using System.Globalization;
using System.Text;
using VeritasCue.Core.Models;

namespace VeritasCue.Reporting;

/// <summary>
/// Produces safe, deterministic report filenames in the format
/// <c>&lt;sanitized-title&gt;_&lt;yyyyMMdd-HHmm&gt;.{json,md}</c> (SPEC §3.3).
/// Strips Windows-invalid characters (<c>\/:*?"&lt;&gt;|</c>) while preserving Cyrillic and Unicode letters.
/// </summary>
public static class ReportFileNamer
{
    public const int MaxTitleLength = 80;

    private static readonly HashSet<char> InvalidChars =
    [
        '\\', '/', ':', '*', '?', '"', '<', '>', '|',
    ];

    public static string SanitizeTitle(string? rawTitle, string fallback = "report")
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return fallback;
        }

        var sb = new StringBuilder(rawTitle.Length);
        bool lastWasSeparator = false;

        foreach (char ch in rawTitle.Trim())
        {
            if (char.IsControl(ch) || InvalidChars.Contains(ch))
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSeparator && sb.Length > 0)
                {
                    sb.Append('_');
                    lastWasSeparator = true;
                }

                continue;
            }

            sb.Append(ch);
            lastWasSeparator = ch == '_';
        }

        string cleaned = sb.ToString().Trim('_', '.', ' ');
        if (cleaned.Length > MaxTitleLength)
        {
            cleaned = cleaned[..MaxTitleLength].Trim('_', '.', ' ');
        }

        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static string BuildFileName(AnalysisReport report, string format)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(format);

        string? rawTitle = !string.IsNullOrWhiteSpace(report.Source.Title)
            ? report.Source.Title
            : Path.GetFileNameWithoutExtension(report.Source.LocalPath);

        string title = SanitizeTitle(rawTitle);
        string timestamp = report.CreatedUtc.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        string ext = format.Trim().TrimStart('.').ToLowerInvariant();

        return $"{title}_{timestamp}.{ext}";
    }
}
