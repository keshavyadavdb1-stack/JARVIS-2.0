using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.Shell.ViewModels;

/// <summary>
/// ViewModel for Plugin Manager window.
/// Manages installed plugins, marketplace discovery, and plugin lifecycle.
/// </summary>
public sealed class PluginManagerViewModel : INotifyPropertyChanged
{
    private readonly IPluginLifecycle _lifecycle;
    private readonly IPluginHealth _health;
    private readonly ILogger<PluginManagerViewModel> _logger;

    private ObservableCollection<PluginDisplayInfo> _plugins = new();
    public ObservableCollection<PluginDisplayInfo> Plugins
    {
        get => _plugins;
        set => Set(ref _plugins, value);
    }

    private PluginDisplayInfo? _selectedPlugin;
    public PluginDisplayInfo? SelectedPlugin
    {
        get => _selectedPlugin;
        set
        {
            if (Set(ref _selectedPlugin, value))
            {
                EnableCommand.RaiseCanExecuteChanged();
                DisableCommand.RaiseCanExecuteChanged();
                RemoveCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set => Set(ref _isLoading, value);
    }

    private string _statusMessage = string.Empty;
    public string StatusMessage
    {
        get => _statusMessage;
        set => Set(ref _statusMessage, value);
    }

    public NotifyCommand RefreshCommand { get; }
    public NotifyCommand EnableCommand { get; }
    public NotifyCommand DisableCommand { get; }
    public NotifyCommand RemoveCommand { get; }
    public RelayCommand InstallFromMarketplaceCommand { get; }

    public PluginManagerViewModel(
        IPluginLifecycle lifecycle,
        IPluginHealth health,
        ILogger<PluginManagerViewModel> logger)
    {
        _lifecycle = lifecycle;
        _health = health;
        _logger = logger;

        RefreshCommand = new NotifyCommand(async () => await RefreshAsync());
        EnableCommand = new NotifyCommand(async () => await EnableSelectedAsync(), () => CanEnableSelected());
        DisableCommand = new NotifyCommand(async () => await DisableSelectedAsync(), () => CanDisableSelected());
        RemoveCommand = new NotifyCommand(async () => await RemoveSelectedAsync(), () => SelectedPlugin is not null);
        InstallFromMarketplaceCommand = new RelayCommand(OpenMarketplace);

        // Load plugins on initialization
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        IsLoading = true;
        StatusMessage = "Loading plugins...";

        try
        {
            var healthStates = _health.GetAllPluginHealth();
            var pluginList = new List<PluginDisplayInfo>();

            foreach (var state in healthStates)
            {
                pluginList.Add(new PluginDisplayInfo
                {
                    PluginId = state.PluginId,
                    Name = state.PluginId, // TODO: Load from manifest
                    Version = "1.0.0",     // TODO: Load from database
                    Status = state.Status.ToString(),
                    Author = "Unknown",    // TODO: Load from database
                    IsEnabled = state.Status == PluginStatus.Healthy,
                    FaultCount = state.FaultCount
                });
            }

            Application.Current?.Dispatcher.Invoke(() =>
            {
                Plugins.Clear();
                foreach (var plugin in pluginList)
                {
                    Plugins.Add(plugin);
                }
            });

            StatusMessage = $"Loaded {pluginList.Count} plugins";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PluginManager] Failed to refresh plugins");
            StatusMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private bool CanEnableSelected()
    {
        return SelectedPlugin is not null && !SelectedPlugin.IsEnabled;
    }

    private bool CanDisableSelected()
    {
        return SelectedPlugin is not null && SelectedPlugin.IsEnabled;
    }

    private async Task EnableSelectedAsync()
    {
        if (SelectedPlugin is null) return;

        IsLoading = true;
        StatusMessage = $"Enabling {SelectedPlugin.Name}...";

        try
        {
            var result = await _lifecycle.EnableAsync(SelectedPlugin.PluginId);
            if (result.Succeeded)
            {
                StatusMessage = $"Enabled {SelectedPlugin.Name}";
                await RefreshAsync();
            }
            else
            {
                StatusMessage = $"Failed to enable: {result.FailureDetail}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PluginManager] Failed to enable plugin {PluginId}", SelectedPlugin.PluginId);
            StatusMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task DisableSelectedAsync()
    {
        if (SelectedPlugin is null) return;

        IsLoading = true;
        StatusMessage = $"Disabling {SelectedPlugin.Name}...";

        try
        {
            var result = await _lifecycle.DisableAsync(SelectedPlugin.PluginId);
            if (result.Succeeded)
            {
                StatusMessage = $"Disabled {SelectedPlugin.Name}";
                await RefreshAsync();
            }
            else
            {
                StatusMessage = $"Failed to disable: {result.FailureDetail}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PluginManager] Failed to disable plugin {PluginId}", SelectedPlugin.PluginId);
            StatusMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task RemoveSelectedAsync()
    {
        if (SelectedPlugin is null) return;

        var result = System.Windows.MessageBox.Show(
            $"Are you sure you want to remove '{SelectedPlugin.Name}'?",
            "Confirm Removal",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        IsLoading = true;
        StatusMessage = $"Removing {SelectedPlugin.Name}...";

        try
        {
            var removeResult = await _lifecycle.RemoveAsync(SelectedPlugin.PluginId);
            if (removeResult.Succeeded)
            {
                StatusMessage = $"Removed {SelectedPlugin.Name}";
                await RefreshAsync();
            }
            else
            {
                StatusMessage = $"Failed to remove: {removeResult.FailureDetail}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PluginManager] Failed to remove plugin {PluginId}", SelectedPlugin.PluginId);
            StatusMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void OpenMarketplace()
    {
        // TODO: Implement marketplace browser window
        System.Windows.MessageBox.Show("Plugin Marketplace coming soon!", "Marketplace", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // INPC implementation
    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

/// <summary>
/// Display information for a plugin in the manager UI.
/// </summary>
public sealed class PluginDisplayInfo
{
    public string PluginId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public int FaultCount { get; set; }

    public string StatusColor => Status switch
    {
        "Healthy" => "#4CAF50",      // Green
        "Unresponsive" => "#FF9800", // Orange
        "Crashed" => "#FF5722",      // Deep Orange
        "Quarantined" => "#F44336",  // Red
        _ => "#9E9E9E"               // Gray
    };

    public string StatusIcon => Status switch
    {
        "Healthy" => "✓",
        "Unresponsive" => "⚠",
        "Crashed" => "✗",
        "Quarantined" => "⊗",
        _ => "?"
    };
}
