using Microsoft.Extensions.DependencyInjection;
using VeritasCue.Core.Abstractions;

namespace VeritasCue.Diarization;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddVeritasDiarization(
        this IServiceCollection services,
        Action<DiarizationOptions>? configure = null)
    {
        services.AddOptions<DiarizationOptions>();
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.AddSingleton<ISpeakerDiarizer, SpeakerDiarizer>();
        services.AddSingleton<ISpeakerDissolver, SpeakerDissolver>();
        return services;
    }
}
