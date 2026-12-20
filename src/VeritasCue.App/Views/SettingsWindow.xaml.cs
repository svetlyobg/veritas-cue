using System.Windows;
using VeritasCue.App.ViewModels;

namespace VeritasCue.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;

    public SettingsWindow(SettingsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;
        ApiKeyBox.Password = _viewModel.ApiKeyPlain;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ApiKeyPlain = ApiKeyBox.Password;
        DialogResult = true;
        Close();
    }
}
