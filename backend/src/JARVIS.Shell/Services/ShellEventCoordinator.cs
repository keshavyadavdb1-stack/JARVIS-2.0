using System.Windows;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Logging;
using JARVIS.Shell.ViewModels;
using Microsoft.Extensions.Logging;

namespace JARVIS.Shell.Services;

/// <summary>
/// Shell reactive layer — subscribes to event bus facts and updates the orb UI.
///
/// Subscriptions (all coordinator-side; bus is non-blocking fire-and-forget):
///   EVT-12 ScheduleTriggered        → activates orb + shows reminder text
///   EVT-06 ProviderCircuitStateChanged → updates provider status via IShellStatusSink
///   EVT-07 AIFallbackOccurred        → logs fallback transparency
///   EVT-09 CapabilityCompleted       → elevated visibility for Indeterminate
///   EVT-11 / EVT-21 Memory events   → activity sink
///   EVT-14 / EVT-15 Plugin events   → critical status to orb
///   EVT-05 / EVT-16–18 System events → network/config/update status
/// </summary>
public sealed class ShellEventCoordinator : IDisposable
{
    private readonly IEventBus              _bus;
    private readonly IShellStatusSink       _status;
    private readonly IUserActivitySink      _activity;
    private readonly OrbViewModel           _orb;
    private readonly ILogger<ShellEventCoordinator> _logger;
    private readonly List<IDisposable>      _subscriptions = [];

    public ShellEventCoordinator(
        IEventBus bus,
        IShellStatusSink status,
        IUserActivitySink activity,
        OrbViewModel orb,
        ILogger<ShellEventCoordinator> logger)
    {
        _bus      = bus;
        _status   = status;
        _activity = activity;
        _orb      = orb;
        _logger   = logger;
    }

    public void Start()
    {
        _subscriptions.Add(_bus.Subscribe<ScheduleTriggered>(OnScheduleTriggered));
        _subscriptions.Add(_bus.Subscribe<ProviderCircuitStateChanged>(OnCircuitStateChanged));
        _subscriptions.Add(_bus.Subscribe<AIFallbackOccurred>(OnAIFallbackOccurred));
        _subscriptions.Add(_bus.Subscribe<CapabilityCompleted>(OnCapabilityCompleted));
        _subscriptions.Add(_bus.Subscribe<MemoryDeleted>(OnMemoryDeleted));
        _subscriptions.Add(_bus.Subscribe<MemoryCorrected>(OnMemoryCorrected));
        _subscriptions.Add(_bus.Subscribe<PluginFault>(OnPluginFault));
        _subscriptions.Add(_bus.Subscribe<PluginQuarantined>(OnPluginQuarantined));
        _subscriptions.Add(_bus.Subscribe<InternetStatusChanged>(OnInternetStatusChanged));
        _subscriptions.Add(_bus.Subscribe<UpdateActivated>(OnUpdateActivated));
        _subscriptions.Add(_bus.Subscribe<UpdateRolledBack>(OnUpdateRolledBack));
        _subscriptions.Add(_bus.Subscribe<ConfigurationChanged>(OnConfigurationChanged));

        _logger.LogInformation("[ShellEvents] {Count} subscribers active", _subscriptions.Count);
    }

    // ── Reminder fires → activate orb and show reminder text ─────────────────

    private readonly JARVIS.InteractionAndSession.ScheduleOccurrenceFilter _scheduleOccurrences = new();

    private Task OnScheduleTriggered(ScheduleTriggered evt)
    {
        if (!_scheduleOccurrences.TryAccept(evt)) return Task.CompletedTask;
        try
        {
            // The reminder in words ("Sir, it's time to call mom."), the same sentence JARVIS speaks —
            // not the handler name ("notification:reminder").
            var announcement = JARVIS.InteractionAndSession.ReminderAnnouncement.Compose(
                evt.DisplayName ?? "Reminder", evt.ScheduledTime, evt.IsMisfire, evt.Category,
                DateTimeOffset.Now, JARVIS.InteractionAndSession.ScheduleTriggeredSubscriber.VariantFor(evt));
            var text = evt.HandlerReference == "notification:reminder"
                ? announcement.Text
                : evt.DisplayName ?? evt.HandlerReference;   // other schedules (workflows): their name
            var seconds = Math.Clamp(text.Length / 8.0, 12.0, 25.0);

            OnUi(() => _orb.ShowNotice($"⏰ {text}", TimeSpan.FromSeconds(seconds)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[ShellEvents] ScheduleTriggered handler failed");
        }
        return Task.CompletedTask;
    }

    // ── Provider circuit ──────────────────────────────────────────────────────

    private Task OnCircuitStateChanged(ProviderCircuitStateChanged evt)
    {
        try
        {
            var (sev, msg) = evt.NewState switch
            {
                "Open"     => (StatusSeverity.Warning, $"AI '{evt.ProviderId}': offline — using fallback"),
                "HalfOpen" => (StatusSeverity.Info,    $"AI '{evt.ProviderId}': recovering…"),
                _          => (StatusSeverity.Info,    $"AI '{evt.ProviderId}': online")
            };
            _status.PublishStatus(new ShellStatus { Category = StatusCategory.AIProvider, Severity = sev, Summary = msg });
        }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] CircuitState failed"); }
        return Task.CompletedTask;
    }

    private Task OnAIFallbackOccurred(AIFallbackOccurred evt)
    {
        try
        {
            _status.PublishStatus(new ShellStatus
            {
                Category = StatusCategory.AIProvider,
                Severity = StatusSeverity.Info,
                Summary  = $"AI: {evt.PreferredProvider} → {evt.FallbackProvider}"
            });
        }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] AIFallback failed"); }
        return Task.CompletedTask;
    }

    // ── Indeterminate → orb shows warning ────────────────────────────────────

    private Task OnCapabilityCompleted(CapabilityCompleted evt)
    {
        if (!evt.IsIndeterminate) return Task.CompletedTask;
        try
        {
            _status.PublishStatus(new ShellStatus
            {
                Category = StatusCategory.General,
                Severity = StatusSeverity.Warning,
                Summary  = $"'{evt.CapabilityId}' outcome unknown — review before retrying"
            });
        }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] CapabilityCompleted failed"); }
        return Task.CompletedTask;
    }

    private Task OnMemoryDeleted(MemoryDeleted evt)
    {
        try { _activity.RecordActivity(new UserActivityEntry { Message = $"Memory deleted ({evt.DeletedRecordIds.Count} records)", CorrelationId = evt.CorrelationId, Timestamp = DateTimeOffset.UtcNow }); }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] MemoryDeleted failed"); }
        return Task.CompletedTask;
    }

    private Task OnMemoryCorrected(MemoryCorrected evt)
    {
        try { _activity.RecordActivity(new UserActivityEntry { Message = $"Memory corrected ({evt.NewValueSummary})", CorrelationId = evt.CorrelationId, Timestamp = DateTimeOffset.UtcNow }); }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] MemoryCorrected failed"); }
        return Task.CompletedTask;
    }

    private Task OnPluginFault(PluginFault evt)
    {
        try { _status.PublishStatus(new ShellStatus { Category = StatusCategory.PluginHealth, Severity = StatusSeverity.Warning, Summary = $"Plugin '{evt.PluginId}' fault ({evt.FaultType})" }); }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] PluginFault failed"); }
        return Task.CompletedTask;
    }

    private Task OnPluginQuarantined(PluginQuarantined evt)
    {
        try { _status.PublishStatus(new ShellStatus { Category = StatusCategory.PluginHealth, Severity = StatusSeverity.Critical, Summary = $"Plugin '{evt.PluginId}' quarantined" }); }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] PluginQuarantined failed"); }
        return Task.CompletedTask;
    }

    private Task OnInternetStatusChanged(InternetStatusChanged evt)
    {
        try { _status.PublishStatus(new ShellStatus { Category = StatusCategory.NetworkState, Severity = evt.NewTier == "offline" ? StatusSeverity.Warning : StatusSeverity.Info, Summary = $"Network: {evt.NewTier}" }); }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] InternetStatus failed"); }
        return Task.CompletedTask;
    }

    private Task OnUpdateActivated(UpdateActivated evt)
    {
        try { _status.PublishStatus(new ShellStatus { Category = StatusCategory.UpdateAvailable, Severity = StatusSeverity.Info, Summary = $"Updated: {evt.PriorVersion} → {evt.NewVersion}" }); }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] UpdateActivated failed"); }
        return Task.CompletedTask;
    }

    private Task OnUpdateRolledBack(UpdateRolledBack evt)
    {
        try { _status.PublishStatus(new ShellStatus { Category = StatusCategory.UpdateAvailable, Severity = StatusSeverity.Warning, Summary = $"Rollback: {evt.Channel}" }); }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] UpdateRolledBack failed"); }
        return Task.CompletedTask;
    }

    private Task OnConfigurationChanged(ConfigurationChanged evt)
    {
        try { _activity.RecordActivity(new UserActivityEntry { Message = $"Config changed: {string.Join(", ", evt.ChangedKeys)}", CorrelationId = evt.CorrelationId, Timestamp = DateTimeOffset.UtcNow }); }
        catch (Exception ex) { _logger.LogWarning(ex, "[ShellEvents] ConfigChanged failed"); }
        return Task.CompletedTask;
    }

    private static void OnUi(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null) return;
        if (d.CheckAccess()) action(); else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        foreach (var s in _subscriptions) s.Dispose();
        _subscriptions.Clear();
    }
}
