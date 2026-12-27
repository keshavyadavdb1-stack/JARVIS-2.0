using System.Windows;
using JARVIS.Shell.ViewModels;

namespace JARVIS.Shell.Views;

/// <summary>
/// Plugin Manager window for managing installed plugins.
/// Allows enable/disable/remove operations and marketplace discovery.
/// </summary>
public partial class PluginManagerWindow : Window
{
    public PluginManagerWindow(PluginManagerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
