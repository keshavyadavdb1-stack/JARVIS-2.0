using System.Text.Json;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>Reminder handlers against an in-memory scheduler (no database, nothing fires).</summary>
public sealed class ReminderHandlerTests
{
    private sealed class MemoryScheduler : IScheduleManagement, IRecentScheduleFires
    {
        public readonly Dictionary<Guid, (ScheduleDefinition Def, bool Enabled, DateTimeOffset Created)> Items = [];
        public ScheduleFire? LastFired { get; set; }

        private static DateTimeOffset? Next(ScheduleDefinition d) =>
            d.Trigger.OneShot is { } o ? (o > DateTimeOffset.UtcNow ? o : o)
            : d.Trigger.Recurrence is { } r ? JARVIS.Scheduling.CronExpression.Parse(r.CronExpression, d.TimeZoneId).GetNextOccurrence(DateTimeOffset.UtcNow)
            : null;

        public Guid Add(string name, ScheduleTrigger trigger, bool enabled = true)
        {
            var id = Guid.NewGuid();
            Items[id] = (Def(name, trigger), enabled, DateTimeOffset.UtcNow.AddSeconds(Items.Count));
            return id;
        }

        public static ScheduleDefinition Def(string name, ScheduleTrigger trigger) => new()
        {
            DisplayName = "Reminder: " + name, Trigger = trigger, HandlerReference = "notification:reminder",
            MisfirePolicy = MisfirePolicy.CatchUpOnce, TimeZoneId = TimeZoneInfo.Local.Id
        };

        public Task<ScheduleCreationResult> CreateAsync(ScheduleDefinition definition, CancellationToken ct = default)
        {
            var id = Guid.NewGuid();
            Items[id] = (definition, true, DateTimeOffset.UtcNow);
            return Task.FromResult(new ScheduleCreationResult { ScheduleId = id, NextFireTime = Next(definition) ?? DateTimeOffset.MaxValue });
        }
        public Task<bool> ModifyAsync(Guid id, ScheduleDefinition d, CancellationToken ct = default)
        {
            Items[id] = (d, Items[id].Enabled, Items[id].Created);
            return Task.FromResult(true);
        }
        public Task<bool> CancelAsync(Guid id, CancellationToken ct = default)
        {
            Items[id] = (Items[id].Def, false, Items[id].Created);
            return Task.FromResult(true);
        }
        public Task<bool> EnableAsync(Guid id, bool enabled, CancellationToken ct = default)
        {
            Items[id] = (Items[id].Def, enabled, Items[id].Created);
            return Task.FromResult(true);
        }
        public Task<ScheduleDefinition?> GetAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Items.TryGetValue(id, out var i) && i.Enabled ? i.Def : null);
        public Task<ScheduleDefinition?> GetAsync(Guid id, bool includeDisabled, CancellationToken ct = default) =>
            Task.FromResult(Items.TryGetValue(id, out var i) && (includeDisabled || i.Enabled) ? i.Def : null);
        public Task<IReadOnlyList<ScheduleInfo>> ListAsync(string? handlerReference = null, bool includeDisabled = false, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ScheduleInfo>>(Items
                .Where(kv => includeDisabled || kv.Value.Enabled)
                .Select(kv => new ScheduleInfo(kv.Key, kv.Value.Def.DisplayName, kv.Value.Def.Trigger, kv.Value.Def.HandlerReference,
                    kv.Value.Def.MisfirePolicy, kv.Value.Def.TimeZoneId, kv.Value.Enabled, Next(kv.Value.Def), kv.Value.Created, null, false))
                .ToList());
    }

    private static string Message(CapabilityResult r) =>
        r.Outcome == CapabilityResultOutcome.Success
            ? JsonDocument.Parse(JsonSerializer.Serialize(r.OutputPayload!)).RootElement.GetProperty("message").GetString()!
            : r.FailureMessage!;

    private static ScheduleTrigger In(TimeSpan t) => new() { OneShot = DateTimeOffset.UtcNow + t };
    private static ScheduleTrigger Cron(string c) => new() { Recurrence = new RecurrenceRule(c) };

    // ── Create ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Create_WithoutTime_Asks_AndSetsNothing()
    {
        var s = new MemoryScheduler();
        var h = new CreateReminderHandler(s, NullLogger<CreateReminderHandler>.Instance);
        var r = await h.ExecuteAsync(new CreateReminderArgs { Message = "buy milk", Clarify = "When should I remind you about \"buy milk\"?" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, r.Outcome);
        Assert.Equal("When should I remind you about \"buy milk\"?", r.FailureMessage);
        Assert.Empty(s.Items);
    }

    [Fact]
    public async Task Create_Repeating_SaysWhenInWords()
    {
        var s = new MemoryScheduler();
        var h = new CreateReminderHandler(s, NullLogger<CreateReminderHandler>.Instance);
        var r = await h.ExecuteAsync(new CreateReminderArgs { Message = "drink water", Recurrence = "0 8 * * *" }, default);

        Assert.StartsWith("Done, sir. I'll remind you to drink water every day at 8:00 AM. The first one is ", Message(r));
        Assert.Equal("0 8 * * *", s.Items.Values.Single().Def.Trigger.Recurrence!.CronExpression);
    }

    [Fact]
    public async Task Create_OneOff_SaysClockTime()
    {
        var s = new MemoryScheduler();
        var h = new CreateReminderHandler(s, NullLogger<CreateReminderHandler>.Instance);
        var at = DateTimeOffset.Now.AddMinutes(20);
        var r = await h.ExecuteAsync(new CreateReminderArgs { Message = "call mom", FireAtUtc = at.ToString("O") }, default);

        Assert.StartsWith("Sure, sir. I'll remind you to call mom ", Message(r));
        Assert.Contains(at.ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture), Message(r));
        Assert.EndsWith("That's in 20 minutes.", Message(r));
    }

    // ── Snooze ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Snooze_Repeating_KeepsItsSchedule()
    {
        var s = new MemoryScheduler();
        var daily = s.Add("drink water", Cron("0 8 * * *"));
        s.LastFired = new ScheduleFire(daily, "Reminder: drink water", "notification:reminder", DateTimeOffset.UtcNow.AddMinutes(-1));
        var h = new SnoozeReminderHandler(s, NullLogger<SnoozeReminderHandler>.Instance, s);

        var r = await h.ExecuteAsync(new SnoozeReminderArgs { SnoozeMinutes = 5 }, default);

        Assert.Equal(CapabilityResultOutcome.Success, r.Outcome);
        Assert.Equal("0 8 * * *", s.Items[daily].Def.Trigger.Recurrence!.CronExpression);   // still daily
        var copy = s.Items.Single(kv => kv.Key != daily).Value.Def;
        Assert.Equal("Reminder: drink water", copy.DisplayName);
        Assert.InRange((copy.Trigger.OneShot!.Value - DateTimeOffset.UtcNow).TotalMinutes, 4.5, 5.5);
        Assert.StartsWith("Sure, sir. I'll remind you to drink water again in 5 minutes, at ", Message(r));
    }

    [Fact]
    public async Task Snooze_Bare_IsTheReminderThatJustWentOff()
    {
        var s = new MemoryScheduler();
        var fired = s.Add("call mom", In(TimeSpan.FromMinutes(-1)), enabled: false);   // one-off, already fired
        s.Add("pay rent", In(TimeSpan.FromHours(5)));
        s.LastFired = new ScheduleFire(fired, "Reminder: call mom", "notification:reminder", DateTimeOffset.UtcNow.AddSeconds(-30));
        var h = new SnoozeReminderHandler(s, NullLogger<SnoozeReminderHandler>.Instance, s);

        var r = await h.ExecuteAsync(new SnoozeReminderArgs { SnoozeMinutes = 10 }, default);

        Assert.Equal(CapabilityResultOutcome.Success, r.Outcome);
        Assert.True(s.Items[fired].Enabled);
        Assert.InRange((s.Items[fired].Def.Trigger.OneShot!.Value - DateTimeOffset.UtcNow).TotalMinutes, 9.5, 10.5);
    }

    [Fact]
    public async Task Snooze_NothingWentOff_SaysSo()
    {
        var s = new MemoryScheduler();
        var h = new SnoozeReminderHandler(s, NullLogger<SnoozeReminderHandler>.Instance, s);
        var r = await h.ExecuteAsync(new SnoozeReminderArgs(), default);
        Assert.Equal("No reminder has gone off recently, sir, so there's nothing to snooze.", r.FailureMessage);
    }

    // ── Cancel ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CancelAll_CancelsEveryActiveReminder()
    {
        var s = new MemoryScheduler();
        s.Add("a", In(TimeSpan.FromHours(1)));
        s.Add("b", Cron("0 8 * * *"));
        var h = new CancelScheduleHandler(s, NullLogger<CancelScheduleHandler>.Instance);

        var r = await h.ExecuteAsync(new CancelScheduleArgs { ScheduleId = "all" }, default);

        Assert.Equal("Done, sir. I've cancelled all 2 of your reminders.", Message(r));
        Assert.All(s.Items.Values, i => Assert.False(i.Enabled));
    }

    [Fact]
    public async Task CancelAllTimers_LeavesOtherReminders()
    {
        var s = new MemoryScheduler();
        var timer = s.Add("Your 5-minute timer is up", In(TimeSpan.FromMinutes(5)));
        var other = s.Add("call mom", In(TimeSpan.FromHours(1)));
        var h = new CancelScheduleHandler(s, NullLogger<CancelScheduleHandler>.Instance);

        var r = await h.ExecuteAsync(new CancelScheduleArgs { ScheduleId = "all timers" }, default);

        Assert.Equal("Done, sir. I've cancelled your only timer.", Message(r));
        Assert.False(s.Items[timer].Enabled);
        Assert.True(s.Items[other].Enabled);
    }

    [Fact]
    public async Task CancelAlarms_LeavesOtherReminders()
    {
        var s = new MemoryScheduler();
        var alarm = s.Add("Alarm", In(TimeSpan.FromHours(1)));
        var other = s.Add("call mom", In(TimeSpan.FromHours(1)));
        var h = new CancelScheduleHandler(s, NullLogger<CancelScheduleHandler>.Instance);

        await h.ExecuteAsync(new CancelScheduleArgs { ScheduleId = "all alarms" }, default);

        Assert.False(s.Items[alarm].Enabled);
        Assert.True(s.Items[other].Enabled);
    }

    [Fact]
    public async Task Cancel_ByName_SaysWhich()
    {
        var s = new MemoryScheduler();
        s.Add("go to the gym", In(TimeSpan.FromHours(1)));
        s.Add("call mom", In(TimeSpan.FromHours(1)));
        var h = new CancelScheduleHandler(s, NullLogger<CancelScheduleHandler>.Instance);

        var r = await h.ExecuteAsync(new CancelScheduleArgs { ScheduleId = "gym" }, default);

        Assert.Equal("Done, sir. I've cancelled your reminder to go to the gym.", Message(r));
    }

    [Fact]
    public async Task Cancel_ByClockTime()
    {
        var s = new MemoryScheduler();
        var at = DateTimeOffset.Now.Date.AddDays(1).AddHours(17);
        var five = s.Add("call mom", new ScheduleTrigger { OneShot = new DateTimeOffset(at) });
        s.Add("pay rent", new ScheduleTrigger { OneShot = new DateTimeOffset(at.AddHours(2)) });
        var h = new CancelScheduleHandler(s, NullLogger<CancelScheduleHandler>.Instance);

        await h.ExecuteAsync(new CancelScheduleArgs { ScheduleId = "5 pm" }, default);

        Assert.False(s.Items[five].Enabled);
        Assert.Equal(1, s.Items.Values.Count(i => i.Enabled));
    }

    // ── Modify ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Postpone_AddsToItsTime()
    {
        var s = new MemoryScheduler();
        var at = DateTimeOffset.UtcNow.AddHours(1);
        var id = s.Add("meeting", new ScheduleTrigger { OneShot = at });
        var h = new ModifyReminderHandler(s, NullLogger<ModifyReminderHandler>.Instance);

        var r = await h.ExecuteAsync(new ModifyReminderArgs { ScheduleId = "meeting", PostponeMinutes = 30 }, default);

        Assert.Equal(CapabilityResultOutcome.Success, r.Outcome);
        Assert.Equal(at.AddMinutes(30), s.Items[id].Def.Trigger.OneShot);
        Assert.StartsWith("Done, sir. Your reminder about meeting is now ", Message(r));
    }

    [Fact]
    public async Task MoveRepeating_KeepsRepeating()
    {
        var s = new MemoryScheduler();
        var id = s.Add("drink water", Cron("0 8 * * 1-5"));
        var h = new ModifyReminderHandler(s, NullLogger<ModifyReminderHandler>.Instance);
        var nineAm = new DateTimeOffset(DateTime.Today.AddDays(1).AddHours(9));

        var r = await h.ExecuteAsync(new ModifyReminderArgs { ScheduleId = "water", FireAtUtc = nineAm.ToString("O") }, default);

        Assert.Equal("0 9 * * 1-5", s.Items[id].Def.Trigger.Recurrence!.CronExpression);
        Assert.Equal("Done, sir. Your reminder to drink water is now every weekday at 9:00 AM.", Message(r));
    }

    [Fact]
    public async Task PauseThenResume()
    {
        var s = new MemoryScheduler();
        var id = s.Add("drink water", Cron("0 8 * * *"));
        var h = new ModifyReminderHandler(s, NullLogger<ModifyReminderHandler>.Instance);

        var paused = await h.ExecuteAsync(new ModifyReminderArgs { ScheduleId = "water", Enabled = false }, default);
        Assert.False(s.Items[id].Enabled);
        Assert.StartsWith("Okay, sir. I've paused your reminder to drink water.", Message(paused));

        var resumed = await h.ExecuteAsync(new ModifyReminderArgs { ScheduleId = "water", Enabled = true }, default);
        Assert.True(s.Items[id].Enabled);
        Assert.Equal("Okay, sir. Your reminder to drink water is back on: every day at 8:00 AM.", Message(resumed));
    }

    [Fact]
    public async Task Resume_IgnoresAFinishedOneOffWithTheSameName()
    {
        var s = new MemoryScheduler();
        s.Add("to drink water", In(TimeSpan.FromDays(-2)), enabled: false);   // went off two days ago
        var paused = s.Add("drink water", Cron("0 8 * * 1-5"), enabled: false);
        var h = new ModifyReminderHandler(s, NullLogger<ModifyReminderHandler>.Instance);

        var r = await h.ExecuteAsync(new ModifyReminderArgs { ScheduleId = "drink water", Enabled = true }, default);

        Assert.Equal(CapabilityResultOutcome.Success, r.Outcome);
        Assert.True(s.Items[paused].Enabled);
    }

    [Fact]
    public async Task Rename()
    {
        var s = new MemoryScheduler();
        var id = s.Add("gym", In(TimeSpan.FromHours(3)));
        var h = new ModifyReminderHandler(s, NullLogger<ModifyReminderHandler>.Instance);

        var r = await h.ExecuteAsync(new ModifyReminderArgs { ScheduleId = "gym", Message = "yoga class" }, default);

        Assert.Equal("Reminder: yoga class", s.Items[id].Def.DisplayName);
        Assert.StartsWith("Done, sir. It now says \"yoga class\", still ", Message(r));
    }

    // ── List ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task List_Next_And_Tomorrow()
    {
        var s = new MemoryScheduler();
        var now = DateTimeOffset.Now;
        var midnight = new DateTimeOffset(now.Date.AddDays(1));
        var tomorrow9 = new DateTimeOffset(midnight.Date.AddHours(9));
        var today = now.AddTicks((midnight - now).Ticks / 2);
        s.Add("pay rent", new ScheduleTrigger { OneShot = tomorrow9 });
        s.Add("call mom", new ScheduleTrigger { OneShot = today });
        var h = new ListRemindersHandler(s, NullLogger<ListRemindersHandler>.Instance);

        var next = await h.ExecuteAsync(new ListRemindersArgs { Next = true }, default);
        Assert.StartsWith("Your next one, sir, is a reminder to call mom ", Message(next));

        var tomorrow = await h.ExecuteAsync(new ListRemindersArgs { Day = "tomorrow" }, default);
        Assert.Equal("Here's what you have tomorrow, sir:\n• Pay rent, tomorrow at 9:00 AM", Message(tomorrow));
    }

    [Fact]
    public async Task List_Tomorrow_IncludesADailyReminderWhoseNextRunIsToday()
    {
        var s = new MemoryScheduler();
        s.Add("drink water", Cron("59 23 * * *"));   // next run: today 23:59
        var h = new ListRemindersHandler(s, NullLogger<ListRemindersHandler>.Instance);

        var r = await h.ExecuteAsync(new ListRemindersArgs { Day = "tomorrow" }, default);

        Assert.Equal("Here's what you have tomorrow, sir:\n• Drink water, every day at 11:59 PM (next tomorrow at 11:59 PM)", Message(r));
    }

    // ── Ends, nagging, duplicates, dismissing ────────────────────────────────

    private static ScheduleTrigger TriggerOf(MemoryScheduler s, Guid id) => s.Items[id].Def.Trigger;

    [Fact]
    public async Task Create_RepeatUntil_StoresTheEnd()
    {
        var s = new MemoryScheduler();
        var h = new CreateReminderHandler(s, NullLogger<CreateReminderHandler>.Instance);
        var until = DateTimeOffset.Now.Date.AddDays(3).AddHours(23).AddMinutes(59);
        var r = await h.ExecuteAsync(new CreateReminderArgs { Message = "take the antibiotics", Recurrence = "0 9 * * *", Until = new DateTimeOffset(until).ToString("O") }, default);

        Assert.Equal(CapabilityResultOutcome.Success, r.Outcome);
        Assert.Equal(new DateTimeOffset(until), s.Items.Values.Single().Def.Trigger.Until);
        Assert.Contains("every day at 9:00 AM until ", Message(r));
    }

    [Fact]
    public async Task Create_ThreeTimes_EndsAfterTheThirdOne()
    {
        var s = new MemoryScheduler();
        var h = new CreateReminderHandler(s, NullLogger<CreateReminderHandler>.Instance);
        await h.ExecuteAsync(new CreateReminderArgs { Message = "check the rice", Recurrence = "*/10 * * * *", Times = 3 }, default);

        var until = s.Items.Values.Single().Def.Trigger.Until!.Value;
        Assert.InRange((until - DateTimeOffset.UtcNow).TotalMinutes, 20, 30.1);   // 3rd run is 20-30 minutes away
    }

    [Fact]
    public async Task Create_EndingBeforeTheFirstOne_Fails()
    {
        var s = new MemoryScheduler();
        var h = new CreateReminderHandler(s, NullLogger<CreateReminderHandler>.Instance);
        var r = await h.ExecuteAsync(new CreateReminderArgs
        {
            Message = "new year", Recurrence = "0 0 1 1 *", Until = DateTimeOffset.UtcNow.AddHours(1).ToString("O")
        }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, r.Outcome);
        Assert.Empty(s.Items);
    }

    [Fact]
    public async Task Create_Nag_RepeatsUntilDone_AndStopsWithinTwoHours()
    {
        var s = new MemoryScheduler();
        var h = new CreateReminderHandler(s, NullLogger<CreateReminderHandler>.Instance);
        var r = await h.ExecuteAsync(new CreateReminderArgs { Message = "drink water", Recurrence = "*/5 * * * *", Nag = true }, default);

        var def = s.Items.Values.Single().Def;
        Assert.Equal(CreateReminderHandler.NagCategory, def.Category);
        Assert.InRange((def.Trigger.Until!.Value - DateTimeOffset.UtcNow).TotalMinutes, 119, 121);
        Assert.Contains("until you say \"done\"", Message(r));
    }

    [Fact]
    public async Task Create_SameReminderTwice_IsNotAddedAgain()
    {
        var s = new MemoryScheduler();
        var at = DateTimeOffset.UtcNow.AddHours(2);
        s.Add("call mom", new ScheduleTrigger { OneShot = at });
        var h = new CreateReminderHandler(s, NullLogger<CreateReminderHandler>.Instance);

        var r = await h.ExecuteAsync(new CreateReminderArgs { Message = "Call mom", FireAtUtc = at.ToString("O") }, default);

        Assert.Single(s.Items);
        Assert.StartsWith("You already have that one, sir: a reminder to call mom ", Message(r));
    }

    [Fact]
    public async Task Create_NearAnotherReminder_MentionsIt()
    {
        var s = new MemoryScheduler();
        var at = DateTimeOffset.UtcNow.AddHours(2);
        s.Add("pay rent", new ScheduleTrigger { OneShot = at.AddMinutes(5) });
        var h = new CreateReminderHandler(s, NullLogger<CreateReminderHandler>.Instance);

        var r = await h.ExecuteAsync(new CreateReminderArgs { Message = "call mom", FireAtUtc = at.ToString("O") }, default);

        Assert.Equal(2, s.Items.Count);
        Assert.Contains("Heads up: you also have a reminder to pay rent at ", Message(r));
    }

    [Fact]
    public async Task Create_InOneMinute_SaysOneMinute()
    {
        var s = new MemoryScheduler();
        var h = new CreateReminderHandler(s, NullLogger<CreateReminderHandler>.Instance);
        var r = await h.ExecuteAsync(new CreateReminderArgs { Message = "stretch", FireAtUtc = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O") }, default);
        Assert.EndsWith("That's in 1 minute.", Message(r));
    }

    private static Guid AddNag(MemoryScheduler s, string name)
    {
        var id = Guid.NewGuid();
        s.Items[id] = (MemoryScheduler.Def(name, Cron("*/5 * * * *")) with { Category = CreateReminderHandler.NagCategory }, true, DateTimeOffset.UtcNow);
        return id;
    }

    [Fact]
    public async Task PausedNag_Resumed_IsStillANag_SoDoneStopsIt()   // F19
    {
        var s = new MemoryScheduler();
        var nag = AddNag(s, "drink water");
        var modify = new ModifyReminderHandler(s, NullLogger<ModifyReminderHandler>.Instance);
        await modify.ExecuteAsync(new ModifyReminderArgs { ScheduleId = nag.ToString(), Enabled = false }, default);
        Assert.False(s.Items[nag].Enabled);

        var r = await modify.ExecuteAsync(new ModifyReminderArgs { ScheduleId = nag.ToString(), Enabled = true }, default);

        Assert.Equal(CapabilityResultOutcome.Success, r.Outcome);
        Assert.Equal(CreateReminderHandler.NagCategory, s.Items[nag].Def.Category);
    }

    [Fact]
    public async Task SnoozingARepeatTwice_LeavesOnePendingCopy()   // F29
    {
        var s = new MemoryScheduler();
        var daily = s.Add("drink water", Cron("0 8 * * *"));
        s.LastFired = new ScheduleFire(daily, "Reminder: drink water", "notification:reminder", DateTimeOffset.UtcNow.AddMinutes(-1));
        var h = new SnoozeReminderHandler(s, NullLogger<SnoozeReminderHandler>.Instance, s);

        await h.ExecuteAsync(new SnoozeReminderArgs { SnoozeMinutes = 10 }, default);
        await h.ExecuteAsync(new SnoozeReminderArgs { SnoozeMinutes = 30 }, default);

        var pending = s.Items.Where(kv => kv.Key != daily && kv.Value.Enabled).Select(kv => kv.Value.Def).ToList();
        var copy = Assert.Single(pending);
        Assert.InRange((copy.Trigger.OneShot!.Value - DateTimeOffset.UtcNow).TotalMinutes, 29.5, 30.5);
        Assert.True(s.Items[daily].Enabled);
    }

    [Fact]
    public async Task Done_StopsANag()
    {
        var s = new MemoryScheduler();
        var nag = AddNag(s, "drink water");
        s.LastFired = new ScheduleFire(nag, "Reminder: drink water", "notification:reminder", DateTimeOffset.UtcNow.AddMinutes(-1));
        var h = new CancelScheduleHandler(s, NullLogger<CancelScheduleHandler>.Instance, s);

        var r = await h.ExecuteAsync(new CancelScheduleArgs { Dismiss = true }, default);

        Assert.False(s.Items[nag].Enabled);
        Assert.Equal("Well done, sir. I'll stop reminding you to drink water.", Message(r));
    }

    [Fact]
    public async Task Done_OnADailyReminder_KeepsTheSchedule()
    {
        var s = new MemoryScheduler();
        var daily = s.Add("take vitamins", Cron("0 8 * * *"));
        s.LastFired = new ScheduleFire(daily, "Reminder: take vitamins", "notification:reminder", DateTimeOffset.UtcNow.AddMinutes(-2));
        var h = new CancelScheduleHandler(s, NullLogger<CancelScheduleHandler>.Instance, s);

        var r = await h.ExecuteAsync(new CancelScheduleArgs { Dismiss = true }, default);

        Assert.True(s.Items[daily].Enabled);
        Assert.StartsWith("Great, sir. Glad that's done. I'll remind you again ", Message(r));
    }

    [Fact]
    public async Task Done_WithNothingRecent_SaysSo_AndCancelsNothing()
    {
        var s = new MemoryScheduler();
        var only = s.Add("call mom", In(TimeSpan.FromHours(1)));
        var h = new CancelScheduleHandler(s, NullLogger<CancelScheduleHandler>.Instance, s);

        var r = await h.ExecuteAsync(new CancelScheduleArgs { Dismiss = true }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, r.Outcome);
        Assert.True(s.Items[only].Enabled);
    }

    [Fact]
    public async Task StopRemindingMe_StopsTheOneThatJustWentOff()
    {
        var s = new MemoryScheduler();
        var daily = s.Add("stand up", Cron("0 * * * *"));
        var other = s.Add("call mom", In(TimeSpan.FromHours(1)));
        s.LastFired = new ScheduleFire(daily, "Reminder: stand up", "notification:reminder", DateTimeOffset.UtcNow.AddMinutes(-1));
        var h = new CancelScheduleHandler(s, NullLogger<CancelScheduleHandler>.Instance, s);

        await h.ExecuteAsync(new CancelScheduleArgs { Recent = true }, default);

        Assert.False(s.Items[daily].Enabled);
        Assert.True(s.Items[other].Enabled);
    }

    [Fact]
    public async Task ThatReminder_RightAfterSettingOne_IsTheOneJustSet()
    {
        var s = new MemoryScheduler();
        var old = Guid.NewGuid();
        s.Items[old] = (MemoryScheduler.Def("pay rent", In(TimeSpan.FromHours(5))), true, DateTimeOffset.UtcNow.AddHours(-3));
        var justSet = s.Add("call mom", In(TimeSpan.FromHours(1)));
        var h = new CancelScheduleHandler(s, NullLogger<CancelScheduleHandler>.Instance);

        await h.ExecuteAsync(new CancelScheduleArgs { ScheduleId = "that reminder" }, default);

        Assert.False(s.Items[justSet].Enabled);
        Assert.True(s.Items[old].Enabled);
    }

    [Fact]
    public async Task MovingARepeat_KeepsItsEnd()
    {
        var s = new MemoryScheduler();
        var until = DateTimeOffset.UtcNow.AddDays(5);
        var id = s.Add("drink water", new ScheduleTrigger { Recurrence = new RecurrenceRule("0 8 * * *"), Until = until });
        var h = new ModifyReminderHandler(s, NullLogger<ModifyReminderHandler>.Instance);

        await h.ExecuteAsync(new ModifyReminderArgs { ScheduleId = "water", FireAtUtc = new DateTimeOffset(DateTime.Today.AddDays(1).AddHours(9)).ToString("O") }, default);

        Assert.Equal("0 9 * * *", TriggerOf(s, id).Recurrence!.CronExpression);
        Assert.Equal(until, TriggerOf(s, id).Until);
    }
}
