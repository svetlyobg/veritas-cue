using Microsoft.Extensions.DependencyInjection;
using VeritasCue.Core.Abstractions;

namespace VeritasCue.Reporting;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddVeritasReporting(this IServiceCollection services)
    {
        services.AddSingleton<JsonReportExporter>();
        services.AddSingleton<MarkdownReportExporter>();
        services.AddSingleton<SrtReportExporter>();
        services.AddSingleton<IReportExporter>(sp => sp.GetRequiredService<JsonReportExporter>());
        services.AddSingleton<IReportExporter>(sp => sp.GetRequiredService<MarkdownReportExporter>());
        services.AddSingleton<IReportExporter>(sp => sp.GetRequiredService<SrtReportExporter>());
        return services;
    }
}
