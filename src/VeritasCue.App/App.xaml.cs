using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using VeritasCue.Acoustics;
using VeritasCue.App.Services;
using VeritasCue.App.ViewModels;
using VeritasCue.App.Views;
using VeritasCue.Core.Abstractions;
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

public partial class App : Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VeritasCue",
            "logs");
        Directory.CreateDirectory(logDir);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(logDir, "vcue-.log"),
                formatProvider: CultureInfo.InvariantCulture,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                encoding: System.Text.Encoding.UTF8)
            .CreateLogger();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {
            // SPEC §3.5: LibVLC Core.Initialize() once at startup.
            LibVLCSharp.Shared.Core.Initialize();

            HostApplicationBuilder builder = Host.CreateApplicationBuilder();
            builder.Services.AddSerilog();
            builder.Services.Configure<ToolOptions>(builder.Configuration.GetSection(ToolOptions.SectionName));
            builder.Services.Configure<YtDlpOptions>(builder.Configuration.GetSection(YtDlpOptions.SectionName));
            builder.Services.Configure<WhisperOptions>(builder.Configuration.GetSection(WhisperOptions.SectionName));
            builder.Services.Configure<DiarizationOptions>(builder.Configuration.GetSection(DiarizationOptions.SectionName));
            builder.Services.Configure<VisionOptions>(builder.Configuration.GetSection(VisionOptions.SectionName));
            builder.Services.Configure<LlmOptions>(builder.Configuration.GetSection(LlmOptions.SectionName));

            builder.Services.AddSingleton(_ => new JobStore());
            builder.Services.AddVeritasMedia();
            builder.Services.AddVeritasTranscription();
            builder.Services.AddVeritasDiarization();
            builder.Services.AddVeritasAcoustics();
            builder.Services.AddVeritasVision();
            builder.Services.AddVeritasLlm();
            builder.Services.AddSingleton<CueFusionService>();
            builder.Services.AddVeritasReporting();
            builder.Services.AddSingleton<AnalysisPipeline>();

            builder.Services.AddSingleton<SettingsStore>();
            builder.Services.AddSingleton<DialogService>();
            builder.Services.AddSingleton<PlayerViewModel>();
            builder.Services.AddSingleton<TimelineViewModel>();
            builder.Services.AddSingleton<TranscriptViewModel>();
            builder.Services.AddSingleton<CueDetailViewModel>();
            builder.Services.AddSingleton<SpeakersViewModel>();
            builder.Services.AddSingleton<InspectorViewModel>();
            builder.Services.AddSingleton<FaceCamViewModel>();
            builder.Services.AddSingleton<ShellViewModel>();
            builder.Services.AddSingleton<ShellWindow>();

            _host = builder.Build();
            await _host.StartAsync().ConfigureAwait(true);

            WhisperFactoryProvider whisperFactory = _host.Services.GetRequiredService<WhisperFactoryProvider>();
            whisperFactory.RuntimeLoaded += (msg, fallback) =>
            {
                if (!string.IsNullOrWhiteSpace(fallback))
                {
                    Log.Warning("{Message}. Note: {Fallback}", msg, fallback);
                }
                else
                {
                    Log.Information("{Message}", msg);
                }
            };

            ShellWindow shell = _host.Services.GetRequiredService<ShellWindow>();
            MainWindow = shell;
            shell.Show();

            IToolLocator locator = _host.Services.GetRequiredService<IToolLocator>();
            string whisperModel = _host.Services.GetRequiredService<SettingsStore>().Load().WhisperModel;
            IReadOnlyList<MissingComponent> missing = SetupCheck.FindMissing(locator, whisperModel);
            if (missing.Any(m => m.Required))
            {
                Log.Warning("Missing components: {Missing}", string.Join(", ", missing.Select(m => m.Name)));
                new SetupWindow(locator, whisperModel) { Owner = shell }.ShowDialog();
            }
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Fatal error during application startup.");
            MessageBox.Show(
                $"Failed to start veritas-cue:\n{ex.Message}",
                "Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            await _host.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
            _host.Dispose();
        }

        await Log.CloseAndFlushAsync().ConfigureAwait(true);
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled UI exception.");
        MessageBox.Show(
            $"An unexpected error occurred:\n{e.Exception.Message}",
            "veritas-cue Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unobserved task exception.");
        e.SetObserved();
    }
}
