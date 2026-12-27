using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.Scheduling;
using Xunit;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Scheduling.Tests;

/// <summary>The real store and timer, on an in-memory database.</summary>
public sealed class ScheduleStoreTimingTests
{
    private sealed class Bus : IEventBus
    {
        public readonly List<ScheduleTriggered> Fired = [];
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Waits for the first reminder, for at most 30 s: well under the timer's 1-minute and
        // 1-hour wake-ups that the tests below guard against. A fixed few seconds failed on
        // GitHub when the whole test machine paused for 10 s, although the reminder fired.
        public async Task WaitForFirstAsync()
        {
            try { await _first.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (TimeoutException) { /* the assertion that follows reports it */ }
        }
        private readonly System.Threading.Channels.Channel<ScheduleTriggered> _occurrences =
            System.Threading.Channels.Channel.CreateUnbounded<ScheduleTriggered>();
        public ValueTask<ScheduleTriggered> NextAsync(CancellationToken ct) => _occurrences.Reader.ReadAsync(ct);

        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase
        {
            if (evt is ScheduleTriggered t) { lock (Fired) Fired.Add(t); _occurrences.Writer.TryWrite(t); _first.TrySetResult(); }
        }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }

    private static ScheduleDefinition Def(string name, DateTimeOffset at) => new()
    {
        DisplayName = "Reminder: " + name, Trigger = new ScheduleTrigger { OneShot = at },
        HandlerReference = "notification:reminder", MisfirePolicy = MisfirePolicy.CatchUpOnce, TimeZoneId = TimeZoneInfo.Local.Id
    };

    // A reminder added while the timer slept until a later one used to wait for that wake-up
    // (up to an hour late).
    [Fact]
    public async Task NewSoonerReminder_FiresOnTime_AndIsRememberedAsLastFired()
    {
        using var db = new JarvisDatabase(":memory:", NullLogger<JarvisDatabase>.Instance);
        await db.InitializeAsync();
        var bus = new Bus();
        using var store = new ScheduleStore(db, bus, NullLogger<ScheduleStore>.Instance);
        await store.InitializeAsync();

        await store.CreateAsync(Def("later", DateTimeOffset.UtcNow.AddHours(1)));
        await Task.Delay(300);   // the timer is now asleep until the 1-hour reminder
        var soon = await store.CreateAsync(Def("soon", DateTimeOffset.UtcNow.AddSeconds(2)));

        await bus.WaitForFirstAsync();

        var fired = Assert.Single(bus.Fired);
        Assert.Equal(soon.ScheduleId, fired.ScheduleId);
        Assert.Equal(soon.ScheduleId, store.LastFired?.ScheduleId);
    }

    // F7: after a restart the timer kept the constructor's 1-minute poll and ignored the
    // schedules loaded by InitializeAsync, so an early reminder fired up to 60 s late.
    [Fact]
    public async Task SavedReminder_DueSoonAfterStartup_FiresOnTime()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jarvis_sched_{Guid.NewGuid():N}.db");
        try
        {
            using var db = new JarvisDatabase(path, NullLogger<JarvisDatabase>.Instance);
            await db.InitializeAsync();
            Guid id;
            using (var before = new ScheduleStore(db, new Bus(), NullLogger<ScheduleStore>.Instance))
            {
                await before.InitializeAsync();
                id = (await before.CreateAsync(Def("soon", DateTimeOffset.UtcNow.AddSeconds(3)))).ScheduleId;
            }

            var bus = new Bus();
            using var after = new ScheduleStore(db, bus, NullLogger<ScheduleStore>.Instance);   // "restart"
            await Task.Delay(500);   // the constructor armed its timer before anything was loaded
            await after.InitializeAsync();

            await bus.WaitForFirstAsync();
            Assert.Equal(id, Assert.Single(bus.Fired).ScheduleId);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task RepeatWithAnEnd_IsSaved_AndHasNoRunAfterIt()
    {
        using var db = new JarvisDatabase(":memory:", NullLogger<JarvisDatabase>.Instance);
        await db.InitializeAsync();
        using var store = new ScheduleStore(db, new Bus(), NullLogger<ScheduleStore>.Instance);
        await store.InitializeAsync();

        var hourlyUntil = DateTimeOffset.UtcNow.AddHours(3);
        var hourly = await store.CreateAsync(Def("hourly", DateTimeOffset.UtcNow) with
        {
            Trigger = new ScheduleTrigger { Recurrence = new RecurrenceRule("0 * * * *"), Until = hourlyUntil }
        });
        var ended = await store.CreateAsync(Def("ended", DateTimeOffset.UtcNow) with
        {
            Trigger = new ScheduleTrigger { Recurrence = new RecurrenceRule("0 0 1 1 *"), Until = DateTimeOffset.UtcNow.AddMinutes(1) }
        });

        Assert.Equal(hourlyUntil, (await store.GetAsync(hourly.ScheduleId))!.Trigger.Until);   // kept in the trigger
        var list = await store.ListAsync();
        Assert.NotNull(list.Single(s => s.Id == hourly.ScheduleId).NextFireTime);
        Assert.Null(list.Single(s => s.Id == ended.ScheduleId).NextFireTime);              // next run is after its end
    }

    [Fact]
    public async Task ModifiedRemindersAtTheSameTimeFireButDisabledAndCancelledOnesDoNot()
    {
        using var db = new JarvisDatabase(":memory:", NullLogger<JarvisDatabase>.Instance);
        await db.InitializeAsync();
        var profile = Directory.CreateTempSubdirectory("jarvis-schedule-fixtures-");
        try
        {
            var bus = new Bus();
            using var store = new ScheduleStore(db, bus, NullLogger<ScheduleStore>.Instance, profile.FullName);
            await store.InitializeAsync();
            var later = DateTimeOffset.UtcNow.AddMinutes(1);
            var first = await store.CreateAsync(Def("old text", later));
            var cancelled = await store.CreateAsync(Def("cancelled", later));
            var disabled = await store.CreateAsync(Def("disabled", later));
            var due = DateTimeOffset.UtcNow.AddSeconds(4);
            var second = await store.CreateAsync(Def("same text", due));
            await store.ModifyAsync(first.ScheduleId, Def("same text", due));
            await store.ModifyAsync(cancelled.ScheduleId, Def("cancelled", due));
            await store.CancelAsync(cancelled.ScheduleId);
            await store.EnableAsync(disabled.ScheduleId, false);
            await store.ModifyAsync(disabled.ScheduleId, Def("disabled", due));

            var listing = await store.ListAsync(includeDisabled: false);
            Assert.Equal(2, listing.Count);
            Assert.All(listing, item => Assert.Equal(due, item.NextFireTime));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var delivered = new[] { await bus.NextAsync(deadline.Token), await bus.NextAsync(deadline.Token) };
            Assert.Equal(new[] { first.ScheduleId, second.ScheduleId }.Order(), delivered.Select(evt => evt.ScheduleId).Order());
            Assert.All(delivered, evt => Assert.Equal("Reminder: same text", evt.DisplayName));

            using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bus.NextAsync(quiet.Token).AsTask());
        }
        finally
        {
            var calendars = profile.GetDirectories("calendars").SingleOrDefault();
            calendars?.Delete();
            profile.Delete();
        }
    }

    [Fact]
    public async Task RestartCatchesUpAnOverdueOccurrenceAndKeepsTheRecurringSchedule()
    {
        using var db = new JarvisDatabase(":memory:", NullLogger<JarvisDatabase>.Instance);
        await db.InitializeAsync();
        var profile = Directory.CreateTempSubdirectory("jarvis-schedule-restart-");
        try
        {
            Guid id;
            var configured = Def("recurring fixture", DateTimeOffset.UtcNow) with
            {
                Trigger = new ScheduleTrigger { Recurrence = new RecurrenceRule("0 * * * *") }
            };
            using (var first = new ScheduleStore(db, new Bus(), NullLogger<ScheduleStore>.Instance, profile.FullName))
            {
                await first.InitializeAsync();
                id = (await first.CreateAsync(configured)).ScheduleId;
            }

            var missed = DateTimeOffset.UtcNow.AddMinutes(-90);
            await db.ExecuteWriteAsync(async connection =>
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "UPDATE schedules SET next_fire_time=@missed WHERE id=@id";
                cmd.Parameters.AddWithValue("@id", id.ToString());
                cmd.Parameters.AddWithValue("@missed", missed.ToString("O"));
                await cmd.ExecuteNonQueryAsync();
            });

            var bus = new Bus();
            using var restart = new ScheduleStore(db, bus, NullLogger<ScheduleStore>.Instance, profile.FullName);
            await restart.InitializeAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var fired = await bus.NextAsync(deadline.Token);
            Assert.Equal(id, fired.ScheduleId);
            Assert.Equal(missed, fired.ScheduledTime);
            Assert.True(fired.IsMisfire);

            using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bus.NextAsync(quiet.Token).AsTask());
            Assert.True(Assert.Single(await restart.ListAsync()).NextFireTime > DateTimeOffset.UtcNow);
        }
        finally
        {
            var calendars = profile.GetDirectories("calendars").SingleOrDefault();
            calendars?.Delete();
            profile.Delete();
        }
    }

    [Fact]
    public async Task FiredEvent_CarriesTheCategory()
    {
        using var db = new JarvisDatabase(":memory:", NullLogger<JarvisDatabase>.Instance);
        await db.InitializeAsync();
        var bus = new Bus();
        using var store = new ScheduleStore(db, bus, NullLogger<ScheduleStore>.Instance);
        await store.InitializeAsync();

        await store.CreateAsync(Def("drink water", DateTimeOffset.UtcNow.AddSeconds(2)) with { Category = "nag" });

        await bus.WaitForFirstAsync();
        Assert.Equal("nag", Assert.Single(bus.Fired).Category);
    }
}
