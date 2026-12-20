using Microsoft.Extensions.DependencyInjection;
using VeritasCue.Core.Abstractions;

namespace VeritasCue.Media;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddVeritasMedia(this IServiceCollection services)
    {
        services.AddSingleton<IToolLocator, ToolLocator>();
        services.AddSingleton<IMediaProbe, FfprobeService>();
        services.AddSingleton<IAudioExtractor, FfmpegService>();
        services.AddSingleton<YtDlpService>();
        services.AddSingleton<IMediaAcquirer, MediaAcquirer>();
        return services;
    }
}
