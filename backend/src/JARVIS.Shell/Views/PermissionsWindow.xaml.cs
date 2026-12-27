using System.Windows;
using JARVIS.Shell.ViewModels;

namespace JARVIS.Shell.Views;

public partial class PermissionsWindow : Window
{
    private readonly PermissionsViewModel _viewModel;

    public PermissionsWindow(PermissionsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        ShowEmptyText();
        // Answers given while the window is open show up when the user comes back to it.
        Activated += (_, _) => { _viewModel.Refresh(); ShowEmptyText(); };
    }

    private void AskAgain_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: StoredPermission item })
            _viewModel.AskAgain(item);
        ShowEmptyText();
    }

    private void ShowEmptyText() =>
        EmptyText.Visibility = _viewModel.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
}
