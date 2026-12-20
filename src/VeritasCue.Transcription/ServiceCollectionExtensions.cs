using Microsoft.Extensions.DependencyInjection;

namespace VeritasCue.Transcription;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddVeritasTranscription(this IServiceCollection services)
    {
        return services;
    }
}
