namespace JARVIS.Contracts.Interfaces;

/// <summary>Trigger condition that activates a notification rule.</summary>
public enum NotificationTriggerType
{
    Schedule,
    CpuThreshold,
    MemoryThreshold,
    DiskThreshold,
    NetworkDown,
    ProcessStarted,
    ProcessStopped,
    ManualTest
}

/// <summary>Delivery channels (flags) for a notification.</summary>
[Flags]
public enum DeliveryMode
{
    Toast  = 1,
    Tray   = 2,
    Voice  = 4,
    Log    = 8
}

/// <summary>Urgency level of a notification.</summary>
public enum NotificationPriority
{
    Low,
    Normal,
    High,
    Critical
}

/// <summary>Immutable notification rule data transfer record.</summary>
public sealed record NotificationRule(
    string Id,
    string Name,
    NotificationTriggerType TriggerType,
    string? Condition,
    string Message,
    DeliveryMode DeliveryMode,
    NotificationPriority Priority,
    bool IsEnabled,
    int CooldownMinutes,
    DateTimeOffset? LastFiredAt,
    DateTimeOffset CreatedAt);

/// <summary>Persists and retrieves notification rules.</summary>
public interface INotificationRuleStore
{
    /// <summary>Returns all stored notification rules.</summary>
    Task<IReadOnlyList<NotificationRule>> GetAllAsync();

    /// <summary>Inserts or updates a rule.</summary>
    Task SaveAsync(NotificationRule rule);

    /// <summary>Deletes a rule by id.</summary>
    Task DeleteAsync(string id);

    /// <summary>Stamps the last-fired timestamp on a rule.</summary>
    Task UpdateLastFiredAsync(string id, DateTimeOffset firedAt);
}

/// <summary>Notification delivery history record.</summary>
public sealed record NotificationHistoryEntry(
    long Id,
    string NotificationId,
    string RuleId,
    string RuleName,
    string TriggerType,
    string Channel,
    string Status,
    string Message,
    string? Context,
    string? ErrorMessage,
    int RetryCount,
    DateTimeOffset ScheduledAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset CreatedAt);

/// <summary>Stores and retrieves notification delivery history.</summary>
public interface INotificationHistoryStore
{
    /// <summary>Records a notification delivery attempt.</summary>
    Task RecordAsync(NotificationHistoryEntry entry);

    /// <summary>Gets notification history for a rule.</summary>
    Task<IReadOnlyList<NotificationHistoryEntry>> GetByRuleAsync(string ruleId, int limit = 100);

    /// <summary>Gets recent notification history.</summary>
    Task<IReadOnlyList<NotificationHistoryEntry>> GetRecentAsync(int limit = 100);

    /// <summary>Gets failed notifications that can be retried.</summary>
    Task<IReadOnlyList<NotificationHistoryEntry>> GetFailedForRetryAsync(int maxRetries = 3, int limit = 50);

    /// <summary>Updates the status of a notification history entry.</summary>
    Task UpdateStatusAsync(long id, string status, string? errorMessage = null, int? retryCount = null);
}

/// <summary>Dispatches notifications through configured delivery channels.</summary>
public interface INotificationDispatcher
{
    /// <summary>Delivers a notification for the given rule and context string.</summary>
    Task DispatchAsync(NotificationRule rule, string context);

    /// <summary>Forces delivery of a rule regardless of cooldown or DND (for testing).</summary>
    Task TestRuleAsync(string ruleId);

    /// <summary>
    /// Wires the tray balloon-tip delegate post-construction.
    /// Called from App.OnStartup once TrayIconService is available.
    /// </summary>
    void SetBalloonTipDelegate(Action<string, string> showBalloonTip);
}

/// <summary>Controls the Do Not Disturb mode.</summary>
public interface IDoNotDisturbService
{
    /// <summary>Returns true if DND is currently active.</summary>
    Task<bool> IsActiveAsync();

    /// <summary>Enables or disables DND manually.</summary>
    Task SetActiveAsync(bool active);

    /// <summary>Sets the automatic DND window [start, end) in 24-hour hours; equal hours turn the schedule off.</summary>
    Task SetScheduleAsync(int startHour, int endHour);
}
