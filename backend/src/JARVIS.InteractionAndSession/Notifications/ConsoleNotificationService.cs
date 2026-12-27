using Microsoft.Extensions.Logging;

namespace JARVIS.InteractionAndSession.Notifications;

/// <summary>
/// Console-based notification service for headless/console mode.
/// Writes notifications to console with visual separators.
/// </summary>
public sealed class ConsoleNotificationService : IPlatformNotificationService
{
    private readonly ILogger<ConsoleNotificationService> _logger;

    public ConsoleNotificationService(ILogger<ConsoleNotificationService> logger)
    {
        _logger = logger;
    }

    public PlatformMode Mode => PlatformMode.Console;

    public Task<bool> ShowNotificationAsync(string title, string message, int displayDurationSeconds = 8, CancellationToken ct = default)
    {
        try
        {
            var originalColor = Console.ForegroundColor;
            
            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("╔═══════════════════════════════════════════════════════════╗");
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"  {title}");
            Console.ForegroundColor = ConsoleColor.White;
            Console.WriteLine($"  {message}");
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("╚═══════════════════════════════════════════════════════════╝");
            Console.ForegroundColor = originalColor;
            Console.WriteLine();

            _logger.LogInformation("[ConsoleNotificationService] Notification displayed: {Title}", title);
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ConsoleNotificationService] Failed to show console notification");
            return Task.FromResult(false);
        }
    }
}
