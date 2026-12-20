using Microsoft.Extensions.DependencyInjection;
using VeritasCue.Core.Abstractions;

namespace VeritasCue.Media;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddVeritasMedia(this IServiceCollection services)
    {
        services.AddSingleton<IToolLocator, ToolLocator>();
        return services;
    }
}
