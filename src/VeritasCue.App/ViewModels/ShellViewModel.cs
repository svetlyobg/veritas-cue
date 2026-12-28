using System.IO;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Options;
using VeritasCue.Acoustics;
using VeritasCue.App.Converters;
using VeritasCue.App.Services;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Diarization;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Settings;
using VeritasCue.Core.Text;
using VeritasCue.Llm;
using VeritasCue.Reporting;

namespace VeritasCue.App.ViewModels;

public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly AnalysisPipeline _pipeline;
    private readonly JobStore _jobStore;
    private readonly ISpeakerDissolver _speakerDissolver;
    private readonly SettingsStore _settingsStore;
    private readonly DialogService _dialogs;
    private readonly IEnumerable<IReportExporter> _exporters;
    private readonly LlmOptions _liveLlmOptions;
    private readonly WhisperOptions _liveWhisperOptions;

    private CancellationTokenSource? _jobCts;
    private Task? _activeJobTask;
    private AppSettings _appSettings;
    private AnalysisReport? _currentReport;
    private string? _lastAnalyzedInput;
    private string? _currentJobId;
    private string? _currentExternalReportPath;
    private string? _currentSubjectOverride;
    private string? _pendingImportedSrtPath;
    private List<SpeakerEdit> _speakerEdits = [];
    private List<SubjectRangeEdit> _subjectRangeEdits = [];

    public PlayerViewModel Player { get; }
    public TimelineViewModel Timeline { get; }
    public TranscriptViewModel Transcript { get; }
    public CueDetailViewModel CueDetail { get; }
    public SpeakersViewModel Speakers { get; }
    public InspectorViewModel Inspector { get; }
    public FaceCamViewModel FaceCam { get; }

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

    // Captions overlay state (SPEC §7 M7.5 item 4 — rendered in VideoView.Content)
    [ObservableProperty] private bool _showCaptions = true;
    [ObservableProperty] private string _captionSpeakerPrefix = string.Empty;
    [ObservableProperty] private string _captionBeforeWord = string.Empty;
    [ObservableProperty] private string _captionActiveWord = string.Empty;
    [ObservableProperty] private string _captionAfterWord = string.Empty;
    [ObservableProperty] private bool _hasActiveCaption;

    public bool IsCaptionOverlayVisible => ShowCaptions && HasActiveCaption;

    partial void OnShowCaptionsChanged(bool value) => OnPropertyChanged(nameof(IsCaptionOverlayVisible));
    partial void OnHasActiveCaptionChanged(bool value) => OnPropertyChanged(nameof(IsCaptionOverlayVisible));

    [RelayCommand]
    private void ToggleCaptions()
    {
        ShowCaptions = !ShowCaptions;
    }

    public event Action? OpenSettingsRequested;

    public ShellViewModel(
        AnalysisPipeline pipeline,
        JobStore jobStore,
        ISpeakerDissolver speakerDissolver,
        SettingsStore settingsStore,
        DialogService dialogs,
        IEnumerable<IReportExporter> exporters,
        IOptions<LlmOptions> llmOptions,
        IOptions<WhisperOptions> whisperOptions,
        PlayerViewModel player,
        TimelineViewModel timeline,
        TranscriptViewModel transcript,
        CueDetailViewModel cueDetail,
        SpeakersViewModel speakers,
        InspectorViewModel inspector,
        FaceCamViewModel faceCam)
    {
        _pipeline = pipeline;
        _jobStore = jobStore;
        _speakerDissolver = speakerDissolver;
        _settingsStore = settingsStore;
        _dialogs = dialogs;
        _exporters = exporters;
        _liveLlmOptions = llmOptions.Value;
        _liveWhisperOptions = whisperOptions.Value;

        Player = player;
        Timeline = timeline;
        Transcript = transcript;
        CueDetail = cueDetail;
        Speakers = speakers;
        Inspector = inspector;
        FaceCam = faceCam;

        _appSettings = _settingsStore.Load();
        ApplyAppSettingsToUi(_appSettings);

        Player.PositionUpdated += sec =>
        {
            Timeline.PositionSec = sec;
            Transcript.UpdateCurrentTime(sec);
            Inspector.UpdateAtTime(sec);
            FaceCam.UpdateAtTime(sec);
            UpdateCaptionsAtTime(sec);
        };

        Player.PlayRequested += () => Timeline.ResumeFollowPlayhead();

        Timeline.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TimelineViewModel.SelectedCue))
            {
                CueDetail.SelectedCue = Timeline.SelectedCue;
            }
        };

        Speakers.SubjectChangeRequested += OnSubjectChangeRequestedAsync;
        Speakers.LabelCommitRequested += OnSpeakerLabelCommitRequestedAsync;
        Speakers.MergeRequested += OnSpeakerMergeRequestedAsync;
        Speakers.DissolveRequested += OnSpeakerDissolveRequestedAsync;
        Speakers.UndoRequested += UndoLastSpeakerEditAsync;
    }

    public AppSettings CurrentAppSettings => _appSettings;

    public AnalysisReport? CurrentReport => _currentReport;

    public IReadOnlyList<SpeakerInfo> GetCurrentSpeakers()
    {
        return _currentReport?.Diarization?.Speakers ?? [];
    }

    public string AllocateNextSpeakerId()
    {
        IEnumerable<string> existing = GetCurrentSpeakers().Select(s => s.Id);
        return SpeakerEditApplier.AllocateNextSpeakerId(existing);
    }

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
        Timeline.ResumeFollowPlayhead();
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
        Timeline.ResumeFollowPlayhead();
        Player.SeekTo(TimeSpan.FromSeconds(Math.Max(0.0, sec)));
    }

    public async Task AssignSegmentsToSpeakerAsync(IReadOnlyList<string> segmentIds, string targetSpeakerId)
    {
        if (IsRunning || _currentReport is null || segmentIds.Count == 0 || string.IsNullOrWhiteSpace(targetSpeakerId))
        {
            return;
        }

        var edit = new SpeakerEdit(
            SpeakerEditKind.Assign,
            DateTimeOffset.UtcNow,
            TargetSpeakerId: targetSpeakerId,
            SegmentIds: segmentIds);

        await CommitStructuralSpeakerEditAsync(edit, $"Assigned {segmentIds.Count} segment(s) to {targetSpeakerId}.").ConfigureAwait(true);
    }

    public async Task AssignTurnToSpeakerAsync(SpeakerTurn turn, string targetSpeakerId)
    {
        if (IsRunning || _currentReport is null || string.IsNullOrWhiteSpace(targetSpeakerId))
        {
            return;
        }

        var edit = new SpeakerEdit(
            SpeakerEditKind.Assign,
            DateTimeOffset.UtcNow,
            TargetSpeakerId: targetSpeakerId,
            TurnRanges: [new TimeRange(turn.StartSec, turn.EndSec)]);

        await CommitStructuralSpeakerEditAsync(edit, $"Reassigned turn to {targetSpeakerId}.").ConfigureAwait(true);
    }

    public async Task SplitSegmentAtWordAsync(string segmentId, int splitBeforeWordIndex)
    {
        if (IsRunning || _currentReport is null || string.IsNullOrWhiteSpace(segmentId) || splitBeforeWordIndex <= 0)
        {
            return;
        }

        var edit = new SpeakerEdit(
            SpeakerEditKind.Split,
            DateTimeOffset.UtcNow,
            SegmentId: segmentId,
            SplitBeforeWordIndex: splitBeforeWordIndex);

        await CommitStructuralSpeakerEditAsync(edit, $"Split segment {segmentId} at word #{splitBeforeWordIndex}.").ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task UndoSpeakerEditAsync()
    {
        await UndoLastSpeakerEditAsync().ConfigureAwait(true);
    }

    public async Task CommitSubjectRangeDragAsync(bool isMark, double startSec, double endSec)
    {
        if (IsRunning || _currentReport is null || string.IsNullOrWhiteSpace(_lastAnalyzedInput))
        {
            return;
        }

        double s = Math.Round(Math.Min(startSec, endSec), 3);
        double e = Math.Round(Math.Max(startSec, endSec), 3);
        if (e - s <= 0.05)
        {
            return;
        }

        _currentJobId ??= _pipeline.TryGetJobId(_lastAnalyzedInput);
        var edit = new SubjectRangeEdit(
            isMark ? SubjectRangeEditKind.Mark : SubjectRangeEditKind.Unmark,
            DateTimeOffset.UtcNow,
            StartSec: s,
            EndSec: e);
        _subjectRangeEdits.Add(edit);
        await PersistSubjectRangesAsync().ConfigureAwait(true);

        IReadOnlyList<TimeRange> effective = SubjectRangeEditApplier.Apply(_subjectRangeEdits);
        Timeline.SubjectRanges = effective;
        Timeline.CanUndoSubjectRange = _subjectRangeEdits.Count > 0;

        string action = isMark ? "Marked" : "Unmarked";
        await RunPipelineCoreAsync(_lastAnalyzedInput, subjectOverride: _currentSubjectOverride).ConfigureAwait(true);
        if (ErrorMessage is null)
        {
            StatusText = FormattableString.Invariant(
                $"{action} subject range [{SecondsToTimestampConverter.Format(s)}–{SecondsToTimestampConverter.Format(e)}] ({effective.Count} active range(s)).");
        }
    }

    [RelayCommand]
    public async Task UndoSubjectRangeAsync()
    {
        if (IsRunning || _subjectRangeEdits.Count == 0 || string.IsNullOrWhiteSpace(_lastAnalyzedInput))
        {
            return;
        }

        SubjectRangeEdit removed = _subjectRangeEdits[^1];
        _subjectRangeEdits.RemoveAt(_subjectRangeEdits.Count - 1);
        await PersistSubjectRangesAsync().ConfigureAwait(true);

        IReadOnlyList<TimeRange> effective = SubjectRangeEditApplier.Apply(_subjectRangeEdits);
        Timeline.SubjectRanges = effective;
        Timeline.CanUndoSubjectRange = _subjectRangeEdits.Count > 0;

        await RunPipelineCoreAsync(_lastAnalyzedInput, subjectOverride: _currentSubjectOverride).ConfigureAwait(true);
        if (ErrorMessage is null)
        {
            StatusText = $"Undid subject range {removed.Kind} edit ({effective.Count} active range(s)).";
        }
    }

    [RelayCommand]
    public async Task ClearSubjectRangesAsync()
    {
        if (IsRunning || _currentReport is null || string.IsNullOrWhiteSpace(_lastAnalyzedInput))
        {
            return;
        }

        if (SubjectRangeEditApplier.Apply(_subjectRangeEdits).Count == 0)
        {
            return;
        }

        _currentJobId ??= _pipeline.TryGetJobId(_lastAnalyzedInput);
        _subjectRangeEdits.Add(new SubjectRangeEdit(SubjectRangeEditKind.Clear, DateTimeOffset.UtcNow));
        await PersistSubjectRangesAsync().ConfigureAwait(true);

        Timeline.SubjectRanges = [];
        Timeline.CanUndoSubjectRange = _subjectRangeEdits.Count > 0;

        await RunPipelineCoreAsync(_lastAnalyzedInput, subjectOverride: _currentSubjectOverride).ConfigureAwait(true);
        if (ErrorMessage is null)
        {
            StatusText = "Cleared manual subject ranges; reverted to diarization.";
        }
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

        _currentExternalReportPath = null;
        _currentSubjectOverride = null;
        string? oneShotSrtPath = _pendingImportedSrtPath;
        _pendingImportedSrtPath = null;
        await RunPipelineCoreAsync(InputPath.Trim(), subjectOverride: null, importedSrtPath: oneShotSrtPath).ConfigureAwait(true);
    }

    [RelayCommand]
    private void CancelAnalysis()
    {
        CancellationTokenSource? cts = _jobCts;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished and disposed.
            }
        }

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
            _currentExternalReportPath = path;
            _lastAnalyzedInput = report.Source.OriginalInput;
            _currentSubjectOverride = report.Settings.SubjectSpeaker;
            _currentJobId = _pipeline.TryGetJobId(report.Source.OriginalInput);
            InputPath = report.Source.OriginalInput;

            await LoadSpeakerEditsForCurrentJobAsync().ConfigureAwait(true);
            await LoadSubjectRangesForCurrentJobAsync().ConfigureAwait(true);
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
    private async Task ImportSubtitlesAsync()
    {
        if (IsRunning)
        {
            return;
        }

        string? srtPath = _dialogs.OpenSrtFile();
        if (string.IsNullOrWhiteSpace(srtPath))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(InputPath))
        {
            _pendingImportedSrtPath = srtPath;
            StatusText = $"Selected subtitles: {Path.GetFileName(srtPath)}. Now select a media file and click Analyze.";
            return;
        }

        _pendingImportedSrtPath = null;
        _currentExternalReportPath = null;
        string? preservedSubject = _currentSubjectOverride ?? _currentReport?.Diarization?.SubjectSpeaker;
        await RunPipelineCoreAsync(InputPath.Trim(), preservedSubject, importedSrtPath: srtPath).ConfigureAwait(true);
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

    [RelayCommand]
    private async Task ExportSrtAsync()
    {
        await ExportFormatAsync("srt").ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ExportFilteredSrtAsync()
    {
        if (_currentReport is null)
        {
            return;
        }

        AnalysisReport report = ApplyEditedSpeakerLabels(_currentReport);
        IReadOnlySet<string>? speakerFilter = Transcript.GetSelectedSpeakerFilter();
        string baseName = ReportFileNamer.BuildFileName(report, "srt");
        string defaultName = speakerFilter is { Count: > 0 }
            ? Path.GetFileNameWithoutExtension(baseName) + "_filtered.srt"
            : baseName;

        string? outPath = _dialogs.SaveExportFile(defaultName, "srt");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            return;
        }

        try
        {
            await SrtReportExporter.ExportFilteredAsync(report, outPath, speakerFilter).ConfigureAwait(true);
            string scope = speakerFilter is { Count: > 0 }
                ? $"{speakerFilter.Count} selected speaker(s)"
                : "all speakers";
            StatusText = $"Exported subtitles ({scope}) to {outPath}.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"SRT export failed: {ex.Message}";
            ErrorDetails = ex.ToString();
        }
    }

    [RelayCommand]
    private async Task ExportFilteredTranscriptMarkdownAsync()
    {
        if (_currentReport is null)
        {
            return;
        }

        AnalysisReport report = ApplyEditedSpeakerLabels(_currentReport);
        IReadOnlyList<TranscriptSegment> filtered = Transcript.GetFilteredSegments();
        string filterSummary = Transcript.GetActiveFilterSummary();

        string baseName = ReportFileNamer.BuildFileName(report, "md");
        string filteredName = Path.GetFileNameWithoutExtension(baseName) + "_filtered.md";
        string? outPath = _dialogs.SaveExportFile(filteredName, "md");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            return;
        }

        try
        {
            await FilteredTranscriptExporter.ExportAsync(report, filtered, filterSummary, outPath).ConfigureAwait(true);
            StatusText = FormattableString.Invariant(
                $"Exported filtered transcript ({filtered.Count} segments) to {outPath}.");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Filtered transcript export failed: {ex.Message}";
            ErrorDetails = ex.ToString();
        }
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

        _currentSubjectOverride = newSubjectId;
        // SPEC §7 M7 item 5: changing subject re-runs stages 4–7 only (stages 0–3b resume from JobStore)
        await RunPipelineCoreAsync(_lastAnalyzedInput, subjectOverride: newSubjectId).ConfigureAwait(true);
    }

    private async Task OnSpeakerLabelCommitRequestedAsync(string speakerId, string? newLabel)
    {
        if (_currentReport?.Diarization is null)
        {
            return;
        }

        SpeakerInfo? existing = _currentReport.Diarization.Speakers.FirstOrDefault(
            s => string.Equals(s.Id, speakerId, StringComparison.Ordinal));
        if (existing is null)
        {
            return;
        }

        string? normalizedOld = string.IsNullOrWhiteSpace(existing.Label) ? null : existing.Label.Trim();
        string? normalizedNew = string.IsNullOrWhiteSpace(newLabel) ? null : newLabel.Trim();
        if (string.Equals(normalizedOld, normalizedNew, StringComparison.Ordinal))
        {
            return;
        }

        // Persist label edit to speaker-edits.json (coalescing back-to-back label edits for same speaker)
        var edit = new SpeakerEdit(SpeakerEditKind.Label, DateTimeOffset.UtcNow, SpeakerId: speakerId, Label: normalizedNew);
        if (_speakerEdits.Count > 0 &&
            _speakerEdits[^1].Kind == SpeakerEditKind.Label &&
            string.Equals(_speakerEdits[^1].SpeakerId, speakerId, StringComparison.Ordinal))
        {
            _speakerEdits[^1] = edit;
        }
        else
        {
            _speakerEdits.Add(edit);
        }

        await PersistSpeakerEditsAsync().ConfigureAwait(true);

        // Update report in memory and persist to report.json WITHOUT re-running any pipeline stage (M7.1 item 2)
        _currentReport = ApplyEditedSpeakerLabels(_currentReport);
        await PersistCurrentReportAsync().ConfigureAwait(true);

        PropagateSpeakerLabelsToUi();
        Speakers.CanUndo = _speakerEdits.Count > 0;
        StatusText = normalizedNew is null
            ? $"Cleared label for {speakerId}."
            : $"Updated label for {speakerId} → \"{normalizedNew}\".";
    }

    private async Task OnSpeakerMergeRequestedAsync(string sourceSpeakerId, string targetSpeakerId)
    {
        if (IsRunning || _currentReport?.Diarization is null)
        {
            return;
        }

        if (string.Equals(_currentSubjectOverride, sourceSpeakerId, StringComparison.Ordinal))
        {
            _currentSubjectOverride = targetSpeakerId;
        }

        var edit = new SpeakerEdit(
            SpeakerEditKind.Merge,
            DateTimeOffset.UtcNow,
            SourceSpeakerId: sourceSpeakerId,
            TargetSpeakerId: targetSpeakerId);

        await CommitStructuralSpeakerEditAsync(edit, $"Merged {sourceSpeakerId} into {targetSpeakerId}.").ConfigureAwait(true);
    }

    private async Task OnSpeakerDissolveRequestedAsync(string sourceSpeakerId)
    {
        if (IsRunning || _currentReport?.Diarization is null || string.IsNullOrWhiteSpace(_lastAnalyzedInput))
        {
            return;
        }

        string? jobId = _currentJobId ?? _pipeline.TryGetJobId(_lastAnalyzedInput);
        if (string.IsNullOrWhiteSpace(jobId))
        {
            ErrorMessage = "Cannot dissolve speaker: job directory not found for this report.";
            return;
        }

        string rawWavPath = Path.Combine(_jobStore.GetJobDirectory(jobId), AnalysisPipeline.RawWavArtifact);
        if (!File.Exists(rawWavPath))
        {
            ErrorMessage = "Cannot dissolve speaker: extracted audio.wav is missing from the job directory. Re-run Analyze first.";
            return;
        }

        IsRunning = true;
        StatusText = $"Computing speaker embeddings to dissolve {sourceSpeakerId}...";
        ErrorMessage = null;
        ErrorDetails = null;

        DissolveProposal proposal;
        try
        {
            proposal = await _speakerDissolver
                .ComputeDissolveAsync(rawWavPath, _currentReport.Diarization, sourceSpeakerId)
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            IsRunning = false;
            ErrorMessage = $"Dissolve failed: {ex.Message}";
            ErrorDetails = BuildTechnicalDetails(ex.ToString());
            StatusText = "Dissolve failed.";
            return;
        }
        finally
        {
            IsRunning = false;
        }

        if (string.Equals(_currentSubjectOverride, sourceSpeakerId, StringComparison.Ordinal))
        {
            _currentSubjectOverride = null;
        }

        var edit = new SpeakerEdit(
            SpeakerEditKind.Dissolve,
            DateTimeOffset.UtcNow,
            SourceSpeakerId: sourceSpeakerId,
            TurnReassignments: proposal.Reassignments);

        int reassignedCount = proposal.Reassignments.Count(r => !string.IsNullOrWhiteSpace(r.TargetSpeaker));
        await CommitStructuralSpeakerEditAsync(
            edit,
            FormattableString.Invariant($"Dissolved {sourceSpeakerId}: {reassignedCount} turn(s) reassigned, {proposal.UnassignedTurns.Count} unassigned."))
            .ConfigureAwait(true);

        if (proposal.UnassignedTurns.Count > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine(FormattableString.Invariant(
                $"{proposal.UnassignedTurns.Count} turn(s) of {sourceSpeakerId} stayed unassigned for manual review:"));
            sb.AppendLine();
            foreach (UnassignedTurnInfo u in proposal.UnassignedTurns.Take(20))
            {
                sb.AppendLine(FormattableString.Invariant(
                    $"• [{SecondsToTimestampConverter.Format(u.StartSec)}–{SecondsToTimestampConverter.Format(u.EndSec)}] {u.Reason}"));
            }

            if (proposal.UnassignedTurns.Count > 20)
            {
                sb.AppendLine(FormattableString.Invariant($"… and {proposal.UnassignedTurns.Count - 20} more."));
            }

            sb.AppendLine();
            sb.Append("Filter the transcript to (unassigned) and right-click segments to assign them manually.");
            _dialogs.ShowInfo("Dissolve Speaker — Manual Review", sb.ToString());
        }
    }

    private async Task CommitStructuralSpeakerEditAsync(SpeakerEdit edit, string completionNote)
    {
        if (string.IsNullOrWhiteSpace(_lastAnalyzedInput))
        {
            ErrorMessage = "Cannot apply speaker edit: source media input is unknown.";
            return;
        }

        _currentJobId ??= _pipeline.TryGetJobId(_lastAnalyzedInput);
        _speakerEdits.Add(edit);
        await PersistSpeakerEditsAsync().ConfigureAwait(true);
        Speakers.CanUndo = _speakerEdits.Count > 0;

        // Re-run stages 4–7 only (stages 0–3b resume from JobStore)
        await RunPipelineCoreAsync(_lastAnalyzedInput, subjectOverride: _currentSubjectOverride).ConfigureAwait(true);
        if (ErrorMessage is null)
        {
            StatusText = completionNote;
        }
    }

    private async Task UndoLastSpeakerEditAsync()
    {
        if (IsRunning || _speakerEdits.Count == 0 || _currentReport is null)
        {
            return;
        }

        SpeakerEdit removed = _speakerEdits[^1];
        _speakerEdits.RemoveAt(_speakerEdits.Count - 1);
        await PersistSpeakerEditsAsync().ConfigureAwait(true);
        Speakers.CanUndo = _speakerEdits.Count > 0;

        if (removed.Kind == SpeakerEditKind.Label)
        {
            // Recompute labels from base speakers.json + remaining edits without re-running stages 4–7
            Dictionary<string, string?> restoredLabels = await RecomputeEffectiveLabelsAsync().ConfigureAwait(true);
            if (_currentReport.Diarization is not null)
            {
                List<SpeakerInfo> updatedSpeakers = _currentReport.Diarization.Speakers
                    .Select(s => restoredLabels.TryGetValue(s.Id, out string? lbl) ? s with { Label = lbl } : s with { Label = null })
                    .ToList();
                _currentReport = _currentReport with
                {
                    Diarization = _currentReport.Diarization with { Speakers = updatedSpeakers },
                };
                await PersistCurrentReportAsync().ConfigureAwait(true);
                LoadReport(_currentReport);
            }

            StatusText = $"Undid label edit for {removed.SpeakerId}.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(_lastAnalyzedInput))
        {
            await RunPipelineCoreAsync(_lastAnalyzedInput, subjectOverride: _currentSubjectOverride).ConfigureAwait(true);
            if (ErrorMessage is null)
            {
                StatusText = $"Undid {removed.Kind} speaker edit.";
            }
        }
    }

    private async Task<Dictionary<string, string?>> RecomputeEffectiveLabelsAsync()
    {
        var labels = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(_currentJobId))
        {
            DiarizationResult? baseDia = await _pipeline.LoadBaseDiarizationAsync(_currentJobId).ConfigureAwait(true);
            if (baseDia is not null)
            {
                foreach (SpeakerInfo s in baseDia.Speakers)
                {
                    labels[s.Id] = s.Label;
                }
            }
        }

        foreach (SpeakerEdit edit in _speakerEdits)
        {
            if (edit.Kind == SpeakerEditKind.Label && !string.IsNullOrWhiteSpace(edit.SpeakerId))
            {
                labels[edit.SpeakerId] = string.IsNullOrWhiteSpace(edit.Label) ? null : edit.Label.Trim();
            }
        }

        return labels;
    }

    private async Task LoadSpeakerEditsForCurrentJobAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentJobId))
        {
            _speakerEdits = [];
            Speakers.CanUndo = false;
            return;
        }

        SpeakerEditLog log = await _pipeline.LoadSpeakerEditsAsync(_currentJobId).ConfigureAwait(true);
        _speakerEdits = log.Edits.ToList();
        Speakers.CanUndo = _speakerEdits.Count > 0;
    }

    private async Task LoadSubjectRangesForCurrentJobAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentJobId))
        {
            _subjectRangeEdits = [];
            Timeline.SubjectRanges = [];
            Timeline.CanUndoSubjectRange = false;
            return;
        }

        SubjectRangeEditLog log = await _pipeline.LoadSubjectRangesAsync(_currentJobId).ConfigureAwait(true);
        _subjectRangeEdits = log.Edits.ToList();
        Timeline.SubjectRanges = SubjectRangeEditApplier.Apply(_subjectRangeEdits);
        Timeline.CanUndoSubjectRange = _subjectRangeEdits.Count > 0;
    }

    private async Task PersistSubjectRangesAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentJobId))
        {
            return;
        }

        var log = new SubjectRangeEditLog(VeritasJson.SchemaVersion, _subjectRangeEdits);
        await _pipeline.SaveSubjectRangesAsync(_currentJobId, log).ConfigureAwait(true);
    }

    private async Task PersistSpeakerEditsAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentJobId))
        {
            return;
        }

        var log = new SpeakerEditLog(VeritasJson.SchemaVersion, _speakerEdits);
        await _pipeline.SaveSpeakerEditsAsync(_currentJobId, log).ConfigureAwait(true);
    }

    private async Task PersistCurrentReportAsync()
    {
        if (_currentReport is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_currentJobId))
        {
            await _pipeline.SaveReportArtifactAsync(_currentJobId, _currentReport).ConfigureAwait(true);
        }

        if (!string.IsNullOrWhiteSpace(_currentExternalReportPath) && File.Exists(_currentExternalReportPath))
        {
            await JobStore.WriteJsonAtomicAsync(
                _currentExternalReportPath,
                _currentReport,
                VeritasJson.Context.AnalysisReport).ConfigureAwait(true);
        }
    }

    private void PropagateSpeakerLabelsToUi()
    {
        if (_currentReport is null)
        {
            return;
        }

        IReadOnlyDictionary<string, string?> labelMap = Speakers.GetLabelMap();
        string? subject = _currentReport.Diarization is { Enabled: true } ? _currentReport.Diarization.SubjectSpeaker : null;
        double overlapSec = _currentReport.Diarization?.OverlapSec ?? 0.0;

        Transcript.RefreshSpeakerLabels(labelMap, subject);
        Timeline.UpdateSpeakerLabels(labelMap);
        CueDetail.SetSpeakerLabels(labelMap);
        Inspector.RefreshSpeakerLabels(labelMap);
        FaceCam.UpdateSpeakerLabels(labelMap);
        UpdateCaptionsAtTime(Player.PositionSec);
        if (!string.IsNullOrWhiteSpace(subject))
        {
            Speakers.RefreshStatusLabels(subject, overlapSec);
        }
    }

    private async Task RunPipelineCoreAsync(string input, string? subjectOverride, string? importedSrtPath = null)
    {
        ErrorMessage = null;
        ErrorDetails = null;

        _appSettings.LanguageMode = SelectedLanguageMode;
        _appSettings.EnableVision = EnableVision;
        _liveWhisperOptions.Threads = _appSettings.WhisperMaxThreads;
        _liveWhisperOptions.Device = _appSettings.WhisperDevice;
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

        string? targetJobId = _pipeline.TryGetJobId(input);
        if (!string.Equals(targetJobId, _currentJobId, StringComparison.Ordinal))
        {
            _currentJobId = targetJobId;
            await LoadSubjectRangesForCurrentJobAsync().ConfigureAwait(true);
        }

        IReadOnlyList<TimeRange> manualSubjectRanges = SubjectRangeEditApplier.Apply(_subjectRangeEdits);
        AnalysisSettings settings = _appSettings.ToAnalysisSettings(subjectOverride) with
        {
            EnableLlm = enableLlmForJob,
            Llm = enableLlmForJob ? _liveLlmOptions.ToSnapshot() : null,
            ImportedSrtPath = importedSrtPath,
            SubjectRanges = manualSubjectRanges.Count > 0 ? manualSubjectRanges : null,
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
            _currentJobId = result.JobId;
            await LoadSpeakerEditsForCurrentJobAsync().ConfigureAwait(true);
            await LoadSubjectRangesForCurrentJobAsync().ConfigureAwait(true);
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
            CancellationTokenSource? cts = _jobCts;
            _jobCts = null;
            cts?.Dispose();
        }
    }

    private void LoadReport(AnalysisReport report)
    {
        bool sameMedia = _currentReport is not null &&
                         string.Equals(_currentReport.Source.LocalPath, report.Source.LocalPath, StringComparison.OrdinalIgnoreCase);

        _currentReport = report;
        HasReport = true;

        IReadOnlyDictionary<string, string> speakerColors = Speakers.LoadFromDiarization(report.Diarization);
        IReadOnlyDictionary<string, string?> speakerLabels = Speakers.GetLabelMap();
        Speakers.CanUndo = _speakerEdits.Count > 0;

        Timeline.LoadFromReport(report, speakerColors);
        Transcript.LoadFromReport(report, speakerColors);
        Inspector.LoadFromReport(report);
        FaceCam.LoadFromReport(report);
        CueDetail.SetSpeakerLabels(speakerLabels);
        CueDetail.SelectedCue = report.Cues.Count > 0 ? report.Cues[0] : null;
        UpdateCaptionsAtTime(0.0);

        LoadAudioVisualsInBackground(report);

        if (!sameMedia && !string.IsNullOrWhiteSpace(report.Source.LocalPath) && File.Exists(report.Source.LocalPath))
        {
            Player.LoadMedia(report.Source.LocalPath, report.Probe.DurationSec);
        }

        List<QualityFlag> warnings = report.Quality.Where(f => f != QualityFlag.Ok).ToList();
        var bannerParts = new List<string>();
        if (warnings.Count > 0)
        {
            bannerParts.Add($"Quality flags: {string.Join(", ", warnings)}");
        }

        if (report.Vision is { QualityNotes.Count: > 0 } vis)
        {
            foreach (string note in vis.QualityNotes)
            {
                if (!string.IsNullOrWhiteSpace(note) &&
                    (note.Contains("not visible enough", StringComparison.OrdinalIgnoreCase) ||
                     note.Contains("uncertain", StringComparison.OrdinalIgnoreCase) ||
                     note.Contains("disabled", StringComparison.OrdinalIgnoreCase)))
                {
                    bannerParts.Add(note);
                }
            }
        }

        QualityBanner = bannerParts.Count > 0
            ? string.Join(" · ", bannerParts)
            : string.Empty;
    }

    private AnalysisReport ApplyEditedSpeakerLabels(AnalysisReport report)
    {
        if (report.Diarization is null || Speakers.Speakers.Count == 0)
        {
            return report;
        }

        IReadOnlyDictionary<string, string?> labelMap = Speakers.GetLabelMap();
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

    private void UpdateCaptionsAtTime(double sec)
    {
        if (_currentReport is null || _currentReport.Transcript.Segments.Count == 0)
        {
            HasActiveCaption = false;
            return;
        }

        IReadOnlyList<TranscriptSegment> segs = _currentReport.Transcript.Segments;
        TranscriptSegment? active = null;
        int lo = 0;
        int hi = segs.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            TranscriptSegment s = segs[mid];
            if (sec < s.StartSec)
            {
                hi = mid - 1;
            }
            else if (sec > s.EndSec + 0.12)
            {
                lo = mid + 1;
            }
            else
            {
                active = s;
                break;
            }
        }

        if (active is null || string.IsNullOrWhiteSpace(active.Text))
        {
            HasActiveCaption = false;
            return;
        }

        string prefix = string.Empty;
        if (!string.IsNullOrWhiteSpace(active.Speaker))
        {
            IReadOnlyDictionary<string, string?> labels = Speakers.GetLabelMap();
            string spkDisplay = labels.TryGetValue(active.Speaker, out string? custom) && !string.IsNullOrWhiteSpace(custom)
                ? custom.Trim()
                : active.Speaker;
            prefix = $"{spkDisplay}: ";
        }

        CaptionSpeakerPrefix = prefix;

        // SRT word timings are synthetic (proportional by character count): highlight the whole cue instead of active word.
        if (SrtReader.IsSrtImport(_currentReport.Transcript))
        {
            CaptionBeforeWord = string.Empty;
            CaptionActiveWord = active.Text;
            CaptionAfterWord = string.Empty;
            HasActiveCaption = true;
            return;
        }

        if (active.Words.Count == 0)
        {
            CaptionBeforeWord = active.Text;
            CaptionActiveWord = string.Empty;
            CaptionAfterWord = string.Empty;
            HasActiveCaption = true;
            return;
        }

        int activeIdx = -1;
        for (int i = 0; i < active.Words.Count; i++)
        {
            TranscriptWord w = active.Words[i];
            if (sec >= w.StartSec - 0.03 && sec <= w.EndSec + 0.08)
            {
                activeIdx = i;
                break;
            }

            if (sec >= w.StartSec)
            {
                activeIdx = i;
            }
        }

        if (activeIdx < 0)
        {
            CaptionBeforeWord = string.Join(" ", active.Words.Select(w => w.Text));
            CaptionActiveWord = string.Empty;
            CaptionAfterWord = string.Empty;
        }
        else
        {
            string before = activeIdx > 0
                ? string.Join(" ", active.Words.Take(activeIdx).Select(w => w.Text)) + " "
                : string.Empty;
            string current = active.Words[activeIdx].Text;
            string after = activeIdx + 1 < active.Words.Count
                ? " " + string.Join(" ", active.Words.Skip(activeIdx + 1).Select(w => w.Text))
                : string.Empty;

            CaptionBeforeWord = before;
            CaptionActiveWord = current;
            CaptionAfterWord = after;
        }

        HasActiveCaption = true;
    }

    private void LoadAudioVisualsInBackground(AnalysisReport report)
    {
        string? jobDir = !string.IsNullOrWhiteSpace(_currentJobId)
            ? _jobStore.GetJobDirectory(_currentJobId)
            : (!string.IsNullOrWhiteSpace(_currentExternalReportPath) ? Path.GetDirectoryName(_currentExternalReportPath) : null);

        if (string.IsNullOrWhiteSpace(jobDir) || !Directory.Exists(jobDir))
        {
            return;
        }

        double duration = report.Probe.DurationSec;
        AnalysisReport targetReport = report;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;

        _ = Task.Run(() =>
        {
            try
            {
                string wfPath = Path.Combine(jobDir, WaveformGenerator.FileName);
                string wavPath = Path.Combine(jobDir, AnalysisPipeline.RawWavArtifact);

                WaveformData? wf = WaveformGenerator.TryLoad(wfPath);
                IReadOnlyList<SpectrogramTileInfo> tiles = SpectrogramGenerator.FindExistingTiles(jobDir, duration);

                if ((wf is null || tiles.Count == 0) && File.Exists(wavPath))
                {
                    float[] samples = WavReader.ReadMono16k(wavPath);
                    wf ??= WaveformGenerator.GenerateAndSave(samples, wfPath);
                    if (tiles.Count == 0)
                    {
                        tiles = SpectrogramGenerator.GenerateTiles(samples, jobDir);
                    }
                }

                dispatcher?.BeginInvoke(() =>
                {
                    if (ReferenceEquals(_currentReport, targetReport))
                    {
                        Timeline.SetAudioVisuals(wf, tiles);
                    }
                });
            }
            catch
            {
                // Best-effort visualization load; timeline still works without waveform/spectrogram.
            }
        });
    }

    public async Task ShutdownAsync()
    {
        CancellationTokenSource? cts = _jobCts;
        if (cts is not null)
        {
            try
            {
                if (!cts.IsCancellationRequested)
                {
                    cts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
                // Ignore.
            }
        }

        if (_activeJobTask is not null)
        {
            // SPEC §6.9: cancel and wait <= 5 s on shutdown
            await Task.WhenAny(_activeJobTask, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts = _jobCts;
        _jobCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore.
            }

            cts.Dispose();
        }

        FaceCam.Dispose();
        Player.Dispose();
    }
}
