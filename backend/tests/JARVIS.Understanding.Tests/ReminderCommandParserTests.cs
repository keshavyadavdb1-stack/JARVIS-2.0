using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>Reminder sentences, read against a fixed clock: Tuesday 8 December 2026, 06:34 local.</summary>
public sealed class ReminderCommandParserTests
{
    private static readonly DateTimeOffset Now = Local(new DateTime(2026, 12, 8, 6, 34, 0));

    private static DateTimeOffset Local(DateTime dt) => new(dt, TimeZoneInfo.Local.GetUtcOffset(dt));

    private static ReminderCommandParser.Result Parse(string text) =>
        ReminderCommandParser.TryParse(text, Now) ?? throw new Xunit.Sdk.XunitException($"not a reminder command: {text}");

    private static DateTime FireAt(ReminderCommandParser.Result r)
    {
        Assert.False(r.Entities.ContainsKey("clarify"), r.Entities.GetValueOrDefault("clarify")?.ToString());
        return DateTimeOffset.Parse((string)r.Entities["fireAtUtc"]).ToLocalTime().DateTime;
    }

    // ── One-off ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("remind me to call mom in 20 minutes", "call mom", "2026-12-08 06:54")]
    [InlineData("remind me at 5 pm to go to the gym", "go to the gym", "2026-12-08 17:00")]   // used to open gym.com
    [InlineData("remind me tomorrow at 9 am to pay rent", "pay rent", "2026-12-09 09:00")]
    [InlineData("remind me tomorrow morning to water the plants", "water the plants", "2026-12-09 09:00")]
    [InlineData("remind me tonight to take my medicine", "take your medicine", "2026-12-08 21:00")]
    [InlineData("remind me this evening to call john", "call john", "2026-12-08 18:00")]
    [InlineData("remind me on friday at 3 pm about the meeting", "the meeting", "2026-12-11 15:00")]
    [InlineData("remind me next monday to submit the report", "submit the report", "2026-12-14 09:00")]
    [InlineData("remind me on december 25 at 10 am to call grandma", "call grandma", "2026-12-25 10:00")]
    [InlineData("remind me on 3rd january at 10 am to renew insurance", "renew insurance", "2027-01-03 10:00")]
    [InlineData("remind me on 25/12 at 9 am to wish everyone", "wish everyone", "2026-12-25 09:00")]
    [InlineData("remind me on the 15th to pay the bill", "pay the bill", "2026-12-15 09:00")]
    [InlineData("remind me in an hour and a half to leave", "leave", "2026-12-08 08:04")]
    [InlineData("remind me in half an hour to check the laundry", "check the laundry", "2026-12-08 07:04")]
    [InlineData("remind me at noon to eat lunch", "eat lunch", "2026-12-08 12:00")]
    [InlineData("remind me at 7:45 to leave for office", "leave for office", "2026-12-08 07:45")]   // next 7:45, not 19:45
    [InlineData("remind me at 18:30 to call dad", "call dad", "2026-12-08 18:30")]
    [InlineData("remind me at half past 4 to pick up the kids", "pick up the kids", "2026-12-08 16:30")]
    [InlineData("remind me day after tomorrow to renew the passport", "renew the passport", "2026-12-10 09:00")]
    [InlineData("remind me in 3 days to follow up", "follow up", "2026-12-11 06:34")]
    [InlineData("remind me next week to book tickets", "book tickets", "2026-12-14 09:00")]
    [InlineData("remind me this weekend to clean the garage", "clean the garage", "2026-12-12 09:00")]
    [InlineData("remind me tomorrow at 7 to go jogging", "go jogging", "2026-12-09 07:00")]
    [InlineData("remind me on friday at 5 to submit timesheet", "submit timesheet", "2026-12-11 17:00")]
    [InlineData("remind me 15 minutes before my 3 pm meeting", "your 3 pm meeting", "2026-12-08 14:45")]
    [InlineData("set a reminder for 6:30 pm to cook dinner", "cook dinner", "2026-12-08 18:30")]
    [InlineData("don't let me forget to call the bank at 4 pm", "call the bank", "2026-12-08 16:00")]
    [InlineData("remind me to buy eggs and milk at 5 pm", "buy eggs and milk", "2026-12-08 17:00")]
    [InlineData("remind me half an hour from now to stretch", "stretch", "2026-12-08 07:04")]
    [InlineData("remind me at quarter to 9 to leave", "leave", "2026-12-08 08:45")]
    [InlineData("set an alarm for 7 am", "Alarm", "2026-12-08 07:00")]
    [InlineData("wake me up at 6 am", "Time to wake up", "2026-12-09 06:00")]
    public void OneOff(string text, string message, string local)
    {
        var r = Parse(text);
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.Equal(message, r.Entities["message"]);
        Assert.Equal(DateTime.Parse(local), FireAt(r));
    }

    // ── Repeating ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("remind me every day at 8 am to drink water", "drink water", "0 8 * * *")]   // was 9 am
    [InlineData("remind me to call mom at 7 pm every day", "call mom", "0 19 * * *")]
    [InlineData("remind me every weekday at 9:30 am to stand up", "stand up", "30 9 * * 1-5")]
    [InlineData("remind me every monday at 10 am about the standup", "the standup", "0 10 * * 1")]
    [InlineData("remind me every monday and wednesday at 7 am to go running", "go running", "0 7 * * 1,3")]
    [InlineData("remind me every monday and thursday at 7 am to go running", "go running", "0 7 * * 1,4")]
    [InlineData("remind me on mondays at 10 am to water the plants", "water the plants", "0 10 * * 1")]
    [InlineData("remind me every sunday at 6 pm to plan the week", "plan the week", "0 18 * * 0")]
    [InlineData("remind me every month on the 1st to pay rent", "pay rent", "0 9 1 * *")]
    [InlineData("remind me every 30 minutes to drink water", "drink water", "*/30 * * * *")]
    [InlineData("remind me every 2 hours to stretch", "stretch", "34 */2 * * *")]
    [InlineData("remind me to drink water every hour", "drink water", "34 * * * *")]
    [InlineData("remind me every morning to meditate", "meditate", "0 9 * * *")]
    public void Repeating(string text, string message, string cron)
    {
        var r = Parse(text);
        Assert.Equal(message, r.Entities["message"]);
        Assert.Equal(cron, r.Entities["recurrence"]);
        Assert.False(r.Entities.ContainsKey("fireAtUtc"));
    }

    // ── Asks instead of guessing ──────────────────────────────────────────────

    [Theory]
    [InlineData("remind me to buy milk", "When should I remind you")]        // used to be "in 10 minutes"
    [InlineData("set a reminder", "What should I remind you about")]
    [InlineData("remind me every 45 minutes to blink", "every 1, 2, 3")]
    [InlineData("remind me on 30 february to x", "doesn't exist")]
    [InlineData("remind me at 25 pm to x", "isn't a valid time")]
    [InlineData("set an alarm", "What time")]
    public void AsksWhenUnclear(string text, string question)
    {
        var r = Parse(text);
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.Contains(question, (string)r.Entities["clarify"]);
    }

    // ── Managing ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("cancel my reminder about milk", "milk")]
    [InlineData("delete the gym reminder", "gym")]
    [InlineData("stop reminding me to drink water", "drink water")]
    [InlineData("cancel all reminders", "all")]
    [InlineData("clear all my reminders", "all")]
    [InlineData("cancel all my alarms", "all alarms")]
    [InlineData("cancel my alarm", "alarm")]
    public void Cancel(string text, string reference)
    {
        var r = Parse(text);
        Assert.Equal("CancelSchedule", r.IntentName);
        Assert.Equal(reference, r.Entities["scheduleId"]);
    }

    [Theory]
    [InlineData("pause my water reminder", false, "water")]      // used to pause the music
    [InlineData("turn off the drink water reminder", false, "drink water")]
    [InlineData("resume my water reminder", true, "water")]
    public void PauseResume(string text, bool enabled, string reference)
    {
        var r = Parse(text);
        Assert.Equal("ModifyReminder", r.IntentName);
        Assert.Equal(enabled, r.Entities["enabled"]);
        Assert.Equal(reference, r.Entities["scheduleId"]);
    }

    [Theory]
    [InlineData("move my gym reminder to 7 pm", "gym", "2026-12-08 19:00")]
    [InlineData("change the dentist reminder to tomorrow at 10 am", "dentist", "2026-12-09 10:00")]
    [InlineData("change my reminder to call mom to 5 pm", "call mom", "2026-12-08 17:00")]
    public void MoveTo(string text, string reference, string local)
    {
        var r = Parse(text);
        Assert.Equal("ModifyReminder", r.IntentName);
        Assert.Equal(reference, r.Entities["scheduleId"]);
        Assert.Equal(DateTime.Parse(local), FireAt(r));
    }

    [Theory]
    [InlineData("postpone the meeting reminder by 30 minutes", "meeting", 30)]
    [InlineData("push my gym reminder by an hour", "gym", 60)]
    [InlineData("push the meeting reminder back 15 minutes", "meeting", 15)]
    public void PostponeBy(string text, string reference, double minutes)
    {
        var r = Parse(text);
        Assert.Equal(reference, r.Entities["scheduleId"]);
        Assert.Equal(minutes, r.Entities["postponeMinutes"]);
    }

    [Fact]
    public void FileRenameIsNotAReminderEdit()
    {
        const string command = "rename the file qa/input/reminder.txt to qa/input/renamed.txt";
        Assert.Null(ReminderCommandParser.TryParse(command, Now));
        Assert.Equal("RenameFile", DeterministicCommandMatcher.TryMatch(command)?.IntentName);
    }

    [Fact]
    public void Rename()
    {
        var r = Parse("rename the gym reminder to yoga class");
        Assert.Equal("ModifyReminder", r.IntentName);
        Assert.Equal("gym", r.Entities["scheduleId"]);
        Assert.Equal("yoga class", r.Entities["message"]);
    }

    [Theory]
    [InlineData("snooze", 10, null)]
    [InlineData("snooze it", 10, null)]
    [InlineData("snooze for 5 minutes", 5, null)]
    [InlineData("snooze the reminder for 1 hour", 60, null)]
    [InlineData("snooze the gym reminder for 20 minutes", 20, "gym")]
    [InlineData("remind me again in 15 minutes", 15, null)]
    [InlineData("remind me later", 10, null)]
    public void Snooze(string text, double minutes, string? reference)
    {
        var r = Parse(text);
        Assert.Equal("SnoozeReminder", r.IntentName);
        Assert.Equal(minutes, r.Entities["snoozeMinutes"]);
        Assert.Equal(reference, r.Entities.GetValueOrDefault("scheduleId"));
    }

    [Theory]
    [InlineData("what are my reminders", null, false)]
    [InlineData("what reminders do i have today", "today", false)]
    [InlineData("show my reminders for tomorrow", "tomorrow", false)]
    [InlineData("when is my next reminder", null, true)]
    [InlineData("do i have any reminders", null, false)]
    public void List(string text, string? day, bool next)
    {
        var r = Parse(text);
        Assert.Equal("ListReminders", r.IntentName);
        Assert.Equal(day, r.Entities.GetValueOrDefault("day"));
        Assert.Equal(next, r.Entities.ContainsKey("next"));
    }

    // ── Through the matcher and the multi-step splitter ──────────────────────

    [Theory]
    [InlineData("remind me at 5 pm to go to the gym", "CreateReminder")]
    [InlineData("pause my water reminder", "ModifyReminder")]
    [InlineData("snooze for 5 minutes", "SnoozeReminder")]
    [InlineData("cancel all reminders", "CancelSchedule")]
    [InlineData("set a timer for 5 minutes", "CreateReminder")]
    [InlineData("done", "CancelSchedule")]
    [InlineData("okay I did it", "CancelSchedule")]
    [InlineData("stop nagging me", "CancelSchedule")]
    [InlineData("keep reminding me to drink water", "CreateReminder")]
    public void Matcher(string text, string intent)
    {
        Assert.Equal(intent, DeterministicCommandMatcher.TryMatch(text)?.IntentName);
    }

    [Fact]
    public void ReminderWithAnd_IsNotSplit()
    {
        Assert.False(CompoundCommandParser.IsCompoundCommand("remind me to buy eggs and milk at 5 pm"));
        Assert.True(CompoundCommandParser.IsCompoundCommand("open notepad and remind me in 5 minutes to save"));
    }

    // ── Ends of repeats, nagging, dismissing ──────────────────────────────────

    private static DateTime Until(ReminderCommandParser.Result r)
    {
        Assert.False(r.Entities.ContainsKey("clarify"), r.Entities.GetValueOrDefault("clarify")?.ToString());
        return DateTimeOffset.Parse((string)r.Entities["until"]).ToLocalTime().DateTime;
    }

    [Theory]
    [InlineData("remind me every hour until 6 pm to drink water", "drink water", "34 * * * *", "2026-12-08 18:00")]
    [InlineData("remind me to drink water every hour until 6 pm", "drink water", "34 * * * *", "2026-12-08 18:00")]
    [InlineData("remind me every day at 9 am until friday to take the antibiotics", "take the antibiotics", "0 9 * * *", "2026-12-11 23:59:59")]
    [InlineData("remind me every 30 minutes until the end of the day to stretch", "stretch", "*/30 * * * *", "2026-12-08 23:59:59")]
    [InlineData("remind me every day at 8 am for a week to take vitamins", "take vitamins", "0 8 * * *", "2026-12-14 23:59:59")]   // 7 days: through Monday
    [InlineData("remind me every 2 hours for the next 6 hours to check the oven", "check the oven", "34 */2 * * *", "2026-12-08 12:34")]
    public void RepeatWithEnd(string text, string message, string cron, string until)
    {
        var r = Parse(text);
        Assert.Equal(message, r.Entities["message"]);
        Assert.Equal(cron, r.Entities["recurrence"]);
        Assert.Equal(DateTime.Parse(until), Until(r));
    }

    [Fact]
    public void RepeatNTimes()
    {
        var r = Parse("remind me every 10 minutes 3 times to check the rice");
        Assert.Equal("check the rice", r.Entities["message"]);
        Assert.Equal("*/10 * * * *", r.Entities["recurrence"]);
        Assert.Equal(3, r.Entities["times"]);
    }

    [Theory]
    [InlineData("keep reminding me to drink water", "drink water", "*/5 * * * *")]
    [InlineData("nag me every 10 minutes to call the bank", "call the bank", "*/10 * * * *")]
    [InlineData("remind me every 5 minutes to take out the trash until I say done", "take out the trash", "*/5 * * * *")]
    [InlineData("keep reminding me to stretch until i've done it", "stretch", "*/5 * * * *")]
    public void Nag(string text, string message, string cron)
    {
        var r = Parse(text);
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.False(r.Entities.ContainsKey("clarify"), r.Entities.GetValueOrDefault("clarify")?.ToString());
        Assert.Equal(message, r.Entities["message"]);
        Assert.Equal(cron, r.Entities["recurrence"]);
        Assert.Equal(true, r.Entities["nag"]);
    }

    [Fact]
    public void Nag_AtALaterTime_Asks()
    {
        Assert.Contains("starting now", (string)Parse("keep reminding me at 5 pm to take my pills").Entities["clarify"]);
    }

    [Theory]
    [InlineData("set a reminder for 10 minutes to check the tea", "check the tea", "2026-12-08 06:44")]
    [InlineData("remind me at 5 pm that the shop is open until 9 pm", "the shop is open until 9 pm", "2026-12-08 17:00")]
    [InlineData("remind me at 5 pm to study for 2 hours", "study for 2 hours", "2026-12-08 17:00")]
    public void OneOff_EndWordsBelongToTheMessage(string text, string message, string local)
    {
        var r = Parse(text);
        Assert.Equal(message, r.Entities["message"]);
        Assert.Equal(DateTime.Parse(local), FireAt(r));
        Assert.False(r.Entities.ContainsKey("until"));
    }

    [Theory]
    [InlineData("done")]
    [InlineData("I'm done")]
    [InlineData("ok done")]
    [InlineData("I did it")]
    [InlineData("i've done it")]
    [InlineData("I took it")]
    [InlineData("dismiss")]
    [InlineData("dismiss the reminder")]
    [InlineData("mark it as done")]
    [InlineData("stop nagging me")]
    public void Dismiss(string text)
    {
        var r = Parse(text);
        Assert.Equal("CancelSchedule", r.IntentName);
        Assert.Equal(true, r.Entities["dismiss"]);
    }

    [Theory]
    [InlineData("done with the report, now open word")]
    [InlineData("what have I done today")]
    public void NotADismiss(string text)
    {
        Assert.NotEqual("CancelSchedule", ReminderCommandParser.TryParse(text, Now)?.IntentName);
    }

    [Fact]
    public void StopRemindingMe_Bare_MeansTheOneThatJustWentOff()
    {
        var r = Parse("stop reminding me");
        Assert.Equal("CancelSchedule", r.IntentName);
        Assert.Equal(true, r.Entities["recent"]);
        Assert.False(r.Entities.ContainsKey("scheduleId"));
    }

    // ── Round 19: timers, embedded leads, get-one, "remind me what I have", id follow-ups ──

    [Theory]
    [InlineData("set a timer for 5 minutes", "Your 5-minute timer is up", 5)]
    [InlineData("start a 30 second timer", "Your 30-second timer is up", 0.5)]
    [InlineData("10 minute timer", "Your 10-minute timer is up", 10)]
    [InlineData("timer for an hour", "Your 1-hour timer is up", 60)]
    [InlineData("set a timer for one and a half hours", "Your 1.5-hour timer is up", 90)]
    public void Timer(string text, string message, double minutes)
    {
        var r = Parse(text);
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.Equal(message, r.Entities["message"]);
        Assert.Equal(Now.DateTime.AddMinutes(minutes), FireAt(r));
    }

    [Theory]
    [InlineData("tomorrow at 9 remind me to pay rent", "pay rent", 9, 9)]
    [InlineData("at 5 pm remind me to call mom", "call mom", 8, 17)]
    [InlineData("also, tomorrow at 9 remind me to pay rent", "pay rent", 9, 9)]
    public void TimeBeforeTheLead(string text, string message, int day, int hour)
    {
        var r = Parse(text);
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.Equal(message, r.Entities["message"]);
        Assert.Equal(new DateTime(2026, 12, day, hour, 0, 0), FireAt(r));
    }

    [Fact]
    public void InMinutesBeforeTheLead()
    {
        var r = Parse("in 10 minutes remind me to check the oven");
        Assert.Equal("check the oven", r.Entities["message"]);
        Assert.Equal(Now.DateTime.AddMinutes(10), FireAt(r));
    }

    [Theory]
    [InlineData("I need a reminder to call the bank at 4 pm")]
    [InlineData("i'd like a reminder at 4 pm to call the bank")]
    public void INeedAReminder(string text)
    {
        var r = Parse(text);
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.Equal("call the bank", r.Entities["message"]);
        Assert.Equal(new DateTime(2026, 12, 8, 16, 0, 0), FireAt(r));
    }

    [Theory]
    [InlineData("remind me what i have today", "today")]
    [InlineData("remind me what I have tomorrow", "tomorrow")]
    [InlineData("remind me of my reminders", null)]
    public void RemindMeWhatIHave_Lists(string text, string? day)
    {
        var r = Parse(text);
        Assert.Equal("ListReminders", r.IntentName);
        Assert.Equal(day, r.Entities.GetValueOrDefault("day") as string);
    }

    [Theory]
    [InlineData("when is my gym reminder", "gym")]
    [InlineData("what time is my dentist reminder", "dentist")]
    [InlineData("when is the reminder about the dentist", "dentist")]
    [InlineData("is my gym reminder still on", "gym")]
    [InlineData("when is my alarm", "alarm")]
    public void GetOne(string text, string reference)
    {
        var r = Parse(text);
        Assert.Equal("GetReminder", r.IntentName);
        Assert.Equal(reference, r.Entities["scheduleId"]);
    }

    [Theory]
    [InlineData("when is my next reminder")]
    [InlineData("is there a reminder for tomorrow")]
    public void GetOne_NotForListQuestions(string text) =>
        Assert.Equal("ListReminders", Parse(text).IntentName);

    [Theory]
    [InlineData("cancel the timer", "timer")]
    [InlineData("cancel all timers", "all timers")]
    public void CancelTimers(string text, string reference)
    {
        var r = Parse(text);
        Assert.Equal("CancelSchedule", r.IntentName);
        Assert.Equal(reference, r.Entities["scheduleId"]);
    }

    [Fact]
    public void IdFollowUp_KeepsTheNewTime()
    {
        var r = Parse("move 997c5afe-4670-4feb-93e0-1fd13c4e4480 to 6 pm");
        Assert.Equal("ModifyReminder", r.IntentName);
        Assert.Equal("997c5afe-4670-4feb-93e0-1fd13c4e4480", r.Entities["scheduleId"]);
        Assert.Equal(new DateTime(2026, 12, 8, 18, 0, 0), FireAt(r));
    }

    [Theory]
    [InlineData("move the window to the left")]
    [InlineData("pause the music")]
    [InlineData("change the volume to 40")]
    [InlineData("delete note 997c5afe-4670-4feb-93e0-1fd13c4e4480")]
    [InlineData("what did you remind me about")]
    public void OtherCommands_AreNotReminders(string text) =>
        Assert.Null(ReminderCommandParser.TryParse(text, Now));
}
