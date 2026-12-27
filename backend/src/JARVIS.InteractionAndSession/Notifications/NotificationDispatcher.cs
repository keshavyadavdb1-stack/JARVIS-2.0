using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using System.Runtime.Versioning;

namespace JARVIS.InteractionAndSession.Notifications;

/// <summary>
/// Subscribes to <see cref="SystemConditionEvent"/> and <see cref="ScheduleTriggered"/> events.
/// Evaluates matching enabled rules, respects cooldown and DND.
/// Delivers through Toast (WPF overlay), Tray (balloon), Voice, and Log channels.
/// Tracks delivery history with retry support.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NotificationDispatcher : INotificationDispatcher, IDisposable
{
    private readonly INotificationRuleStore _store;
    private readonly INotificationHistoryStore _history;
    private readonly IDoNotDisturbService _dnd;
    private readonly IEventBus _eventBus;
    private readonly IJarvisLogger _jarvisLogger;
    private readonly ITextToSpeech? _tts;
    private readonly ILogger<NotificationDispatcher> _logger;
    private readonly ScheduleTriggeredSubscriber? _reminderDelivery;
    private readonly ScheduleOccurrenceFilter _occurrences = new();

    /// <summary>Tray balloon delivery — injected as a delegate to avoid Shell dependency.</summary>
    private Action<string, string>? _showBalloonTip;

    /// <summary>Longest a spoken notification may run (F38: it used CancellationToken.None).</summary>
    internal TimeSpan VoiceDeliveryTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private IDisposable? _conditionSub;
    private IDisposable? _scheduleSub;

    public NotificationDispatcher(
        INotificationRuleStore store,
        INotificationHistoryStore history,
        IDoNotDisturbService dnd,
        IEventBus eventBus,
        IJarvisLogger jarvisLogger,
        ILogger<NotificationDispatcher> logger,
        ITextToSpeech? tts = null,
        Action<string, string>? showBalloonTip = null,
        ScheduleTriggeredSubscriber? reminderDelivery = null)
    {
        _store    = store;
        _history  = history;
        _dnd      = dnd;
        _eventBus = eventBus;
        _jarvisLogger = jarvisLogger;
        _tts      = tts;
        _logger   = logger;
        _showBalloonTip = showBalloonTip;
        _reminderDelivery = reminderDelivery;
    }

    /// <summary>Subscribes to event bus topics.</summary>
    public void Start()
    {
        if (_conditionSub is not null) return;
        _conditionSub = _eventBus.Subscribe<SystemConditionEvent>(OnSystemConditionAsync);
        _scheduleSub  = _eventBus.Subscribe<ScheduleTriggered>(OnScheduleTriggeredAsync);
        _logger.LogInformation(
            "[NotificationDispatcher] Started — subscribed to SystemConditionEvent and ScheduleTriggered");
    }

    /// <summary>
    /// Wires the tray balloon-tip delegate post-construction (called from App.OnStartup
    /// once TrayIconService is available). B1 fix: ensures Tray delivery is never a no-op.
    /// </summary>
    public void SetBalloonTipDelegate(Action<string, string> showBalloonTip)
    {
        _showBalloonTip = showBalloonTip;
        _logger.LogInformation("[NotificationDispatcher] Tray balloon-tip delegate wired.");
    }

    private async Task OnSystemConditionAsync(SystemConditionEvent evt)
    {
        var rules = await _store.GetAllAsync();
        foreach (var rule in rules.Where(r => r.IsEnabled &&
                                              r.TriggerType.ToString() == evt.ConditionType))
            await DispatchAsync(rule, evt.Message);
    }

    private async Task OnScheduleTriggeredAsync(ScheduleTriggered evt)
    {
        if (!_occurrences.TryAccept(evt)) return;
        var rules = await _store.GetAllAsync();
        foreach (var rule in rules.Where(r => r.IsEnabled &&
                                              r.TriggerType == NotificationTriggerType.Schedule))
            await DispatchAsync(rule, evt.DisplayName ?? evt.HandlerReference,
                _reminderDelivery?.OwnsReminderSpeech(evt) == true);
    }

    /// <inheritdoc/>
    public Task DispatchAsync(NotificationRule rule, string context) => DispatchAsync(rule, context, false);

    private async Task DispatchAsync(NotificationRule rule, string context, bool builtInReminderSpeech)
    {
        var correlationId = CorrelationId.New().ToString();
        var scheduledAt = DateTimeOffset.UtcNow;

        // Cooldown check
        if (rule.LastFiredAt.HasValue)
        {
            var elapsed = scheduledAt - rule.LastFiredAt.Value;
            if (elapsed.TotalMinutes < rule.CooldownMinutes)
            {
                _logger.LogDebug(
                    "[NotificationDispatcher] Rule '{Name}' skipped — cooldown active " +
                    "({Elapsed:F1} min elapsed, {Cooldown} min required)",
                    rule.Name, elapsed.TotalMinutes, rule.CooldownMinutes);

                await RecordHistoryAsync(new NotificationHistoryEntry(
                    0, correlationId, rule.Id, rule.Name, rule.TriggerType.ToString(),
                    "All", "Suppressed", rule.Message, context,
                    "Cooldown active", 0, scheduledAt, null, scheduledAt));
                return;
            }
        }

        bool dndActive  = await _dnd.IsActiveAsync();
        bool isCritical = rule.Priority == NotificationPriority.Critical;

        _logger.LogInformation(
            "[NotificationDispatcher] Dispatching rule '{Name}' priority={Priority} dnd={Dnd}",
            rule.Name, rule.Priority, dndActive);

        bool suppressToastVoice = dndActive && !isCritical;

        // Track delivery for each channel
        var channels = new List<string>();
        if (rule.DeliveryMode.HasFlag(DeliveryMode.Log)) channels.Add("Log");
        // A11 (AUD-007 remainder): when the built-in reminder owns this occurrence it already
        // delivers speech, the platform toast and the orb notice, so rule Tray/Toast channels
        // would duplicate the same event. Voice keeps the identical suppression below.
        bool trayOwnedByReminder = false;
        bool toastOwnedByReminder = false;
        if (!suppressToastVoice && rule.DeliveryMode.HasFlag(DeliveryMode.Tray))
        {
            trayOwnedByReminder = builtInReminderSpeech;
            if (trayOwnedByReminder)
                await RecordHistoryAsync(new NotificationHistoryEntry(
                    0, correlationId, rule.Id, rule.Name, rule.TriggerType.ToString(), "Tray", "Suppressed",
                    rule.Message, context, "The built-in reminder already owns delivery", 0, scheduledAt, null, scheduledAt));
            else
                channels.Add("Tray");
        }
        if (!suppressToastVoice && rule.DeliveryMode.HasFlag(DeliveryMode.Toast))
        {
            toastOwnedByReminder = builtInReminderSpeech;
            if (toastOwnedByReminder)
                await RecordHistoryAsync(new NotificationHistoryEntry(
                    0, correlationId, rule.Id, rule.Name, rule.TriggerType.ToString(), "Toast", "Suppressed",
                    rule.Message, context, "The built-in reminder already owns delivery", 0, scheduledAt, null, scheduledAt));
            else
                channels.Add("Toast");
        }
        var voiceOwnedByReminder = !suppressToastVoice && rule.DeliveryMode.HasFlag(DeliveryMode.Voice) &&
            _tts is not null && builtInReminderSpeech;
        if (voiceOwnedByReminder)
        {
            await RecordHistoryAsync(new NotificationHistoryEntry(
                0, correlationId, rule.Id, rule.Name, rule.TriggerType.ToString(), "Voice", "Suppressed",
                rule.Message, context, "The built-in reminder already owns speech", 0, scheduledAt, null, scheduledAt));
        }
        else if (!suppressToastVoice && rule.DeliveryMode.HasFlag(DeliveryMode.Voice) && _tts is not null)
        {
            channels.Add("Voice");
        }

        foreach (var channel in channels)
        {
            await DeliverChannelAsync(channel, rule, context, correlationId, scheduledAt);
        }

        // Always log to history even if suppressed
        if (channels.Count == 0 && !voiceOwnedByReminder && !trayOwnedByReminder && !toastOwnedByReminder)
        {
            await RecordHistoryAsync(new NotificationHistoryEntry(
                0, correlationId, rule.Id, rule.Name, rule.TriggerType.ToString(),
                "All", "Suppressed", rule.Message, context,
                dndActive ? "DND active" : "No channels configured", 0, scheduledAt, null, scheduledAt));
        }

        await _store.UpdateLastFiredAsync(rule.Id, scheduledAt);
    }

    private async Task DeliverChannelAsync(string channel, NotificationRule rule, string context,
        string correlationId, DateTimeOffset scheduledAt)
    {
        var historyEntry = new NotificationHistoryEntry(
            0, correlationId, rule.Id, rule.Name, rule.TriggerType.ToString(),
            channel, "Pending", rule.Message, context, null, 0, scheduledAt, null, scheduledAt);

        try
        {
            bool success = false;
            string? error = null;

            switch (channel)
            {
                case "Log":
                    _jarvisLogger.LogDiagnostic($"[NOTIFICATION] {rule.Name}: {rule.Message} (context: {context})");
                    success = true;
                    break;

                case "Tray":
                    ShowTray(rule.Name, rule.Message);
                    success = true;
                    break;

                case "Toast":
                    ShowToast(rule.Name, rule.Message);
                    success = true;
                    break;

                case "Voice":
                    if (_tts is not null)
                    {
                        // Limit the speaking, not the wait behind another reply (F27).
                        await _tts.SpeakAsync(rule.Message, null, VoiceDeliveryTimeout);
                        success = true;
                    }
                    else
                    {
                        error = "TTS not available";
                    }
                    break;
            }

            historyEntry = historyEntry with
            {
                Status = success ? "Delivered" : "Failed",
                ErrorMessage = error,
                DeliveredAt = success ? DateTimeOffset.UtcNow : null
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[NotificationDispatcher] {Channel} delivery failed for rule '{Name}'", channel, rule.Name);
            historyEntry = historyEntry with
            {
                Status = "Failed",
                ErrorMessage = ex.Message
            };
        }

        await _history.RecordAsync(historyEntry);
    }

    /// <inheritdoc/>
    public async Task TestRuleAsync(string ruleId)
    {
        var rules = await _store.GetAllAsync();
        var rule  = rules.FirstOrDefault(r => r.Id == ruleId)
            ?? throw new InvalidOperationException($"Rule '{ruleId}' not found");

        // Bypass cooldown and DND for test delivery
        _logger.LogInformation(
            "[NotificationDispatcher] Test delivery for rule '{Name}'", rule.Name);
        _jarvisLogger.LogDiagnostic($"[TEST NOTIFICATION] {rule.Name}: {rule.Message}");
        ShowTray(rule.Name, rule.Message);
        ShowToast(rule.Name, rule.Message);

        // Record test delivery
        var correlationId = CorrelationId.New().ToString();
        var scheduledAt = DateTimeOffset.UtcNow;
        foreach (var channel in new[] { "Tray", "Toast", "Log" })
        {
            await _history.RecordAsync(new NotificationHistoryEntry(
                0, correlationId, rule.Id, rule.Name, rule.TriggerType.ToString(),
                channel, "Delivered", rule.Message, "Test", null, 0, scheduledAt, scheduledAt, scheduledAt));
        }
    }

    private void ShowTray(string title, string message)
    {
        try
        {
            if (_showBalloonTip is not null)
                _showBalloonTip(title, message);
            else
                _logger.LogDebug("[NotificationDispatcher] Tray balloon: {Title} — {Message}",
                    title, message);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "ShowTray failed"); }
    }

    private void ShowToast(string title, string message)
    {
        try
        {
            if (System.Windows.Application.Current is not null)
            {
                System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        var toast = new ToastOverlayWindow(title, message);
                        toast.Show();
                        var timer = new System.Windows.Threading.DispatcherTimer
                        {
                            Interval = TimeSpan.FromSeconds(5)
                        };
                        timer.Tick += (_, _) => { timer.Stop(); toast.Close(); };
                        timer.Start();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Toast overlay window failed");
                    }
                });
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "ShowToast dispatch failed"); }
    }

    public void Dispose()
    {
        _conditionSub?.Dispose();
        _scheduleSub?.Dispose();
    }

    private async Task RecordHistoryAsync(NotificationHistoryEntry entry)
    {
        try
        {
            await _history.RecordAsync(entry);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[NotificationDispatcher] Failed to record notification history");
        }
    }
}