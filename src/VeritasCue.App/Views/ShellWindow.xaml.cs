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
        if (TranscriptGrid.SelectedItem is TranscriptRowItem row && TranscriptGrid.IsKeyboardFocusWithin)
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
            TranscriptGrid.SelectedItem = _viewModel.Transcript.CurrentRow;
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
}
