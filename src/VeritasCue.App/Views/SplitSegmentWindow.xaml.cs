using System.Windows;
using System.Windows.Controls;
using VeritasCue.App.Converters;
using VeritasCue.Core.Models;

namespace VeritasCue.App.Views;

public partial class SplitSegmentWindow : Window
{
    private readonly TranscriptSegment _segment;

    public int? SelectedSplitIndex { get; private set; }

    public SplitSegmentWindow(TranscriptSegment segment)
    {
        InitializeComponent();
        _segment = segment;

        for (int i = 1; i < segment.Words.Count; i++)
        {
            TranscriptWord w = segment.Words[i];
            WordsList.Items.Add(new WordChoice(
                i,
                FormattableString.Invariant($"[{SecondsToTimestampConverter.Format(w.StartSec)}] {w.Text}")));
        }

        if (WordsList.Items.Count > 0)
        {
            WordsList.SelectedIndex = Math.Max(0, WordsList.Items.Count / 2);
        }
    }

    private void OnWordSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WordsList.SelectedItem is not WordChoice choice)
        {
            SplitButton.IsEnabled = false;
            return;
        }

        SplitButton.IsEnabled = true;
        string partA = string.Join(" ", _segment.Words.Take(choice.WordIndex).Select(w => w.Text));
        string partB = string.Join(" ", _segment.Words.Skip(choice.WordIndex).Select(w => w.Text));
        PartAPreview.Text = $"Part A: {partA}";
        PartBPreview.Text = $"Part B: {partB}";
    }

    private void OnSplitClick(object sender, RoutedEventArgs e)
    {
        if (WordsList.SelectedItem is WordChoice choice)
        {
            SelectedSplitIndex = choice.WordIndex;
            DialogResult = true;
            Close();
        }
    }

    private sealed record WordChoice(int WordIndex, string Display)
    {
        public override string ToString() => Display;
    }
}
