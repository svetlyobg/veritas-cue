using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using Serilog;
using VeritasCue.App.Services;
using VeritasCue.Core.Abstractions;

namespace VeritasCue.App.Views;

/// <summary>Shown at startup when required tools or models are missing.</summary>
public partial class SetupWindow : Window
{
    private readonly IToolLocator _locator;
    private readonly string _whisperModel;
    private readonly string? _scriptPath;

    public SetupWindow(IToolLocator locator, string whisperModel)
    {
        InitializeComponent();
        _locator = locator;
        _whisperModel = whisperModel;
        _scriptPath = SetupCheck.FindScript(AppContext.BaseDirectory);
        if (_scriptPath is null)
        {
            StatusText.Text = "setup.ps1 was not found next to the app. Extract the whole zip file again.";
        }

        Refresh();
    }

    private bool Refresh()
    {
        IReadOnlyList<MissingComponent> missing = SetupCheck.FindMissing(_locator, _whisperModel);
        bool ready = !missing.Any(m => m.Required);

        HeadingText.Text = ready ? "Ready to use" : "Some required files are missing";
        DetailText.Text = (ready, missing.Count) switch
        {
            (true, 0) => "All tools and models are installed.",
            (true, _) => "All required files are installed. These optional files are still missing:",
            _ => "setup.ps1 downloads them (about 1 GB) from their official sources. A console window shows the progress.",
        };
        MissingList.ItemsSource = missing
            .Select(m => $"{m.Name} — {m.Purpose}{(m.Required ? " (required)" : " (optional)")}")
            .ToList();
        MissingPanel.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RunButton.IsEnabled = _scriptPath is not null && missing.Count > 0;
        CloseButton.Content = ready ? "Close" : "Not now";
        return ready;
    }

    private void OnCheckClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = Refresh() ? string.Empty : "Required files are still missing.";
    }

    private async void OnRunClick(object sender, RoutedEventArgs e)
    {
        if (_scriptPath is null)
        {
            return;
        }

        RunButton.IsEnabled = false;
        CheckButton.IsEnabled = false;
        try
        {
            ProcessStartInfo startInfo = SetupCheck.BuildStartInfo(
                _scriptPath, _whisperModel, Environment.GetEnvironmentVariable("PATH"));
            Log.Information("Starting setup: {Shell} {Script}", startInfo.FileName, _scriptPath);
            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("PowerShell did not start.");
            StatusText.Text = "Setup is running in the console window…";
            await process.WaitForExitAsync().ConfigureAwait(true);
            Log.Information("Setup finished with exit code {ExitCode}", process.ExitCode);

            bool ready = Refresh();
            StatusText.Text = (process.ExitCode, ready) switch
            {
                (0, true) => string.Empty,
                (0, false) => "Setup finished, but required files are still missing.",
                _ => $"Setup did not finish (exit code {process.ExitCode}). You can run it again; finished downloads are kept.",
            };
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Log.Error(ex, "Could not start setup.ps1.");
            Refresh();
            StatusText.Text = $"Could not start setup.ps1: {ex.Message}";
        }
        finally
        {
            CheckButton.IsEnabled = true;
        }
    }
}
