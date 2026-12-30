using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using VeritasCue.Acoustics;
using VeritasCue.App.Services;
using VeritasCue.App.ViewModels;
using VeritasCue.App.Views;
using VeritasCue.Core.Fusion;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Settings;
using VeritasCue.Diarization;
using VeritasCue.Llm;
using VeritasCue.Media;
using VeritasCue.Reporting;
using VeritasCue.Transcription;
using VeritasCue.Vision;

namespace VeritasCue.App;

internal static class AppServiceRegistration
{
    internal static IServiceCollection AddVeritasCueApp(
        this IServiceCollection services,
        IConfiguration configuration,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (logger is not null)
        {
            services.AddSerilog(logger);
        }
        else
        {
            services.AddSerilog();
        }

        services.Configure<ToolOptions>(configuration.GetSection(ToolOptions.SectionName));
        services.Configure<YtDlpOptions>(configuration.GetSection(YtDlpOptions.SectionName));
        services.Configure<WhisperOptions>(configuration.GetSection(WhisperOptions.SectionName));
        services.Configure<DiarizationOptions>(configuration.GetSection(DiarizationOptions.SectionName));
        services.Configure<VisionOptions>(configuration.GetSection(VisionOptions.SectionName));
        services.Configure<LlmOptions>(configuration.GetSection(LlmOptions.SectionName));

        services.AddSingleton(_ => new JobStore());
        services.AddVeritasMedia();
        services.AddVeritasTranscription();
        services.AddVeritasDiarization();
        services.AddVeritasAcoustics();
        services.AddVeritasVision();
        services.AddVeritasLlm();
        services.AddSingleton<CueFusionService>();
        services.AddVeritasReporting();
        services.AddSingleton<AnalysisPipeline>();

        services.AddSingleton<SettingsStore>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<PlayerViewModel>();
        services.AddSingleton<TimelineViewModel>();
        services.AddSingleton<TranscriptViewModel>();
        services.AddSingleton<CueDetailViewModel>();
        services.AddSingleton<SpeakersViewModel>();
        services.AddSingleton<InspectorViewModel>();
        services.AddSingleton<FaceCamViewModel>();
        services.AddSingleton<ShellViewModel>();
        services.AddSingleton<ShellWindow>();

        return services;
    }
}
