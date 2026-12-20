using Microsoft.Extensions.DependencyInjection;
using VeritasCue.Core.Abstractions;

namespace VeritasCue.Acoustics;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddVeritasAcoustics(this IServiceCollection services)
    {
        services.AddSingleton<IAcousticAnalyzer, AcousticAnalyzer>();
        return services;
    }
}
