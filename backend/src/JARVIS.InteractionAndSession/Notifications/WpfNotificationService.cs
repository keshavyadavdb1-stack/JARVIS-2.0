using System.Windows;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace JARVIS.InteractionAndSession.Notifications;

/// <summary>
/// WPF-based notification service using toast overlays.
/// Only active when WPF Application.Current is available.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WpfNotificationService : IPlatformNotificationService
{
    private readonly ILogger<WpfNotificationService> _logger;

    public WpfNotificationService(ILogger<WpfNotificationService> logger)
    {
        _logger = logger;
    }

    public PlatformMode Mode => PlatformMode.Desktop;

    public async Task<bool> ShowNotificationAsync(string title, string message, int displayDurationSeconds = 8, CancellationToken ct = default)
    {
        if (Application.Current is null)
        {
            _logger.LogWarning("[WpfNotificationService] Application.Current is null, cannot show toast");
            return false;
        }

        var tcs = new TaskCompletionSource<bool>();

        try
        {
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var toast = new ToastOverlayWindow(title, message);
                    toast.Show();

                    var timer = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromSeconds(displayDurationSeconds)
                    };
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        toast.Close();
                        tcs.TrySetResult(true);
                    };
                    timer.Start();

                    _logger.LogDebug("[WpfNotificationService] Toast displayed: {Title}", title);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[WpfNotificationService] Failed to show toast");
                    tcs.TrySetResult(false);
                }
            });

            // Don't wait for toast to close, return immediately
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[WpfNotificationService] Dispatcher invocation failed");
            return false;
        }
    }
}
