using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VeritasCue.App.Services;
using VeritasCue.App.ViewModels;
using VeritasCue.Core.Models;

namespace VeritasCue.App.Views;

public partial class ShellWindow : Window
{
    private readonly ShellViewModel _viewModel;
    private readonly SettingsStore _settingsStore;

    public ShellWindow(ShellViewModel viewModel, SettingsStore settingsStore)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _settingsStore = settingsStore;
        DataContext = _viewModel;

        Loaded += OnLoaded;
        Closing += OnClosing;

        TimelineView.SeekRequested += sec => _viewModel.SeekToSeconds(sec);
        TimelineView.CueSelected += cue => _viewModel.CueDetail.SelectedCue = cue;
        TimelineView.SpeakerTurnRightClicked += OnTimelineSpeakerTurnRightClicked;
        TimelineView.PanRequested += (delta, invert) => _viewModel.Timeline.PanByWheel(delta, invert);
        TimelineView.ZoomAtAnchorRequested += (factor, anchorFrac) => _viewModel.Timeline.ZoomAtAnchor(factor, anchorFrac);
        TimelineView.SubjectRangeDragCompleted += async (isMark, startSec, endSec) =>
        {
            await _viewModel.CommitSubjectRangeDragAsync(isMark, startSec, endSec).ConfigureAwait(true);
        };
        _viewModel.OpenSettingsRequested += OnOpenSettingsRequested;
        _viewModel.Transcript.PropertyChanged += OnTranscriptPropertyChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        VlcVideoView.MediaPlayer = _viewModel.Player.MediaPlayer;
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        await _viewModel.ShutdownAsync().ConfigureAwait(true);
        _viewModel.Dispose();
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private async void OnOpenSettingsRequested()
    {
        var vm = new SettingsViewModel(_settingsStore);
        vm.LoadFrom(_viewModel.CurrentAppSettings);

        var dlg = new SettingsWindow(vm) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            AppSettings updated = vm.BuildSettings();
            await _viewModel.SaveUpdatedSettingsAsync(updated).ConfigureAwait(true);
        }
    }

    private void OnPlayerSliderMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider)
        {
            _viewModel.SeekToSeconds(slider.Value);
        }
    }

    private void OnTranscriptSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TranscriptGrid.SelectedItems.Count == 1 &&
            TranscriptGrid.SelectedItem is TranscriptRowItem row &&
            TranscriptGrid.IsKeyboardFocusWithin)
        {
            _viewModel.SeekToSeconds(row.StartSec);
        }
    }

    private void OnTranscriptRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TranscriptGrid.SelectedItem is TranscriptRowItem row)
        {
            _viewModel.SeekToSeconds(row.StartSec);
        }
    }

    private void OnTranscriptScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) > 0.1 && TranscriptGrid.IsMouseOver)
        {
            _viewModel.Transcript.NotifyUserScrolled();
        }
    }

    private void OnTranscriptPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TranscriptViewModel.CurrentRow) &&
            _viewModel.Transcript.CurrentRow is not null &&
            _viewModel.Transcript.ShouldAutoScroll)
        {
            TranscriptGrid.ScrollIntoView(_viewModel.Transcript.CurrentRow);
            if (TranscriptGrid.SelectedItems.Count <= 1)
            {
                TranscriptGrid.SelectedItem = _viewModel.Transcript.CurrentRow;
            }
        }
    }

    private void OnCueBadgeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Cue cue })
        {
            _viewModel.SelectCueAndSeek(cue);
        }
    }

    private void OnRelatedCueClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: string cueId })
        {
            _viewModel.JumpToCueById(cueId);
        }
    }

    private async void OnSpeakerLabelLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { Tag: SpeakerListItem item })
        {
            await _viewModel.Speakers.CommitLabelAsync(item).ConfigureAwait(true);
        }
    }

    private async void OnSpeakerLabelKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox { Tag: SpeakerListItem item })
        {
            await _viewModel.Speakers.CommitLabelAsync(item).ConfigureAwait(true);
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void OnMergeSpeakerClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SpeakerListItem source } btn)
        {
            return;
        }

        List<SpeakerListItem> targets = _viewModel.Speakers.Speakers
            .Where(s => !string.Equals(s.Id, source.Id, StringComparison.Ordinal))
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }

        var menu = new ContextMenu();
        foreach (SpeakerListItem target in targets)
        {
            var mi = new MenuItem { Header = $"Merge {source.DisplayName} into {target.DisplayName}" };
            mi.Click += async (_, _) =>
            {
                await _viewModel.Speakers.RequestMergeAsync(source.Id, target.Id).ConfigureAwait(true);
            };
            menu.Items.Add(mi);
        }

        menu.PlacementTarget = btn;
        menu.IsOpen = true;
    }

    private void OnTranscriptContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (TranscriptGrid.ContextMenu is not ContextMenu menu)
        {
            return;
        }

        menu.Items.Clear();

        List<TranscriptRowItem> selected = TranscriptGrid.SelectedItems
            .OfType<TranscriptRowItem>()
            .ToList();

        if (selected.Count == 0 || !_viewModel.HasReport || _viewModel.IsRunning)
        {
            e.Handled = true;
            return;
        }

        // Split at word… (available when a single segment with >= 2 words is selected)
        if (selected.Count == 1 && selected[0].Segment.Words.Count >= 2)
        {
            TranscriptSegment seg = selected[0].Segment;
            var splitItem = new MenuItem { Header = "Split at word…" };
            splitItem.Click += async (_, _) =>
            {
                var dlg = new SplitSegmentWindow(seg) { Owner = this };
                if (dlg.ShowDialog() == true && dlg.SelectedSplitIndex is int idx)
                {
                    await _viewModel.SplitSegmentAtWordAsync(seg.Id, idx).ConfigureAwait(true);
                }
            };
            menu.Items.Add(splitItem);
            menu.Items.Add(new Separator());
        }

        var assignSubmenu = new MenuItem
        {
            Header = selected.Count == 1
                ? "Assign segment to"
                : FormattableString.Invariant($"Assign {selected.Count} segments to"),
        };

        List<string> segIds = selected.Select(r => r.SegmentId).ToList();
        foreach (SpeakerInfo spk in _viewModel.GetCurrentSpeakers())
        {
            string header = string.IsNullOrWhiteSpace(spk.Label) ? spk.Id : $"{spk.Id} ({spk.Label})";
            var mi = new MenuItem { Header = header };
            mi.Click += async (_, _) =>
            {
                await _viewModel.AssignSegmentsToSpeakerAsync(segIds, spk.Id).ConfigureAwait(true);
            };
            assignSubmenu.Items.Add(mi);
        }

        if (assignSubmenu.Items.Count > 0)
        {
            assignSubmenu.Items.Add(new Separator());
        }

        string nextId = _viewModel.AllocateNextSpeakerId();
        var newSpeakerItem = new MenuItem { Header = $"New speaker ({nextId})" };
        newSpeakerItem.Click += async (_, _) =>
        {
            await _viewModel.AssignSegmentsToSpeakerAsync(segIds, nextId).ConfigureAwait(true);
        };
        assignSubmenu.Items.Add(newSpeakerItem);

        menu.Items.Add(assignSubmenu);
    }

    private void OnTimelineSpeakerTurnRightClicked(SpeakerTurn turn, Point position)
    {
        if (!_viewModel.HasReport || _viewModel.IsRunning)
        {
            return;
        }

        var menu = new ContextMenu();
        var assignSubmenu = new MenuItem { Header = $"Assign turn ({turn.Speaker}) to" };

        foreach (SpeakerInfo spk in _viewModel.GetCurrentSpeakers())
        {
            if (string.Equals(spk.Id, turn.Speaker, StringComparison.Ordinal))
            {
                continue;
            }

            string header = string.IsNullOrWhiteSpace(spk.Label) ? spk.Id : $"{spk.Id} ({spk.Label})";
            var mi = new MenuItem { Header = header };
            mi.Click += async (_, _) =>
            {
                await _viewModel.AssignTurnToSpeakerAsync(turn, spk.Id).ConfigureAwait(true);
            };
            assignSubmenu.Items.Add(mi);
        }

        if (assignSubmenu.Items.Count > 0)
        {
            assignSubmenu.Items.Add(new Separator());
        }

        string nextId = _viewModel.AllocateNextSpeakerId();
        var newSpeakerItem = new MenuItem { Header = $"New speaker ({nextId})" };
        newSpeakerItem.Click += async (_, _) =>
        {
            await _viewModel.AssignTurnToSpeakerAsync(turn, nextId).ConfigureAwait(true);
        };
        assignSubmenu.Items.Add(newSpeakerItem);

        menu.Items.Add(assignSubmenu);
        menu.PlacementTarget = TimelineView;
        menu.IsOpen = true;
    }
}
