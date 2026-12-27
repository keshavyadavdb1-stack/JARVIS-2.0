using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using JARVIS.Shell.Services;

namespace JARVIS.Shell.ViewModels;

/// <summary>
/// ViewModel for the Dashboard Analytics window.
/// Provides data binding for all dashboard UI elements.
/// Phase 5 Track 2: Dashboard Analytics UI
/// NEXT-4 FIX: Now uses DashboardViewModelAdapter (wraps IDashboardAnalytics from DI)
/// </summary>
public sealed class DashboardViewModel : INotifyPropertyChanged
{
    private readonly DashboardViewModelAdapter _dataService;
    private readonly DateTime _sessionStart;

    public DashboardViewModel(DashboardViewModelAdapter dataService)
    {
        _dataService = dataService;
        _sessionStart = DateTime.Now;
        RecentCommands = new ObservableCollection<RecentCommandItem>();
        TopCapabilities = new ObservableCollection<TopCapabilityItem>();
    }

    // ── Summary Statistics ────────────────────────────────────────────────

    private int _totalCommandsToday;
    public int TotalCommandsToday
    {
        get => _totalCommandsToday;
        set { _totalCommandsToday = value; OnPropertyChanged(); }
    }

    private double _successRateToday;
    public double SuccessRateToday
    {
        get => _successRateToday;
        set { _successRateToday = value; OnPropertyChanged(); }
    }

    private double _avgResponseTime;
    public double AvgResponseTime
    {
        get => _avgResponseTime;
        set { _avgResponseTime = value; OnPropertyChanged(); }
    }

    private string _sessionUptime = "0h 0m";
    public string SessionUptime
    {
        get => _sessionUptime;
        set { _sessionUptime = value; OnPropertyChanged(); }
    }

    // ── System Health ─────────────────────────────────────────────────────

    private double? _cpuUsage;
    public double? CpuUsage
    {
        get => _cpuUsage;
        set { _cpuUsage = value; OnPropertyChanged(); }
    }

    private double _memoryUsage;
    public double MemoryUsage
    {
        get => _memoryUsage;
        set { _memoryUsage = value; OnPropertyChanged(); }
    }

    private double _diskUsage;
    public double DiskUsage
    {
        get => _diskUsage;
        set { _diskUsage = value; OnPropertyChanged(); }
    }

    private int _batteryPercent;
    public int BatteryPercent
    {
        get => _batteryPercent;
        set { _batteryPercent = value; OnPropertyChanged(); }
    }

    // ── Recent Commands & Top Capabilities ────────────────────────────────

    public ObservableCollection<RecentCommandItem> RecentCommands { get; }
    public ObservableCollection<TopCapabilityItem> TopCapabilities { get; }

    private List<int> _hourlyActivity = new();
    public List<int> HourlyActivity
    {
        get => _hourlyActivity;
        set { _hourlyActivity = value; OnPropertyChanged(); }
    }

    // ── Data Loading ──────────────────────────────────────────────────────

    public async Task LoadDataAsync()
    {
        try
        {
            // Load summary statistics
            var summary = await _dataService.GetTodaySummaryAsync();
            TotalCommandsToday = summary.TotalCommands;
            SuccessRateToday = summary.SuccessRate;
            AvgResponseTime = summary.AvgResponseTime;

            // Calculate uptime
            var uptime = DateTime.Now - _sessionStart;
            SessionUptime = $"{uptime.Hours}h {uptime.Minutes}m";

            // Load system health
            var health = await _dataService.GetLatestSystemHealthAsync();
            CpuUsage = health.CpuUsage;
            MemoryUsage = health.MemoryUsage;
            DiskUsage = health.DiskUsage;
            BatteryPercent = health.BatteryPercent;

            // Load recent commands
            var recentCommands = await _dataService.GetRecentCommandsAsync(10);
            RecentCommands.Clear();
            foreach (var cmd in recentCommands)
            {
                RecentCommands.Add(cmd);
            }

            // Load top capabilities
            var topCapabilities = await _dataService.GetTopCapabilitiesAsync(5);
            TopCapabilities.Clear();
            int rank = 1;
            foreach (var cap in topCapabilities)
            {
                TopCapabilities.Add(new TopCapabilityItem
                {
                    Rank = rank++,
                    DisplayName = cap.DisplayName,
                    Count = $"{cap.Count}x"
                });
            }

            // Load hourly activity
            HourlyActivity = await _dataService.GetHourlyActivityAsync();
        }
        catch (Exception ex)
        {
            // Log error but don't crash dashboard
            System.Diagnostics.Debug.WriteLine($"[Dashboard] Error loading data: {ex.Message}");
        }
    }

    // ── INotifyPropertyChanged ────────────────────────────────────────────

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

// ── Data Transfer Objects ─────────────────────────────────────────────────

public sealed class RecentCommandItem
{
    public required string CommandText { get; init; }
    public required string TimeAgo { get; init; }
    public required string Status { get; init; }
}

public sealed class TopCapabilityItem
{
    public required int Rank { get; init; }
    public required string DisplayName { get; init; }
    public required string Count { get; init; }
}
