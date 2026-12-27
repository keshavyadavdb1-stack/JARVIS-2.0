using System;
using System.Windows;
using System.Windows.Threading;
using JARVIS.Shell.ViewModels;

namespace JARVIS.Shell.Views;

/// <summary>
/// Dashboard window displaying JARVIS analytics, system health, and usage statistics.
/// Phase 5 Track 2: Dashboard Analytics UI
/// </summary>
public partial class DashboardWindow : Window
{
    private readonly DashboardViewModel _viewModel;
    private readonly DispatcherTimer _refreshTimer;

    public DashboardWindow(DashboardViewModel viewModel)
    {
        InitializeComponent();
        
        _viewModel = viewModel;
        DataContext = _viewModel;

        // Auto-refresh every 30 seconds
        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _refreshTimer.Tick += async (s, e) => await RefreshDataAsync();
        _refreshTimer.Start();

        // Initial load
        Loaded += async (s, e) => await RefreshDataAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshDataAsync();
    }

    private async System.Threading.Tasks.Task RefreshDataAsync()
    {
        try
        {
            await _viewModel.LoadDataAsync();
            UpdateUI();
            LastUpdatedText.Text = $"Last updated: {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Error refreshing dashboard: {ex.Message}", "Dashboard Error", 
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateUI()
    {
        // Summary Cards
        TotalCommandsText.Text = _viewModel.TotalCommandsToday.ToString();
        SuccessRateText.Text = $"{_viewModel.SuccessRateToday:F1}%";
        AvgTimeText.Text = $"{_viewModel.AvgResponseTime:F0}ms";
        UptimeText.Text = _viewModel.SessionUptime;

        // System Health with Dynamic Colors
        var cpu = _viewModel.CpuUsage ?? 0;
        CpuPercentText.Text = _viewModel.CpuUsage is null ? "—" : $"{cpu:F1}%";
        CpuProgressBar.Value = cpu;
        CpuProgressBar.Foreground = GetHealthBrush(cpu);
        CpuPercentText.Foreground = GetHealthBrush(cpu);

        MemoryPercentText.Text = $"{_viewModel.MemoryUsage:F1}%";
        MemoryProgressBar.Value = _viewModel.MemoryUsage;
        MemoryProgressBar.Foreground = GetHealthBrush(_viewModel.MemoryUsage);
        MemoryPercentText.Foreground = GetHealthBrush(_viewModel.MemoryUsage);

        DiskPercentText.Text = $"{_viewModel.DiskUsage:F1}%";
        DiskProgressBar.Value = _viewModel.DiskUsage;
        DiskProgressBar.Foreground = GetHealthBrush(_viewModel.DiskUsage);
        DiskPercentText.Foreground = GetHealthBrush(_viewModel.DiskUsage);

        BatteryPercentText.Text = $"{_viewModel.BatteryPercent}%";
        BatteryProgressBar.Value = _viewModel.BatteryPercent;
        BatteryProgressBar.Foreground = GetBatteryBrush(_viewModel.BatteryPercent);
        BatteryPercentText.Foreground = GetBatteryBrush(_viewModel.BatteryPercent);

        // Recent Commands
        RecentCommandsList.ItemsSource = _viewModel.RecentCommands;

        // Top Capabilities
        TopCapabilitiesList.ItemsSource = _viewModel.TopCapabilities;
    }

    private static System.Windows.Media.Brush GetHealthBrush(double percentage)
    {
        return percentage switch
        {
            < 60 => System.Windows.Media.Brushes.LimeGreen,
            < 80 => System.Windows.Media.Brushes.Gold,
            < 90 => System.Windows.Media.Brushes.Orange,
            _ => System.Windows.Media.Brushes.OrangeRed
        };
    }

    private static System.Windows.Media.Brush GetBatteryBrush(int percentage)
    {
        return percentage switch
        {
            >= 60 => System.Windows.Media.Brushes.LimeGreen,
            >= 40 => System.Windows.Media.Brushes.Gold,
            >= 20 => System.Windows.Media.Brushes.Orange,
            _ => System.Windows.Media.Brushes.OrangeRed
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        _refreshTimer.Stop();
        base.OnClosed(e);
    }
}
