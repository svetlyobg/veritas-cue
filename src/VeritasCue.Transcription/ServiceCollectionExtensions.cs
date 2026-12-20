using Microsoft.Extensions.DependencyInjection;
using VeritasCue.Core.Abstractions;

namespace VeritasCue.Transcription;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddVeritasTranscription(this IServiceCollection services)
    {
        services.AddSingleton<WhisperFactoryProvider>();
        services.AddSingleton<ITranscriber, WhisperTranscriber>();
        return services;
    }
}
