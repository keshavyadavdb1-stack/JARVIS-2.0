using JARVIS.Contracts.Events;
using JARVIS.InteractionAndSession;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.Infrastructure.EventBus;
using JARVIS.InteractionAndSession.Notifications;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using IEventBus = JARVIS.Contracts.Events.IEventBus;

namespace JARVIS.Notifications.Tests;

// ── Stubs ─────────────────────────────────────────────────────────────────────

file sealed class NoOpJarvisLogger : IJarvisLogger
{
    private readonly Action? _onDiagnostic;
    public NoOpJarvisLogger(Action? onDiagnostic = null) => _onDiagnostic = onDiagnostic;
    public void LogDiagnostic(string message, CorrelationId? correlationId = null, object? data = null)
        => _onDiagnostic?.Invoke();
    public void LogUserActivity(string message, CorrelationId correlationId, object? data = null) { }
    public void LogAudit(AuditEntry entry) { }
}

file sealed class AlwaysActiveDnd : IDoNotDisturbService
{
    public Task<bool> IsActiveAsync()              => Task.FromResult(true);
    public Task SetActiveAsync(bool active)        => Task.CompletedTask;
    public Task SetScheduleAsync(int s, int e)     => Task.CompletedTask;
}

file sealed class AlwaysInactiveDnd : IDoNotDisturbService
{
    public Task<bool> IsActiveAsync()              => Task.FromResult(false);
    public Task SetActiveAsync(bool active)        => Task.CompletedTask;
    public Task SetScheduleAsync(int s, int e)     => Task.CompletedTask;
}

file sealed class CapturingTts : ITextToSpeech
{
    private readonly Action _onSpeak;
    public CapturingTts(Action onSpeak) => _onSpeak = onSpeak;
    public Task SpeakAsync(string text, VoicePersona? persona, CancellationToken ct)
    {
        _onSpeak();
        return Task.CompletedTask;
    }
    public Task CancelSpeechAsync(CancellationToken ct) => Task.CompletedTask;
}

file sealed class HangingTts : ITextToSpeech
{
    public bool SawCancellation { get; private set; }
    public async Task SpeakAsync(string text, VoicePersona? persona, CancellationToken ct)
    {
        try { await Task.Delay(Timeout.Infinite, ct); }
        catch (OperationCanceledException) { SawCancellation = true; throw; }
    }
    public Task CancelSpeechAsync(CancellationToken ct) => Task.CompletedTask;
}

file sealed class MockNotificationHistoryStore : INotificationHistoryStore
{
    private readonly List<NotificationHistoryEntry> _entries = new();
    public Task RecordAsync(NotificationHistoryEntry entry)
    {
        _entries.Add(entry);
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<NotificationHistoryEntry>> GetByRuleAsync(string ruleId, int limit = 100)
        => Task.FromResult<IReadOnlyList<NotificationHistoryEntry>>(_entries.Where(e => e.RuleId == ruleId).Take(limit).ToList());
    public Task<IReadOnlyList<NotificationHistoryEntry>> GetRecentAsync(int limit = 100)
        => Task.FromResult<IReadOnlyList<NotificationHistoryEntry>>(_entries.TakeLast(limit).ToList());
    public Task<IReadOnlyList<NotificationHistoryEntry>> GetFailedForRetryAsync(int maxRetries = 3, int limit = 50)
        => Task.FromResult<IReadOnlyList<NotificationHistoryEntry>>(_entries.Where(e => (e.Status == "Failed" || e.Status == "Retrying") && e.RetryCount < maxRetries).Take(limit).ToList());
    public Task UpdateStatusAsync(long id, string status, string? errorMessage = null, int? retryCount = null)
        => Task.CompletedTask;
}

// ── Test DB helper ────────────────────────────────────────────────────────────

file sealed class TempDb : IDisposable
{
    private readonly string _path;
    public JarvisDatabase Db { get; }

    public TempDb()
    {
        // Use a unique temp file so each test has a completely isolated SQLite DB.
        _path = Path.Combine(Path.GetTempPath(),
            $"jarvis_test_{Guid.NewGuid():N}.db");
        Db = new JarvisDatabase(_path, NullLogger<JarvisDatabase>.Instance);
        Db.InitializeAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Db.Dispose();
        try { File.Delete(_path); } catch { /* best-effort cleanup */ }
        try { File.Delete(_path + "-wal");  } catch { /* ignore */ }
        try { File.Delete(_path + "-shm");  } catch { /* ignore */ }
    }
}

// ── Tests ─────────────────────────────────────────────────────────────────────

public sealed class NotificationRuleDefaultValuesTests
{
    [Fact]
    public void NotificationRule_DefaultValues_AreCorrect()
    {
        var rule = new NotificationRule(
            Guid.NewGuid().ToString(),
            "Test Rule",
            NotificationTriggerType.CpuThreshold,
            "cpu > 90",
            "CPU is high",
            DeliveryMode.Toast | DeliveryMode.Log,
            NotificationPriority.Normal,
            true,
            5,
            null,
            DateTimeOffset.UtcNow);

        Assert.Equal(NotificationTriggerType.CpuThreshold, rule.TriggerType);
        Assert.Equal(NotificationPriority.Normal, rule.Priority);
        Assert.Equal(5, rule.CooldownMinutes);
        Assert.True(rule.IsEnabled);
        Assert.Null(rule.LastFiredAt);
        Assert.True(rule.DeliveryMode.HasFlag(DeliveryMode.Toast));
        Assert.True(rule.DeliveryMode.HasFlag(DeliveryMode.Log));
    }
}

public sealed class NotificationRuleStoreTests
{
    [Fact]
    public async Task NotificationRuleStore_SaveAndRetrieve_RoundTrip()
    {
        using var tempDb = new TempDb();
        var store = new NotificationRuleStore(tempDb.Db, NullLogger<NotificationRuleStore>.Instance);
        var rule  = new NotificationRule(
            Guid.NewGuid().ToString(), "Disk Alert",
            NotificationTriggerType.DiskThreshold, "disk < 5",
            "Disk is low", DeliveryMode.Tray, NotificationPriority.Critical,
            true, 60, null, DateTimeOffset.UtcNow);

        await store.SaveAsync(rule);
        var all = await store.GetAllAsync();

        Assert.Single(all);
        var retrieved = all[0];
        Assert.Equal(rule.Id,          retrieved.Id);
        Assert.Equal(rule.Name,        retrieved.Name);
        Assert.Equal(rule.TriggerType, retrieved.TriggerType);
        Assert.Equal(rule.Priority,    retrieved.Priority);
        Assert.Equal(rule.Message,     retrieved.Message);
    }
}

public sealed class NotificationDispatcherCooldownTests
{
    [Fact]
    public async Task NotificationDispatcher_RespectsCooldown_DoesNotFireTwice()
    {
        using var tempDb  = new TempDb();
        var store     = new NotificationRuleStore(tempDb.Db, NullLogger<NotificationRuleStore>.Instance);
        var bus       = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        var dnd       = new AlwaysInactiveDnd();
        var history   = new MockNotificationHistoryStore();
        int callCount = 0;

        var rule = new NotificationRule(
            Guid.NewGuid().ToString(), "CPU",
            NotificationTriggerType.CpuThreshold, null,
            "CPU high", DeliveryMode.Log, NotificationPriority.Normal,
            true, 60, null, DateTimeOffset.UtcNow);
        await store.SaveAsync(rule);

        var jarvisLogger = new NoOpJarvisLogger(() => callCount++);
        var dispatcher   = new NotificationDispatcher(
            store, history, dnd, bus, jarvisLogger,
            NullLogger<NotificationDispatcher>.Instance);

        // First dispatch should fire
        await dispatcher.DispatchAsync(rule, "test");
        Assert.Equal(1, callCount);

        // Reload rule (LastFiredAt is now set in DB)
        var updated = (await store.GetAllAsync())[0];

        // Second dispatch within cooldown should be skipped
        await dispatcher.DispatchAsync(updated, "test");
        Assert.Equal(1, callCount); // still 1 — cooldown blocked it
    }
}

public sealed class NotificationDispatcherDndTests
{
    [Fact]
    public async Task NotificationDispatcher_DndActive_SuppressesToastAndVoice()
    {
        using var tempDb = new TempDb();
        var store = new NotificationRuleStore(tempDb.Db, NullLogger<NotificationRuleStore>.Instance);
        var bus  = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        var dnd  = new AlwaysActiveDnd();
        var history = new MockNotificationHistoryStore();

        bool trayFired = false;  // showBalloonTip delegate — tracks Tray channel
        bool ttsSpoken = false;
        int  logCount  = 0;

        // B3 fix: use Tray | Voice | Log so the showBalloonTip delegate is the
        // meaningful channel under test (not Toast which uses WPF dispatcher).
        var rule = new NotificationRule(
            Guid.NewGuid().ToString(), "Net Down",
            NotificationTriggerType.NetworkDown, null,
            "Network lost",
            DeliveryMode.Tray | DeliveryMode.Voice | DeliveryMode.Log,
            NotificationPriority.Normal, // non-critical — should be suppressed by DND
            true, 0, null, DateTimeOffset.UtcNow);
        await store.SaveAsync(rule);

        var tts          = new CapturingTts(() => ttsSpoken = true);
        var jarvisLogger = new NoOpJarvisLogger(() => logCount++);
        var dispatcher   = new NotificationDispatcher(
            store, history, dnd, bus, jarvisLogger,
            NullLogger<NotificationDispatcher>.Instance,
            tts,
            (_, _) => trayFired = true);

        await dispatcher.DispatchAsync(rule, "test");

        Assert.False(trayFired,  "Tray should be suppressed by DND");
        Assert.False(ttsSpoken,  "Voice should be suppressed by DND");
        Assert.Equal(1, logCount); // Log channel is never suppressed
    }

    [Fact]
    public async Task NotificationDispatcher_CriticalPriority_BypassesDnd()
    {
        using var tempDb = new TempDb();
        var store = new NotificationRuleStore(tempDb.Db, NullLogger<NotificationRuleStore>.Instance);
        var bus   = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        var dnd   = new AlwaysActiveDnd(); // DND is active
        var history = new MockNotificationHistoryStore();

        bool trayCalled = false;

        var rule = new NotificationRule(
            Guid.NewGuid().ToString(), "Critical Alert",
            NotificationTriggerType.DiskThreshold, null,
            "Disk critically low",
            DeliveryMode.Tray | DeliveryMode.Log,   // Tray so _showBalloonTip delegate fires
            NotificationPriority.Critical, // Critical bypasses DND
            true, 0, null, DateTimeOffset.UtcNow);
        await store.SaveAsync(rule);

        var jarvisLogger = new NoOpJarvisLogger();
        var dispatcher   = new NotificationDispatcher(
            store, history, dnd, bus, jarvisLogger,
            NullLogger<NotificationDispatcher>.Instance,
            null,
            (_, _) => trayCalled = true);

        await dispatcher.DispatchAsync(rule, "test");

        Assert.True(trayCalled, "Critical notifications must bypass DND");
    }
}

public sealed class NotificationDispatcherVoiceTimeoutTests
{
    [Fact]
    public async Task VoiceDelivery_ThatNeverFinishes_IsCancelledAndRecordedAsFailed()
    {
        using var tempDb = new TempDb();
        var store   = new NotificationRuleStore(tempDb.Db, NullLogger<NotificationRuleStore>.Instance);
        var bus     = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        var history = new MockNotificationHistoryStore();
        var tts     = new HangingTts();
        var rule = new NotificationRule(
            Guid.NewGuid().ToString(), "Speak", NotificationTriggerType.NetworkDown, null,
            "Network lost", DeliveryMode.Voice, NotificationPriority.Normal,
            true, 0, null, DateTimeOffset.UtcNow);
        await store.SaveAsync(rule);

        var dispatcher = new NotificationDispatcher(
            store, history, new AlwaysInactiveDnd(), bus, new NoOpJarvisLogger(),
            NullLogger<NotificationDispatcher>.Instance, tts)
        {
            VoiceDeliveryTimeout = TimeSpan.FromMilliseconds(200)
        };

        await dispatcher.DispatchAsync(rule, "test").WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(tts.SawCancellation, "the speech call must receive a token that fires at the limit");
        var recent = await history.GetRecentAsync();
        Assert.Contains(recent, e => e.RuleId == rule.Id && e.Status == "Failed");
        Assert.DoesNotContain(recent, e => e.RuleId == rule.Id && e.Status == "Delivered");
    }
}

public sealed class SystemConditionMonitorTests
{
    /// <summary>
    /// B2 fix: Expose CheckCpu via a testable subclass so we can invoke it directly
    /// without waiting for the 30-second timer.
    /// </summary>
    private sealed class TestableSystemConditionMonitor : SystemConditionMonitor
    {
        public TestableSystemConditionMonitor(IEventBus bus, ILogger<SystemConditionMonitor> logger)
            : base(bus, logger) { }

        /// <summary>Calls CheckCpu with an injected value, bypassing PerformanceCounter.</summary>
        public void SimulateCpuReading(double cpuPercent) => PublishCpuEvent(cpuPercent);
    }

    [Fact]
    public async Task SystemConditionMonitor_CpuThreshold_PublishesEvent()
    {
        var bus = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        var published = new TaskCompletionSource<SystemConditionEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        bus.Subscribe<SystemConditionEvent>(evt =>
        {
            published.TrySetResult(evt);
            return Task.CompletedTask;
        });

        var monitor = new TestableSystemConditionMonitor(
            bus, NullLogger<SystemConditionMonitor>.Instance);

        // Simulate a CPU reading above the 90% threshold
        monitor.SimulateCpuReading(95.0);

        var received = await published.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("CpuThreshold",  received.ConditionType);
        Assert.True(received.CurrentValue >= 90.0,
            $"Expected CurrentValue >= 90 but got {received.CurrentValue}");
    }

    [Fact]
    public async Task SystemConditionEvent_RoundTrips_ThroughEventBus()
    {
        var bus = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        SystemConditionEvent? received = null;
        bus.Subscribe<SystemConditionEvent>(evt =>
        {
            received = evt;
            return Task.CompletedTask;
        });

        var evt2 = new SystemConditionEvent
        {
            ConditionType  = "CpuThreshold",
            CurrentValue   = 95.0,
            ThresholdValue = 90.0,
            Message        = "CPU is at 95%"
        };
        bus.Publish(evt2);
        await Task.Delay(150);

        Assert.NotNull(received);
        Assert.Equal("CpuThreshold", received!.ConditionType);
        Assert.Equal(95.0, received.CurrentValue);
    }
}

public sealed class DoNotDisturbServiceTests
{
    [Fact]
    public async Task DoNotDisturbService_ManualOnOff_WorksCorrectly()
    {
        using var tempDb = new TempDb();
        var svc = new DoNotDisturbService(tempDb.Db, NullLogger<DoNotDisturbService>.Instance);

        // Manual DND on
        await svc.SetActiveAsync(true);
        Assert.True(await svc.IsActiveAsync());

        // Manual DND off
        await svc.SetActiveAsync(false);

        // Without a scheduled window covering current hour, should be inactive
        // Set a window that definitely covers current hour
        int currentHour = DateTime.Now.Hour;
        int startHour   = currentHour == 0 ? 23 : currentHour - 1;
        int endHour     = (currentHour + 2) % 24;
        await svc.SetScheduleAsync(startHour, endHour);

        bool active = await svc.IsActiveAsync();
        Assert.True(active, "DND should be active within the scheduled window");
    }

    // ── F38 ──

    [Fact]
    public void EqualStartAndEnd_MeansNoSchedule_AtEveryHour()
    {
        for (var hour = 0; hour < 24; hour++)
            Assert.False(DoNotDisturbService.IsInScheduledWindow(hour, 5, 5));
    }

    [Theory]
    [InlineData(23, 22, 7, true)]   // crosses midnight
    [InlineData(3, 22, 7, true)]
    [InlineData(7, 22, 7, false)]   // end is exclusive
    [InlineData(12, 22, 7, false)]
    [InlineData(10, 9, 17, true)]   // same-day window
    [InlineData(17, 9, 17, false)]
    public void ScheduledWindow_Boundaries(int hour, int start, int end, bool expected) =>
        Assert.Equal(expected, DoNotDisturbService.IsInScheduledWindow(hour, start, end));

    [Fact]
    public async Task FreshDatabase_HasNoHiddenNightlySchedule()
    {
        using var tempDb = new TempDb();
        var svc = new DoNotDisturbService(tempDb.Db, NullLogger<DoNotDisturbService>.Instance)
        {
            CurrentHour = () => 23   // inside the old 22:00–07:00 default
        };

        Assert.False(await svc.IsActiveAsync());
    }

    [Fact]
    public async Task UserSetSchedule_StillApplies_AfterMigration()
    {
        using var tempDb = new TempDb();
        var svc = new DoNotDisturbService(tempDb.Db, NullLogger<DoNotDisturbService>.Instance)
        {
            CurrentHour = () => 23
        };

        await svc.SetScheduleAsync(22, 7);

        Assert.True(await svc.IsActiveAsync());
    }
}
public sealed class ScheduleOccurrenceDeliveryTests
{
    [Fact]
    public async Task ScheduleRule_YieldsVoiceAndVisualChannelsToTheBuiltInReminder()
    {
        using var db = new TempDb();
        var store = new NotificationRuleStore(db.Db, NullLogger<NotificationRuleStore>.Instance);
        var history = new MockNotificationHistoryStore();
        var eventBus = new FixtureBus();
        var spoken = 0;
        using var signal = new SemaphoreSlim(0);
        var tts = new CapturingTts(() => { Interlocked.Increment(ref spoken); signal.Release(); });
        using var subscriber = new ScheduleTriggeredSubscriber(eventBus, null!, null!,
            NullLogger<ScheduleTriggeredSubscriber>.Instance, tts);
        var tray = 0;
        using var dispatcher = new NotificationDispatcher(store, history, new AlwaysInactiveDnd(), eventBus,
            new NoOpJarvisLogger(), NullLogger<NotificationDispatcher>.Instance, tts,
            (_, _) => tray++, subscriber);
        await store.SaveAsync(new NotificationRule("fixture", "Fixture", NotificationTriggerType.Schedule, null,
            "Synthetic rule", DeliveryMode.Voice | DeliveryMode.Tray, NotificationPriority.Normal,
            true, 0, null, DateTimeOffset.UtcNow));
        subscriber.Start();
        dispatcher.Start();
        var due = DateTimeOffset.UtcNow;
        var reminder = new ScheduleTriggered
        {
            CorrelationId = CorrelationId.New(), ScheduleId = Guid.NewGuid(), ScheduledTime = due,
            ActualFireTime = due, IsMisfire = false, HandlerReference = "notification:reminder",
            DisplayName = "Reminder: synthetic text"
        };

        await eventBus.DeliverAsync(reminder);
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, Volatile.Read(ref spoken));
        Assert.Equal(0, tray);
        var recent = await history.GetRecentAsync();
        Assert.Contains(recent, entry => entry.Channel == "Voice" && entry.Status == "Suppressed");
        Assert.Contains(recent, entry => entry.Channel == "Tray" && entry.Status == "Suppressed");

        await eventBus.DeliverAsync(reminder with { CorrelationId = CorrelationId.New() });
        Assert.Equal(1, Volatile.Read(ref spoken));
        Assert.Equal(0, tray);
    }

    [Fact]
    public async Task RepublishedOccurrenceSpeaksOnlyOnce()
    {
        var bus = new FixtureBus();
        using var signal = new SemaphoreSlim(0);
        using var subscriber = new ScheduleTriggeredSubscriber(bus, null!, null!,
            NullLogger<ScheduleTriggeredSubscriber>.Instance, new CapturingTts(() => signal.Release()));
        subscriber.Start();

        var due = DateTimeOffset.UtcNow;
        var occurrence = new ScheduleTriggered
        {
            CorrelationId = CorrelationId.New(), ScheduleId = Guid.NewGuid(), ScheduledTime = due,
            ActualFireTime = due, IsMisfire = false, HandlerReference = "notification:reminder",
            DisplayName = "Reminder: synthetic text"
        };
        await bus.DeliverAsync(occurrence);
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        await bus.DeliverAsync(occurrence with { CorrelationId = CorrelationId.New() });
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(400)));
        await bus.DeliverAsync(occurrence with { ScheduleId = Guid.NewGuid() });
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        await bus.DeliverAsync(occurrence with { ScheduledTime = due.AddMinutes(1) });
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // AUD-007 remainder (A11): a user Schedule rule must not duplicate the visual delivery
    // of a built-in reminder occurrence the subscriber already owns.
    [Fact]
    public async Task BuiltInReminder_WithScheduleRule_DoesNotDuplicateTheVisualDelivery()
    {
        using var db = new TempDb();
        var store = new NotificationRuleStore(db.Db, NullLogger<NotificationRuleStore>.Instance);
        var history = new MockNotificationHistoryStore();
        var eventBus = new FixtureBus();
        var spoken = 0;
        var toasts = 0;
        using var signal = new SemaphoreSlim(0);
        var platform = new CountingPlatformNotifications(() =>
        {
            Interlocked.Increment(ref toasts);
            signal.Release();
        });
        using var subscriber = new ScheduleTriggeredSubscriber(eventBus, null!, null!,
            NullLogger<ScheduleTriggeredSubscriber>.Instance,
            new CapturingTts(() => { Interlocked.Increment(ref spoken); signal.Release(); }), platform);
        var tray = 0;
        using var dispatcher = new NotificationDispatcher(store, history, new AlwaysInactiveDnd(), eventBus,
            new NoOpJarvisLogger(), NullLogger<NotificationDispatcher>.Instance, null,
            (_, _) => tray++, subscriber);
        await store.SaveAsync(new NotificationRule("fixture", "Fixture", NotificationTriggerType.Schedule, null,
            "Synthetic rule", DeliveryMode.Toast | DeliveryMode.Tray, NotificationPriority.Normal,
            true, 0, null, DateTimeOffset.UtcNow));
        subscriber.Start();
        dispatcher.Start();
        var due = DateTimeOffset.UtcNow;
        var reminder = new ScheduleTriggered
        {
            CorrelationId = CorrelationId.New(), ScheduleId = Guid.NewGuid(), ScheduledTime = due,
            ActualFireTime = due, IsMisfire = false, HandlerReference = "notification:reminder",
            DisplayName = "Reminder: synthetic text"
        };

        await eventBus.DeliverAsync(reminder);
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));

        // The subscriber owns the occurrence: its platform toast fires once and the rule's
        // Tray/Toast channels are suppressed instead of duplicating the same event.
        Assert.Equal(1, Volatile.Read(ref spoken));
        Assert.Equal(1, Volatile.Read(ref toasts));
        Assert.Equal(0, tray);
        var recent = await history.GetRecentAsync();
        Assert.Contains(recent, e => e.Channel == "Tray" && e.Status == "Suppressed");
        Assert.Contains(recent, e => e.Channel == "Toast" && e.Status == "Suppressed");
        Assert.DoesNotContain(recent, e => e.Channel == "Tray" && e.Status == "Delivered");
    }

    [Fact]
    public async Task ScheduleRule_ChannelsRunWhenTheBuiltInReminderDoesNotOwnDelivery()
    {
        using var db = new TempDb();
        var store = new NotificationRuleStore(db.Db, NullLogger<NotificationRuleStore>.Instance);
        var history = new MockNotificationHistoryStore();
        var eventBus = new FixtureBus();
        var toasts = 0;
        using var signal = new SemaphoreSlim(0);
        var platform = new CountingPlatformNotifications(() =>
        {
            Interlocked.Increment(ref toasts);
            signal.Release();
        });
        // No TTS on the subscriber → the built-in reminder does not own this occurrence.
        using var subscriber = new ScheduleTriggeredSubscriber(eventBus, null!, null!,
            NullLogger<ScheduleTriggeredSubscriber>.Instance, null, platform);
        var tray = 0;
        var spoken = 0;
        var tts = new CapturingTts(() => Interlocked.Increment(ref spoken));
        using var dispatcher = new NotificationDispatcher(store, history, new AlwaysInactiveDnd(), eventBus,
            new NoOpJarvisLogger(), NullLogger<NotificationDispatcher>.Instance, tts,
            (_, _) => tray++, subscriber);
        await store.SaveAsync(new NotificationRule("fixture", "Fixture", NotificationTriggerType.Schedule, null,
            "Synthetic rule", DeliveryMode.Voice | DeliveryMode.Toast | DeliveryMode.Tray, NotificationPriority.Normal,
            true, 0, null, DateTimeOffset.UtcNow));
        subscriber.Start();
        dispatcher.Start();
        var due = DateTimeOffset.UtcNow;
        var reminder = new ScheduleTriggered
        {
            CorrelationId = CorrelationId.New(), ScheduleId = Guid.NewGuid(), ScheduledTime = due,
            ActualFireTime = due, IsMisfire = false, HandlerReference = "notification:reminder",
            DisplayName = "Reminder: synthetic text"
        };

        await eventBus.DeliverAsync(reminder);
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)));

        // Rule channels all deliver for an occurrence the reminder pipeline does not own.
        Assert.Equal(1, tray);
        Assert.Equal(1, Volatile.Read(ref spoken));
        var recent = await history.GetRecentAsync();
        Assert.Contains(recent, e => e.Channel == "Tray" && e.Status == "Delivered");
        Assert.Contains(recent, e => e.Channel == "Toast" && e.Status == "Delivered");
        Assert.Contains(recent, e => e.Channel == "Voice" && e.Status == "Delivered");
    }

    private sealed class CountingPlatformNotifications : IPlatformNotificationService
    {
        private readonly Action _onShow;
        public CountingPlatformNotifications(Action onShow) => _onShow = onShow;
        public Task<bool> ShowNotificationAsync(string title, string message, int displayDurationSeconds = 8, CancellationToken ct = default)
        {
            _onShow();
            return Task.FromResult(true);
        }
        public PlatformMode Mode => PlatformMode.Headless;
    }

    private sealed class FixtureBus : IEventBus
    {
        private readonly List<Func<ScheduleTriggered, Task>> _handlers = new();
        public Task DeliverAsync(ScheduleTriggered occurrence) => Task.WhenAll(_handlers.Select(handler => handler(occurrence)));
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase
        {
            if (evt is ScheduleTriggered occurrence) _ = DeliverAsync(occurrence);
        }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase
        {
            if (handler is Func<ScheduleTriggered, Task> schedule) _handlers.Add(schedule);
            return new Subscription();
        }
        private sealed class Subscription : IDisposable { public void Dispose() { } }
    }
}
