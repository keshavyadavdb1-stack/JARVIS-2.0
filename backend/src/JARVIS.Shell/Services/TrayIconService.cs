using System.Windows;
using JARVIS.Contracts.Interfaces;
using JARVIS.MemoryAndKnowledge;
using JARVIS.MemoryAndKnowledge.Analytics;
using JARVIS.MemoryAndKnowledge.KnowledgeGraph;
using JARVIS.MemoryAndKnowledge.Security;
using JARVIS.Shell.Services;
using JARVIS.Shell.ViewModels;
using JARVIS.Shell.Views;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.Shell.Services;

/// <summary>
/// Manages the Windows system tray icon.
/// Double-click: activate the orb.
/// Right-click context menu: Show JARVIS / Dashboard / Plugin Manager / Exit.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
    private readonly OrbWindow _orbWindow;
    private readonly IServiceProvider? _services;
    private System.Windows.Forms.ToolStripMenuItem? _activateMenuItem;
    private DashboardWindow? _dashboardWindow;
    private MemoryManagerWindow? _memoryManagerWindow;
    private PluginManagerWindow? _pluginManagerWindow;
    private VoiceSettingsWindow? _voiceSettingsWindow;
    private PermissionsWindow? _permissionsWindow;

    public TrayIconService(OrbWindow orbWindow, IServiceProvider? services = null)
    {
        _orbWindow  = orbWindow;
        _services   = services;

        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Text    = "JARVIS — Win+J to activate",
            Visible = true
        };

        try
        {
            _notifyIcon.Icon = new System.Drawing.Icon(
                System.IO.Path.Combine(AppContext.BaseDirectory, "Resources", "jarvis.ico"));
        }
        catch
        {
            _notifyIcon.Icon = System.Drawing.SystemIcons.Application;
        }

        _notifyIcon.DoubleClick        += (_, _) => _orbWindow.ActivateOrb();
        _notifyIcon.ContextMenuStrip    = BuildContextMenu();
    }

    public void UpdateTooltip(string text) =>
        _notifyIcon.Text = text.Length > 63 ? text[..63] : text;

    /// <summary>Reflects whether the Win+J global hotkey actually registered.</summary>
    public void SetHotkeyAvailable(bool available)
    {
        if (_activateMenuItem is not null)
            _activateMenuItem.Text = available ? "Activate JARVIS (Win+J)" : "Activate JARVIS (Win+J unavailable)";
        UpdateTooltip(available
            ? "JARVIS — Win+J to activate"
            : "JARVIS — Win+J unavailable; use tray icon");
    }

    /// <summary>Shows a balloon tip notification from the tray icon.</summary>
    public void ShowBalloonTip(string title, string message,
        System.Windows.Forms.ToolTipIcon icon = System.Windows.Forms.ToolTipIcon.Info)
    {
        _notifyIcon.BalloonTipTitle = title.Length   > 63  ? title[..63]   : title;
        _notifyIcon.BalloonTipText  = message.Length > 255 ? message[..255] : message;
        _notifyIcon.BalloonTipIcon  = icon;
        _notifyIcon.ShowBalloonTip(4000);
    }

    private System.Windows.Forms.ContextMenuStrip BuildContextMenu()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        _activateMenuItem = new System.Windows.Forms.ToolStripMenuItem(
            "Activate JARVIS (Win+J)", null, (_, _) => _orbWindow.ActivateOrb());
        menu.Items.Add(_activateMenuItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        
        // Dashboard menu item (Phase 5 Track 2)
        menu.Items.Add("Open Dashboard", null, (_, _) => OpenDashboard());
        
        // Memory Manager menu item (Phase 6-11)
        menu.Items.Add("Memory Manager", null, (_, _) => OpenMemoryManager());

        // Plugins can't be signed or downloaded yet, so this is for developers only.
        if (_services?.GetService<IConfiguration>()?["Plugins:ShowManager"] is { } show && bool.TryParse(show, out var enabled) && enabled)
            menu.Items.Add("Plugin Manager", null, (_, _) => OpenPluginManager());

        // Voice Settings menu item (Phase 4 Step 5)
        menu.Items.Add("Voice Settings", null, (_, _) => OpenVoiceSettings());
        menu.Items.Add("Permissions", null, (_, _) => OpenPermissions());
        if (_services?.GetService<JARVIS.Contracts.Interfaces.IBrowserFormBridge>() is { } browserBridge)
        {
            menu.Items.Add("Copy Browser Pairing Token", null, (_, _) =>
            {
                if (browserBridge.PairingToken is { } token)
                    System.Windows.Application.Current.Dispatcher.Invoke(() => System.Windows.Clipboard.SetText(token));
            });
        }
        
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add($"JARVIS {JARVIS.Contracts.Common.InstallPaths.Version}").Enabled = false;
        menu.Items.Add("Exit", null, (_, _) =>
        {
            _notifyIcon.Visible = false;
            Application.Current.Shutdown();
        });
        return menu;
    }

    private void OpenDashboard()
    {
        try
        {
            // Reuse existing window or create new one
            if (_dashboardWindow == null || !_dashboardWindow.IsLoaded)
            {
                if (_services == null)
                {
                    System.Windows.MessageBox.Show("Dashboard requires full JARVIS initialization.", 
                        "Dashboard", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // NEXT-4 FIX: Use IDashboardAnalytics from DI (no manual construction)
                var analytics = _services.GetService<IDashboardAnalytics>();
                if (analytics == null)
                {
                    System.Windows.MessageBox.Show("Dashboard analytics service not available.", 
                        "Dashboard", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var adapter = new DashboardViewModelAdapter(analytics);
                var viewModel = new DashboardViewModel(adapter);
                
                _dashboardWindow = new DashboardWindow(viewModel);
                WindowOwnership.Attach(_dashboardWindow, _orbWindow);
                _dashboardWindow.Closed += (s, e) => _dashboardWindow = null;
            }

            _dashboardWindow.Show();
            _dashboardWindow.Activate();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Error opening dashboard: {ex.Message}", 
                "Dashboard Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenMemoryManager()
    {
        try
        {
            // Reuse existing window or create new one
            if (_memoryManagerWindow == null || !_memoryManagerWindow.IsLoaded)
            {
                if (_services == null)
                {
                    System.Windows.MessageBox.Show("Memory Manager requires full JARVIS initialization.", 
                        "Memory Manager", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                try
                {
                    // Try DI first (preferred)
                    var viewModel = _services.GetRequiredService<MemoryManagerViewModel>();
                    _memoryManagerWindow = new MemoryManagerWindow(viewModel);
                    WindowOwnership.Attach(_memoryManagerWindow, _orbWindow);
                }
                catch (Exception diEx)
                {
                    // Fallback: Manual construction
                    System.Windows.MessageBox.Show($"DI failed, trying manual construction: {diEx.Message}\n\nPlease report this error.", 
                        "Memory Manager Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                    
                    var memoryRepo = _services.GetRequiredService<MemoryRepository>();
                    var kgRepo = _services.GetRequiredService<KnowledgeGraphRepository>();
                    var logger = _services.GetRequiredService<ILogger<MemoryManagerViewModel>>();
                    var retriever = _services.GetService<IMemoryRetrieve>();
                    var governance = _services.GetService<IMemoryGovernance>();
                    var consent = _services.GetService<IMemoryConsent>();
                    var pii = _services.GetService<IMemoryPIIDetector>();
                    var analytics = _services.GetService<IMemoryAnalytics>();
                    
                    var viewModel = new MemoryManagerViewModel(
                        memoryRepo, kgRepo, logger, retriever, governance, consent, pii, analytics);
                    _memoryManagerWindow = new MemoryManagerWindow(viewModel);
                    WindowOwnership.Attach(_memoryManagerWindow, _orbWindow);
                }
                
                _memoryManagerWindow.Closed += (s, e) => _memoryManagerWindow = null;
            }

            _memoryManagerWindow.Show();
            _memoryManagerWindow.Activate();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Error opening Memory Manager: {ex.Message}\n\nStack: {ex.StackTrace}", 
                "Memory Manager Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void Dispose()
    {
        _dashboardWindow?.Close();
        _memoryManagerWindow?.Close();
        _pluginManagerWindow?.Close();
        _voiceSettingsWindow?.Close();
        _permissionsWindow?.Close();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }

    private void OpenPermissions()
    {
        try
        {
            if (_permissionsWindow is null && _services is not null)
            {
                _permissionsWindow = new PermissionsWindow(_services.GetRequiredService<PermissionsViewModel>());
                WindowOwnership.Attach(_permissionsWindow, _orbWindow);
                _permissionsWindow.Closed += (_, _) => _permissionsWindow = null;
            }

            _permissionsWindow?.Show();
            _permissionsWindow?.Activate();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Error opening Permissions: {ex.Message}",
                "Permissions Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenPluginManager()
    {
        try
        {
            if (_pluginManagerWindow == null || !_pluginManagerWindow.IsLoaded)
            {
                if (_services == null)
                {
                    System.Windows.MessageBox.Show("Plugin Manager requires full JARVIS initialization.",
                        "Plugin Manager", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var viewModel = _services.GetRequiredService<PluginManagerViewModel>();
                _pluginManagerWindow = new PluginManagerWindow(viewModel);
                WindowOwnership.Attach(_pluginManagerWindow, _orbWindow);
                _pluginManagerWindow.Closed += (s, e) => _pluginManagerWindow = null;
            }

            _pluginManagerWindow.Show();
            _pluginManagerWindow.Activate();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Error opening Plugin Manager: {ex.Message}",
                "Plugin Manager Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenVoiceSettings()
    {
        try
        {
            if (_voiceSettingsWindow == null || !_voiceSettingsWindow.IsLoaded)
            {
                if (_services == null)
                {
                    System.Windows.MessageBox.Show("Voice Settings requires full JARVIS initialization.",
                        "Voice Settings", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var viewModel = _services.GetRequiredService<VoiceSettingsViewModel>();
                _voiceSettingsWindow = new VoiceSettingsWindow(viewModel);
                WindowOwnership.Attach(_voiceSettingsWindow, _orbWindow);
                _voiceSettingsWindow.Closed += (s, e) => _voiceSettingsWindow = null;
            }

            _voiceSettingsWindow.Show();
            _voiceSettingsWindow.Activate();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Error opening Voice Settings: {ex.Message}",
                "Voice Settings Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
