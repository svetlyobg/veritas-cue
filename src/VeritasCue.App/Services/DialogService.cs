using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace VeritasCue.App.Services;

public sealed class DialogService
{
    public string? OpenMediaFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select video or media file",
            Filter = "Supported Media (*.mp4;*.mov;*.mkv;*.webm)|*.mp4;*.mov;*.mkv;*.webm|All Files (*.*)|*.*",
            CheckFileExists = true,
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public string? OpenReportFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open analysis report (report.json)",
            Filter = "Analysis Report (*.json)|*.json|All Files (*.*)|*.*",
            CheckFileExists = true,
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public string? OpenSrtFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import subtitles (.srt)",
            Filter = "SubRip Subtitles (*.srt)|*.srt|All Files (*.*)|*.*",
            CheckFileExists = true,
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public string? SaveExportFile(string defaultFileName, string format, string? defaultDirectory = null)
    {
        string ext = format.Trim().TrimStart('.').ToLowerInvariant();
        string filter = ext switch
        {
            "md" => "Markdown Report (*.md)|*.md|All Files (*.*)|*.*",
            "srt" => "SubRip Subtitles (*.srt)|*.srt|All Files (*.*)|*.*",
            _ => "JSON Report (*.json)|*.json|All Files (*.*)|*.*",
        };

        string initialDir = !string.IsNullOrWhiteSpace(defaultDirectory)
            ? defaultDirectory
            : Path.GetFullPath("exports");
        Directory.CreateDirectory(initialDir);

        var dlg = new SaveFileDialog
        {
            Title = $"Export {ext.ToUpperInvariant()} Report",
            FileName = defaultFileName,
            DefaultExt = $".{ext}",
            Filter = filter,
            InitialDirectory = initialDir,
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public bool ConfirmCloudProvider(string host)
    {
        MessageBoxResult res = MessageBox.Show(
            $"Transcript text will be sent to {host}.\n\nDo you want to proceed with cloud linguistic analysis for this job?",
            "Cloud LLM Privacy Confirmation",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        return res == MessageBoxResult.Yes;
    }

    public void ShowInfo(string title, string message)
    {
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
