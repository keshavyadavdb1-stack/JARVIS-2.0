using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.InteractionAndSession.Notifications;
using Microsoft.Extensions.Logging;

namespace JARVIS.InteractionAndSession;

/// <summary>
/// EXEC-001: Subscriber for EVT-12 ScheduleTriggered events.
/// Bridges scheduled events → notification delivery pipeline.
/// 
/// When a schedule fires, this delivers the reminder via TTS and platform notification
/// in parallel with timeout handling to prevent blocking the event bus.
/// 
/// Architecture compliance: ADR-029 (scheduler publishes events, never calls capabilities directly).
///
/// Do-not-disturb deliberately does NOT apply here: a reminder is something the user explicitly
/// scheduled for that moment (like a phone alarm). DND governs NotificationDispatcher's rule-based
/// notifications (system conditions), not the user's own reminders.
/// </summary>
public sealed class ScheduleTriggeredSubscriber : IDisposable
{
    internal static readonly TimeSpan ReminderSpeakingLimit = TimeSpan.FromSeconds(25);

    private readonly IEventBus _eventBus;
    private readonly ISessionManager _sessionManager;
    private readonly ITurnLifecycle _turnLifecycle;
    private readonly ILogger<ScheduleTriggeredSubscriber> _logger;
    private readonly ITextToSpeech? _tts;
    private readonly IPlatformNotificationService? _notificationService;
    private IDisposable? _subscription;
    private readonly ScheduleOccurrenceFilter _occurrences = new();

    internal bool OwnsReminderSpeech(ScheduleTriggered evt) =>
        _subscription is not null && _tts is not null &&
        string.Equals(evt.HandlerReference, "notification:reminder", StringComparison.OrdinalIgnoreCase);

    public ScheduleTriggeredSubscriber(
        IEventBus eventBus,
        ISessionManager sessionManager,
        ITurnLifecycle turnLifecycle,
        ILogger<ScheduleTriggeredSubscriber> logger,
        ITextToSpeech? tts = null,
        IPlatformNotificationService? notificationService = null)
    {
        _eventBus = eventBus;
        _sessionManager = sessionManager;
        _turnLifecycle = turnLifecycle;
        _logger = logger;
        _tts = tts;
        _notificationService = notificationService;
    }

    public void Start()
    {
        if (_subscription is not null) return;
        _subscription = _eventBus.Subscribe<ScheduleTriggered>(OnScheduleTriggered);
        _logger.LogInformation("[ScheduleSubscriber] Started — subscribed to EVT-12 ScheduleTriggered");
    }

    private Task OnScheduleTriggered(ScheduleTriggered evt)
    {
        if (!_occurrences.TryAccept(evt)) return Task.CompletedTask;

        // Fire-and-forget: we don't block the event bus
        _ = Task.Run(async () =>
        {
            try
            {
                _logger.LogInformation(
                    "[ScheduleSubscriber] Received EVT-12 for schedule {ScheduleId} handler='{Handler}' misfire={Misfire}",
                    evt.ScheduleId, evt.HandlerReference, evt.IsMisfire);

                // Said to a person: "Sir, it's time to call mom." (same text as the orb shows)
                var announcement = ReminderAnnouncement.Compose(
                    evt.DisplayName ?? evt.HandlerReference, evt.ScheduledTime, evt.IsMisfire, evt.Category,
                    DateTimeOffset.Now, VariantFor(evt));

                // Execute TTS and notification in parallel with timeouts
                var ttsTask = Task.Run(async () =>
                {
                    if (_tts is not null)
                    {
                        try
                        {
                            // Long enough for a full sentence: a short cap cut speech off mid-sentence.
                            // F27: the limit covers speaking, not waiting behind a reply that is
                            // still being spoken (that wait dropped the reminder's announcement).
                            var started = DateTimeOffset.UtcNow;
                            _logger.LogInformation("[ScheduleSubscriber] Speaking reminder {Delay:F0} ms after it fired",
                                (started - evt.ActualFireTime).TotalMilliseconds);
                            await _tts.SpeakAsync(announcement.Text, null, ReminderSpeakingLimit);
                            _logger.LogInformation("[ScheduleSubscriber] Spoke reminder in {Ms:F0} ms",
                                (DateTimeOffset.UtcNow - started).TotalMilliseconds);
                        }
                        catch (OperationCanceledException)
                        {
                            _logger.LogWarning("[ScheduleSubscriber] TTS timed out after 25 seconds");
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "[ScheduleSubscriber] TTS failed for reminder");
                        }
                    }
                });

                var notificationTask = Task.Run(async () =>
                {
                    if (_notificationService is not null)
                    {
                        try
                        {
                            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                            var success = await _notificationService.ShowNotificationAsync(
                                announcement.Title,
                                announcement.Text,
                                displayDurationSeconds: 15,
                                cts.Token);
                            
                            if (success)
                            {
                                _logger.LogDebug("[ScheduleSubscriber] Notification displayed for reminder");
                            }
                            else
                            {
                                _logger.LogWarning("[ScheduleSubscriber] Platform notification not available, logged to console");
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            _logger.LogWarning("[ScheduleSubscriber] Notification display timed out after 2 seconds");
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "[ScheduleSubscriber] Notification display failed");
                        }
                    }
                });

                // Wait for both tasks to complete with overall timeout
                await Task.WhenAll(ttsTask, notificationTask).WaitAsync(TimeSpan.FromSeconds(30));
                
                _logger.LogInformation("[ScheduleSubscriber] Reminder delivery attempts finished for {ScheduleId}", evt.ScheduleId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "[ScheduleSubscriber] Failed to execute scheduled turn for {ScheduleId}",
                    evt.ScheduleId);
            }
        });

        return Task.CompletedTask;
    }

    /// <summary>Same phrasing choice for the voice and the orb (both see the same event).</summary>
    public static int VariantFor(ScheduleTriggered evt) =>
        (int)(evt.ActualFireTime.ToUnixTimeSeconds() / 60 % 3);

    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
        _logger.LogInformation("[ScheduleSubscriber] Disposed");
    }
}
