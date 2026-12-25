using System.Globalization;
using System.Text;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;

namespace VeritasCue.Transcription;

public static class SrtWriter
{
    public static string Format(Transcript transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        var sb = new StringBuilder();

        for (int i = 0; i < transcript.Segments.Count; i++)
        {
            TranscriptSegment seg = transcript.Segments[i];
            sb.Append(i + 1).Append("\r\n");
            sb.Append(FormatTimestamp(seg.StartSec))
              .Append(" --> ")
              .Append(FormatTimestamp(seg.EndSec))
              .Append("\r\n");
            sb.Append(seg.Text).Append("\r\n\r\n");
        }

        return sb.ToString();
    }

    public static Task WriteAsync(Transcript transcript, string outputPath, CancellationToken cancellationToken = default)
    {
        string content = Format(transcript);
        return JobStore.WriteTextAtomicAsync(outputPath, content, cancellationToken);
    }

    private static string FormatTimestamp(double seconds)
    {
        TimeSpan ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        int totalHours = (int)ts.TotalHours;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:D2}:{1:D2}:{2:D2},{3:D3}",
            totalHours,
            ts.Minutes,
            ts.Seconds,
            ts.Milliseconds);
    }
}
