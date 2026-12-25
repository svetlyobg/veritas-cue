using Microsoft.Extensions.DependencyInjection;
using VeritasCue.Core.Abstractions;

namespace VeritasCue.Vision;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddVeritasVision(this IServiceCollection services)
    {
        services.AddSingleton<IVisionAnalyzer, VisionAnalyzer>();
        return services;
    }
}
