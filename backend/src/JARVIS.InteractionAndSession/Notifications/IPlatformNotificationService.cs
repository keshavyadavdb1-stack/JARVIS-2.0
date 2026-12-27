namespace JARVIS.InteractionAndSession.Notifications;

/// <summary>
/// Platform-agnostic notification service interface.
/// Implementations handle platform-specific notification delivery (WPF, console, service).
/// </summary>
public interface IPlatformNotificationService
{
    /// <summary>
    /// Shows a notification to the user.
    /// Returns true if displayed successfully, false if platform doesn't support notifications.
    /// </summary>
    Task<bool> ShowNotificationAsync(string title, string message, int displayDurationSeconds = 8, CancellationToken ct = default);

    /// <summary>
    /// Gets the current platform mode.
    /// </summary>
    PlatformMode Mode { get; }
}

/// <summary>
/// Platform execution modes for JARVIS.
/// </summary>
public enum PlatformMode
{
    /// <summary>WPF desktop application with UI.</summary>
    Desktop,
    
    /// <summary>Console application (no UI).</summary>
    Console,
    
    /// <summary>Windows Service (background, no UI).</summary>
    Service,
    
    /// <summary>Headless mode (Docker, testing, etc.).</summary>
    Headless
}
