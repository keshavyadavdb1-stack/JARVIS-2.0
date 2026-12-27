using System.Globalization;
using System.Text.Json;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Infrastructure.Database;
using JARVIS.Scheduling;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// Parser → CreateReminderHandler → real ScheduleStore on a disposable in-memory SQLite database:
/// Hindi/Hinglish sentences must persist exactly one schedule with the parsed local time as UTC.
/// </summary>
public sealed class ReminderMultilingualExecutionTests
{
    private sealed class NoopBus : IEventBus
    {
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }

    private static DateTimeOffset TodayAt(int hour, int minute)
    {
        var local = DateTime.SpecifyKind(DateTime.Today.AddHours(hour).AddMinutes(minute), DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    private static CreateReminderArgs ToArgs(ReminderCommandParser.Result r)
    {
        string? Text(string key) => r.Entities.TryGetValue(key, out var v) ? v?.ToString() : null;
        return new CreateReminderArgs
        {
            Message = Text("message") ?? "",
            FireAtUtc = Text("fireAtUtc"),
            Recurrence = Text("recurrence"),
            Until = Text("until"),
            Times = r.Entities.TryGetValue("times", out var t) ? Convert.ToInt32(t, CultureInfo.InvariantCulture) : null,
            Nag = r.Entities.TryGetValue("nag", out var n) ? Convert.ToBoolean(n, CultureInfo.InvariantCulture) : null,
            Clarify = Text("clarify")
        };
    }

    private static string Message(CapabilityResult r) =>
        r.Outcome == CapabilityResultOutcome.Success
            ? JsonDocument.Parse(JsonSerializer.Serialize(r.OutputPayload!)).RootElement.GetProperty("message").GetString()!
            : r.FailureMessage!;

    private static async Task<(ScheduleStore Store, JarvisDatabase Db)> NewStoreAsync()
    {
        var db = new JarvisDatabase(":memory:", NullLogger<JarvisDatabase>.Instance);
        await db.InitializeAsync();
        var store = new ScheduleStore(db, new NoopBus(), NullLogger<ScheduleStore>.Instance);
        await store.InitializeAsync();
        return (store, db);
    }

    [Theory]
    [InlineData("Kal subah 8 baje mujhe padhai karne ki yaad dilana.", "padhai karne", 8, 0)]
    [InlineData("कल शाम 6 बजे मुझे कॉल करने की याद दिलाना।", "कॉल करने", 18, 0)]
    [InlineData("Kal 7 PM meeting yaad dilana.", "meeting", 19, 0)]
    [InlineData("Kal dopahar 2 baje mujhe meeting ke liye yaad dilana.", "meeting", 14, 0)]
    public async Task ParsedReminder_CreatesExactSingleScheduleRow(string text, string message, int hour, int minute)
    {
        var (store, db) = await NewStoreAsync();
        using var _ = db;
        using var __ = store;
        var handler = new CreateReminderHandler(store, NullLogger<CreateReminderHandler>.Instance);

        var parseNow = TodayAt(0, 1);
        var parsed = ReminderCommandParser.TryParse(text, parseNow);
        Assert.NotNull(parsed);
        Assert.Equal("CreateReminder", parsed!.IntentName);
        Assert.Equal(CapabilityId.CreateReminder, parsed.CapabilityId);

        var result = await handler.ExecuteAsync(ToArgs(parsed), CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);

        var payload = JsonDocument.Parse(JsonSerializer.Serialize(result.OutputPayload!)).RootElement;
        Assert.Contains(message, payload.GetProperty("message").GetString()!, StringComparison.Ordinal);
        Assert.Equal(message, payload.GetProperty("reminderText").GetString());

        var row = Assert.Single(await store.ListAsync("notification:reminder", includeDisabled: true));
        Assert.Equal("Reminder: " + message, row.DisplayName);
        Assert.Equal("notification:reminder", row.HandlerReference);
        Assert.Equal(TimeZoneInfo.Local.Id, row.TimeZoneId);
        Assert.NotNull(row.Trigger.OneShot);

        var day = text.StartsWith("Aaj", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        var expectedLocal = parseNow.Date.AddDays(day).AddHours(hour).AddMinutes(minute);
        var expectedOffset = TimeZoneInfo.Local.GetUtcOffset(expectedLocal);
        var expectedUtc = new DateTimeOffset(DateTime.SpecifyKind(expectedLocal, DateTimeKind.Unspecified), expectedOffset).ToUniversalTime();
        Assert.Equal(expectedUtc, row.Trigger.OneShot!.Value.ToUniversalTime());
    }

    [Fact]
    public async Task SameHindiReminderTwice_DoesNotCreateDuplicateRow()
    {
        var (store, db) = await NewStoreAsync();
        using var _ = db;
        using var __ = store;
        var handler = new CreateReminderHandler(store, NullLogger<CreateReminderHandler>.Instance);
        var parsed = ReminderCommandParser.TryParse("Kal subah 8 baje mujhe padhai karne ki yaad dilana.", TodayAt(0, 1))!;
        var args = ToArgs(parsed);

        var first = await handler.ExecuteAsync(args, CancellationToken.None);
        var second = await handler.ExecuteAsync(args, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, first.Outcome);
        Assert.Contains("already have that one", Message(second), StringComparison.OrdinalIgnoreCase);
        Assert.Single(await store.ListAsync("notification:reminder", includeDisabled: true));
    }

    [Theory]
    [InlineData("Parso subah 8 baje mujhe padhai karne ki yaad dilana", "day after tomorrow")]
    [InlineData("Kal subah 8 baje yaad dilana.", "What should I remind you about")]
    [InlineData("yesterday at 8 pm remind me to call mom", "already passed")]
    [InlineData("remind me tomorrow at 8 am or at 9 am to call mom", "more than one time")]
    public async Task ClarificationRequired_CreatesNoScheduleRow(string text, string contains)
    {
        var (store, db) = await NewStoreAsync();
        using var _ = db;
        using var __ = store;
        var handler = new CreateReminderHandler(store, NullLogger<CreateReminderHandler>.Instance);
        var parsed = ReminderCommandParser.TryParse(text, TodayAt(0, 1))!;

        var result = await handler.ExecuteAsync(ToArgs(parsed), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.ClarificationRequired, result.FailureCause);
        Assert.Contains(contains, result.FailureMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await store.ListAsync("notification:reminder", includeDisabled: true));
    }

    [Fact]
    public async Task HindiRecurrence_PersistsExistingCronSchedule()
    {
        var (store, db) = await NewStoreAsync();
        using var _ = db;
        using var __ = store;
        var handler = new CreateReminderHandler(store, NullLogger<CreateReminderHandler>.Instance);
        var parsed = ReminderCommandParser.TryParse("Kal subah 8 baje har din mujhe dawai lene ki yaad dilana", TodayAt(0, 1))!;

        var result = await handler.ExecuteAsync(ToArgs(parsed), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.StartsWith("Done, sir.", Message(result));
        var row = Assert.Single(await store.ListAsync("notification:reminder", includeDisabled: true));
        Assert.Equal("0 8 * * *", row.Trigger.Recurrence!.CronExpression);
        Assert.Null(row.Trigger.OneShot);
    }

    [Fact]
    public async Task Cancellation_ChangesOnlyTheNamedReminder()
    {
        var (store, db) = await NewStoreAsync();
        using var _ = db;
        using var __ = store;
        var create = new CreateReminderHandler(store, NullLogger<CreateReminderHandler>.Instance);
        var parseNow = TodayAt(0, 1);
        await create.ExecuteAsync(ToArgs(ReminderCommandParser.TryParse("Kal subah 8 baje mujhe padhai karne ki yaad dilana.", parseNow)!), CancellationToken.None);
        await create.ExecuteAsync(ToArgs(ReminderCommandParser.TryParse("Kal shaam 6 baje mujhe call mom ki yaad dilana", parseNow)!), CancellationToken.None);
        Assert.Equal(2, (await store.ListAsync("notification:reminder", includeDisabled: true)).Count);

        var cancelParse = ReminderCommandParser.TryParse("cancel my padhai karne reminder", parseNow)!;
        Assert.Equal("CancelSchedule", cancelParse.IntentName);
        var cancel = new CancelScheduleHandler(store, NullLogger<CancelScheduleHandler>.Instance);
        var cancelled = await cancel.ExecuteAsync(
            new CancelScheduleArgs { ScheduleId = cancelParse.Entities["scheduleId"]?.ToString() }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, cancelled.Outcome);
        var active = await store.ListAsync("notification:reminder", includeDisabled: false);
        Assert.Equal("Reminder: call mom", Assert.Single(active).DisplayName);
    }

    [Fact]
    public void ReminderAuthorizationContract_IsUnchanged()
    {
        var meta = CreateReminderHandler.Metadata;
        Assert.Equal(CapabilityId.CreateReminder, meta.CapabilityId);
        Assert.Equal(RiskTier.Low, meta.RiskTier);
        Assert.Equal("SCHED.Write", meta.PermissionScope);
        Assert.Equal(IdempotencyClass.IdempotentWithKey, meta.IdempotencyClass);
        Assert.Equal(CapabilityVisibility.UserInvocable, meta.Visibility);

        var cancel = CancelScheduleHandler.Metadata;
        Assert.Equal(CapabilityId.CancelSchedule, cancel.CapabilityId);
        Assert.Equal("SCHED.Write", cancel.PermissionScope);
    }
}
