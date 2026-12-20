using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Serialization;

namespace VeritasCue.Reporting;

/// <summary>
/// Exports an <see cref="AnalysisReport"/> as indented UTF-8 JSON (without BOM, literal Cyrillic)
/// using atomic file replacement (SPEC §3.3, §4.4).
/// </summary>
public sealed class JsonReportExporter : IReportExporter
{
    public string Format => "json";

    public Task ExportAsync(AnalysisReport report, string outputPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        return JobStore.WriteJsonAtomicAsync(outputPath, report, VeritasJson.Context.AnalysisReport, cancellationToken);
    }
}
