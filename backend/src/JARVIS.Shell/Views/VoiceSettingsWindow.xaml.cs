using System.Windows;
using JARVIS.Shell.ViewModels;

namespace JARVIS.Shell.Views;

/// <summary>
/// Voice Settings Window - Phase 4 Step 5
/// </summary>
public partial class VoiceSettingsWindow : Window
{
    public VoiceSettingsWindow(VoiceSettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
