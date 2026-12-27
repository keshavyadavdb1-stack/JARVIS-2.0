using Microsoft.Extensions.Primitives;
using System.Windows;
using JARVIS.Contracts.Interfaces;
using JARVIS.Shell.Services;
using JARVIS.Shell.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace JARVIS.Shell;

/// <summary>
/// WPF application entry point.
/// Launches the orb window — the only visible UI surface.
/// ADR-003: WPF as the desktop UI framework.
/// </summary>
public partial class App : System.Windows.Application
{
    private IServiceProvider?     _services;
    private TrayIconService?      _tray;
    private GlobalHotkeyService?  _hotkey;
    private VoiceInputService?    _voice;
    private IDisposable? _configurationChanges;

    public void SetServiceProvider(IServiceProvider services)
    {
        _services = services;
    }

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // F30: an exception escaping an async void UI handler used to terminate the process.
        // Log it and keep the assistant running; the orb is reset to a usable state.
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        OrbWindow orb;
        if (_services is not null)
        {
            var vm  = _services.GetRequiredService<OrbViewModel>();
            var stt = _services.GetService<JARVIS.Contracts.Interfaces.ISpeechToText>();
            var wakeWord = _services.GetService<JARVIS.VoiceRuntime.VoiceSettings>()?.UseWakeWord == false
                ? null : _services.GetService<JARVIS.Contracts.Interfaces.IWakeWordDetector>();
            orb     = new OrbWindow(vm);
            _voice  = new VoiceInputService(vm, stt, wakeWord, _services.GetService<ILogger<VoiceInputService>>());
        }
        else
        {
            // Dev/demo mode — no backend
            var vm  = new OrbViewModel();
            orb     = new OrbWindow(vm);
            _voice  = new VoiceInputService(vm, null, null);
        }

        // Tray icon
        _tray = new TrayIconService(orb, _services);

        // B1 fix: wire tray balloon tip into NotificationDispatcher now that TrayIconService exists
        if (_services is not null)
        {
            var dispatcher = _services.GetService<INotificationDispatcher>();
            dispatcher?.SetBalloonTipDelegate((title, msg) => _tray.ShowBalloonTip(title, msg));
        }

        // Win+J hotkey — registered after window handle is ready
        _hotkey = new GlobalHotkeyService(_services?.GetService<ILogger<GlobalHotkeyService>>());
        orb.SourceInitialized += (_, _) =>
        {
            _hotkey.Register(orb);
            _tray.SetHotkeyAvailable(_hotkey.IsRegistered);
        };
        _hotkey.HotkeyPressed += (_, _) => orb.ActivateOrb();

        var configuration = _services?.GetService<IConfiguration>();
        if (configuration is not null)
        {
            void ApplyTopmost() => orb.Topmost = configuration.GetValue("Shell:AlwaysOnTop", true);
            ApplyTopmost();
            _configurationChanges = ChangeToken.OnChange(configuration.GetReloadToken,
                () => orb.Dispatcher.BeginInvoke((Action)ApplyTopmost));
        }

        if (configuration?.GetValue<bool>("Shell:StartMinimised") == true)
            _ = new System.Windows.Interop.WindowInteropHelper(orb).EnsureHandle();
        else
            orb.Show();
        MainWindow = orb;
    }

    private void OnDispatcherUnhandledException(object sender,
        System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        var logger = _services?.GetService<ILogger<App>>();
        if (logger is not null)
            logger.LogError(e.Exception, "[App] Unhandled UI exception");
        else
            Console.WriteLine($"[App] Unhandled UI exception: {e.Exception}");

        e.Handled = true;
        try { (MainWindow?.DataContext as OrbViewModel)?.Dismiss(); }
        catch (Exception ex) { Console.WriteLine($"[App] Could not reset the orb: {ex.Message}"); }
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _configurationChanges?.Dispose();
        _hotkey?.Dispose();
        _voice?.Dispose();
        _tray?.Dispose();
        base.OnExit(e);
    }
}
