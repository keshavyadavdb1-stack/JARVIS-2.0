using System.Windows;
using JARVIS.Shell.ViewModels;

namespace JARVIS.Shell.Views;

/// <summary>
/// Memory Manager Window - Phase 6 Part 3
/// </summary>
public partial class MemoryManagerWindow : Window
{
    public MemoryManagerWindow(MemoryManagerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
