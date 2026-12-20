using System.IO;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using VeritasCue.App.Services;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Serialization;
using VeritasCue.Llm;
using VeritasCue.Reporting;

namespace VeritasCue.App.ViewModels;

public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly AnalysisPipeline _pipeline;
    private readonly SettingsStore _settingsStore;
    private readonly DialogService _dialogs;
    private readonly IEnumerable<IReportExporter> _exporters;
    private readonly LlmOptions _liveLlmOptions;

    private CancellationTokenSource? _jobCts;
    private Task? _activeJobTask;
    private AppSettings _appSettings;
    private AnalysisReport? _currentReport;
    private string? _lastAnalyzedInput;

    public PlayerViewModel Player { get; }
    public TimelineViewModel Timeline { get; }
    public TranscriptViewModel Transcript { get; }
    public CueDetailViewModel CueDetail { get; }
    public SpeakersViewModel Speakers { get; }

    public IReadOnlyList<LanguageMode> LanguageModes { get; } = Enum.GetValues<LanguageMode>();

    [ObservableProperty] private string _inputPath = string.Empty;
    [ObservableProperty] private LanguageMode _selectedLanguageMode = LanguageMode.AutoCodeSwitch;
    [ObservableProperty] private bool _enableVision;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statusText = "Ready. Open a media file, paste a YouTube URL, or open a saved report.json.";
    [ObservableProperty] private bool _hasReport;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _errorDetails;
    [ObservableProperty] private string _qualityBanner = string.Empty;

    public event Action? OpenSettingsRequested;

    public ShellViewModel(
        AnalysisPipeline pipeline,
        SettingsStore settingsStore,
        DialogService dialogs,
        IEnumerable<IReportExporter> exporters,
        IOptions<LlmOptions> llmOptions,
        PlayerViewModel player,
        TimelineViewModel timeline,
        TranscriptViewModel transcript,
        CueDetailViewModel cueDetail,
        SpeakersViewModel speakers)
    {
        _pipeline = pipeline;
        _settingsStore = settingsStore;
        _dialogs = dialogs;
        _exporters = exporters;
        _liveLlmOptions = llmOptions.Value;

        Player = player;
        Timeline = timeline;
        Transcript = transcript;
        CueDetail = cueDetail;
        Speakers = speakers;

        _appSettings = _settingsStore.Load();
        ApplyAppSettingsToUi(_appSettings);

        Player.PositionUpdated += sec =>
        {
            Timeline.PositionSec = sec;
            Transcript.UpdateCurrentTime(sec);
        };

        Timeline.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TimelineViewModel.SelectedCue))
            {
                CueDetail.SelectedCue = Timeline.SelectedCue;
            }
        };

        Speakers.SubjectChangeRequested += OnSubjectChangeRequestedAsync;
    }

    public AppSettings CurrentAppSettings => _appSettings;

    public async Task SaveUpdatedSettingsAsync(AppSettings updated)
    {
        _appSettings = updated;
        ApplyAppSettingsToUi(updated);
        await _settingsStore.SaveAsync(updated).ConfigureAwait(true);
    }

    public void SelectCueAndSeek(Cue cue)
    {
        Timeline.SelectedCue = cue;
        CueDetail.SelectedCue = cue;
        Player.SeekTo(TimeSpan.FromSeconds(cue.StartSec));
    }

    public void JumpToCueById(string cueId)
    {
        Cue? match = _currentReport?.Cues.FirstOrDefault(c => string.Equals(c.Id, cueId, StringComparison.Ordinal));
        if (match is not null)
        {
            SelectCueAndSeek(match);
        }
    }

    public void SeekToSeconds(double sec)
    {
        Player.SeekTo(TimeSpan.FromSeconds(Math.Max(0.0, sec)));
    }

    [RelayCommand]
    private void BrowseInput()
    {
        string? file = _dialogs.OpenMediaFile();
        if (!string.IsNullOrWhiteSpace(file))
        {
            InputPath = file;
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        OpenSettingsRequested?.Invoke();
    }

    [RelayCommand]
    private void DismissError()
    {
        ErrorMessage = null;
        ErrorDetails = null;
    }

    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        if (IsRunning || string.IsNullOrWhiteSpace(InputPath))
        {
            return;
        }

        await RunPipelineCoreAsync(InputPath.Trim(), subjectOverride: null).ConfigureAwait(true);
    }

    [RelayCommand]
    private void CancelAnalysis()
    {
        _jobCts?.Cancel();
        StatusText = "Cancelling...";
    }

    [RelayCommand]
    private async Task OpenReportAsync()
    {
        string? path = _dialogs.OpenReportFile();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            string json = await File.ReadAllTextAsync(path, Encoding.UTF8).ConfigureAwait(true);
            AnalysisReport? report = JsonSerializer.Deserialize(json, VeritasJson.Context.AnalysisReport);
            if (report is null)
            {
                ErrorMessage = "Could not parse the selected report file.";
                return;
            }

            ErrorMessage = null;
            ErrorDetails = null;
            _lastAnalyzedInput = report.Source.OriginalInput;
            InputPath = report.Source.OriginalInput;
            LoadReport(report);
            StatusText = $"Opened report: {Path.GetFileName(path)} ({report.Cues.Count} cues).";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to open report: {ex.Message}";
            ErrorDetails = ex.ToString();
        }
    }

    [RelayCommand]
    private async Task ExportJsonAsync()
    {
        await ExportFormatAsync("json").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExportMarkdownAsync()
    {
        await ExportFormatAsync("md").ConfigureAwait(true);
    }

    private async Task ExportFormatAsync(string format)
    {
        if (_currentReport is null)
        {
            return;
        }

        IReportExporter? exporter = _exporters.FirstOrDefault(
            e => string.Equals(e.Format, format, StringComparison.OrdinalIgnoreCase));
        if (exporter is null)
        {
            return;
        }

        // Apply any edited speaker labels before exporting
        AnalysisReport reportToExport = ApplyEditedSpeakerLabels(_currentReport);
        string defaultName = ReportFileNamer.BuildFileName(reportToExport, format);
        string? outPath = _dialogs.SaveExportFile(defaultName, format);
        if (string.IsNullOrWhiteSpace(outPath))
        {
            return;
        }

        try
        {
            await exporter.ExportAsync(reportToExport, outPath).ConfigureAwait(true);
            StatusText = $"Exported {format.ToUpperInvariant()} report to {outPath}.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Export failed: {ex.Message}";
            ErrorDetails = ex.ToString();
        }
    }

    private async Task OnSubjectChangeRequestedAsync(string newSubjectId)
    {
        if (IsRunning || string.IsNullOrWhiteSpace(_lastAnalyzedInput))
        {
            return;
        }

        // SPEC §7 M7 item 5: changing subject re-runs stages 4–7 only (stages 0–3b resume from JobStore)
        await RunPipelineCoreAsync(_lastAnalyzedInput, subjectOverride: newSubjectId).ConfigureAwait(true);
    }

    private async Task RunPipelineCoreAsync(string input, string? subjectOverride)
    {
        ErrorMessage = null;
        ErrorDetails = null;

        _appSettings.LanguageMode = SelectedLanguageMode;
        _appSettings.EnableVision = EnableVision;
        SyncLiveLlmOptions(_appSettings);

        bool enableLlmForJob = _appSettings.EnableLlm;
        if (enableLlmForJob && !_liveLlmOptions.IsLocalProvider())
        {
            string host = Uri.TryCreate(_liveLlmOptions.Endpoint, UriKind.Absolute, out Uri? u)
                ? u.Host
                : _liveLlmOptions.Endpoint;
            if (!_dialogs.ConfirmCloudProvider(host))
            {
                enableLlmForJob = false;
            }
        }

        AnalysisSettings settings = _appSettings.ToAnalysisSettings(subjectOverride) with
        {
            EnableLlm = enableLlmForJob,
            Llm = enableLlmForJob ? _liveLlmOptions.ToSnapshot() : null,
        };

        _jobCts?.Dispose();
        _jobCts = new CancellationTokenSource();
        CancellationToken ct = _jobCts.Token;

        IsRunning = true;
        ProgressPercent = 0.0;
        StatusText = "Starting analysis...";

        long lastUiTick = 0;
        var progress = new Progress<PipelineProgress>(p =>
        {
            long now = Environment.TickCount64;
            if (p.StageFraction < 1.0 && (now - lastUiTick) < 100)
            {
                return;
            }

            lastUiTick = now;
            double overall = ((p.StageIndex + p.StageFraction) / Math.Max(1, p.StageCount)) * 100.0;
            ProgressPercent = Math.Clamp(overall, 0.0, 100.0);
            StatusText = FormattableString.Invariant(
                $"Stage {p.StageIndex + 1}/{p.StageCount} {p.Stage}: {(int)Math.Round(p.StageFraction * 100)}% — {p.Message}");
        });

        try
        {
            _activeJobTask = Task.Run(async () =>
            {
                FullPipelineResult result = await _pipeline
                    .RunThroughFusionAsync(input, settings, progress, ct)
                    .ConfigureAwait(false);
                return result;
            }, ct);

            FullPipelineResult result = await ((Task<FullPipelineResult>)_activeJobTask).ConfigureAwait(true);
            _lastAnalyzedInput = input;
            LoadReport(result.Report);
            ProgressPercent = 100.0;
            StatusText = FormattableString.Invariant(
                $"Analysis complete — {result.Report.Cues.Count} cues detected.");
        }
        catch (OperationCanceledException)
        {
            StatusText = "Analysis cancelled.";
            ProgressPercent = 0.0;
        }
        catch (VeritasCueException ex)
        {
            ErrorMessage = ex.UserMessage;
            ErrorDetails = BuildTechnicalDetails(ex.TechnicalDetail ?? ex.ToString());
            StatusText = "Analysis stopped with an error.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            ErrorDetails = BuildTechnicalDetails(ex.ToString());
            StatusText = "Analysis failed.";
        }
        finally
        {
            IsRunning = false;
            _activeJobTask = null;
        }
    }

    private void LoadReport(AnalysisReport report)
    {
        _currentReport = report;
        HasReport = true;

        IReadOnlyDictionary<string, string> speakerColors = Speakers.LoadFromDiarization(report.Diarization);
        Timeline.LoadFromReport(report, speakerColors);
        Transcript.LoadFromReport(report, speakerColors);
        CueDetail.SelectedCue = report.Cues.Count > 0 ? report.Cues[0] : null;

        if (!string.IsNullOrWhiteSpace(report.Source.LocalPath) && File.Exists(report.Source.LocalPath))
        {
            Player.LoadMedia(report.Source.LocalPath, report.Probe.DurationSec);
        }

        List<QualityFlag> warnings = report.Quality.Where(f => f != QualityFlag.Ok).ToList();
        QualityBanner = warnings.Count > 0
            ? $"Quality notes: {string.Join(", ", warnings)}"
            : string.Empty;
    }

    private AnalysisReport ApplyEditedSpeakerLabels(AnalysisReport report)
    {
        if (report.Diarization is null || Speakers.Speakers.Count == 0)
        {
            return report;
        }

        Dictionary<string, string?> labelMap = Speakers.Speakers.ToDictionary(
            s => s.Id,
            s => string.IsNullOrWhiteSpace(s.Label) ? null : s.Label.Trim(),
            StringComparer.Ordinal);

        List<SpeakerInfo> updatedSpeakers = report.Diarization.Speakers
            .Select(s => labelMap.TryGetValue(s.Id, out string? lbl) ? s with { Label = lbl } : s)
            .ToList();

        return report with { Diarization = report.Diarization with { Speakers = updatedSpeakers } };
    }

    private void ApplyAppSettingsToUi(AppSettings s)
    {
        SelectedLanguageMode = s.LanguageMode;
        EnableVision = s.EnableVision;
        SyncLiveLlmOptions(s);
    }

    private void SyncLiveLlmOptions(AppSettings s)
    {
        _liveLlmOptions.Provider = s.LlmProvider;
        _liveLlmOptions.Endpoint = s.LlmEndpoint;
        _liveLlmOptions.Model = s.LlmModel;
        _liveLlmOptions.Temperature = s.LlmTemperature;
        _liveLlmOptions.NumCtx = s.LlmNumCtx;
        _liveLlmOptions.Think = s.LlmThink;
        _liveLlmOptions.ApiKey = SettingsStore.UnprotectApiKey(s.EncryptedApiKeyBase64);
    }

    private static string BuildTechnicalDetails(string detail)
    {
        string logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VeritasCue",
            "logs");
        return $"{detail}\n\nLog directory: {logDir}";
    }

    public async Task ShutdownAsync()
    {
        if (_jobCts is not null && !_jobCts.IsCancellationRequested)
        {
            _jobCts.Cancel();
        }

        if (_activeJobTask is not null)
        {
            // SPEC §6.9: cancel and wait <= 5 s on shutdown
            await Task.WhenAny(_activeJobTask, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _jobCts?.Cancel();
        _jobCts?.Dispose();
        Player.Dispose();
    }
}
