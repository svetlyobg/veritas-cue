using System.Windows;
using System.Windows.Controls;
using VeritasCue.Core.Serialization;

namespace VeritasCue.App.Controls;

/// <summary>
/// Non-dismissable disclaimer banner (collapsible to a compact one-line reminder, never hidden permanently; SPEC §3.3).
/// </summary>
public partial class DisclaimerBanner : UserControl
{
    private const string CompactReminder = "Behavioral/linguistic cue indicators only — NOT proof of deception.";
    private bool _isCompact;

    public DisclaimerBanner()
    {
        InitializeComponent();
        BannerText.Text = VeritasJson.DefaultDisclaimer;
    }

    private void OnToggleClick(object sender, RoutedEventArgs e)
    {
        _isCompact = !_isCompact;
        BannerText.Text = _isCompact ? CompactReminder : VeritasJson.DefaultDisclaimer;
        ToggleButton.Content = _isCompact ? "Expand" : "Compact";
    }
}
