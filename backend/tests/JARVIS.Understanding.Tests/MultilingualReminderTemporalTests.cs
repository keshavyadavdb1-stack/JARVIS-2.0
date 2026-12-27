using System.Globalization;
using System.Runtime.InteropServices;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Hindi / Hinglish / Devanagari reminder time binding, on fixed clocks.
/// Covers: calendar words, day parts, clock words, AM/PM and 24-hour, ambiguity,
/// calendar rollover, content and quote preservation, and unchanged reminder contracts.
/// </summary>
public sealed class MultilingualReminderTemporalTests
{
    private static readonly DateTimeOffset Morning = Local(new DateTime(2026, 12, 8, 6, 34, 0));
    private static readonly DateTimeOffset AfterEight = Local(new DateTime(2026, 12, 8, 8, 30, 0));
    private static readonly DateTimeOffset NearMidnight = Local(new DateTime(2026, 12, 8, 23, 30, 0));
    private static readonly DateTimeOffset YearEnd = Local(new DateTime(2026, 12, 31, 23, 30, 0));
    private static readonly DateTimeOffset JanuaryEnd = Local(new DateTime(2027, 1, 31, 23, 0, 0));
    private static readonly DateTimeOffset LeapEve = Local(new DateTime(2028, 2, 28, 23, 0, 0));
    private static readonly DateTimeOffset NonLeapEve = Local(new DateTime(2029, 2, 28, 23, 0, 0));

    private static DateTimeOffset Local(DateTime dt) => new(dt, TimeZoneInfo.Local.GetUtcOffset(dt));

    private static ReminderCommandParser.Result Parse(string text, DateTimeOffset? now = null) =>
        ReminderCommandParser.TryParse(text, now ?? Morning)
        ?? throw new Xunit.Sdk.XunitException($"not a reminder command: {text}");

    private static void AssertFire(ReminderCommandParser.Result r, string message, DateTime expectedLocal)
    {
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.False(r.Entities.ContainsKey("clarify"), r.Entities.GetValueOrDefault("clarify")?.ToString());
        Assert.Equal(message, r.Entities["message"]);
        Assert.True(r.Entities.TryGetValue("fireAtUtc", out var raw), "no fireAtUtc");
        var fire = DateTimeOffset.Parse((string)raw!, CultureInfo.InvariantCulture);
        Assert.Equal(expectedLocal, fire.DateTime);
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(expectedLocal), fire.Offset);
    }

    private static void AssertClarifies(ReminderCommandParser.Result r, string contains)
    {
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.True(r.Entities.ContainsKey("clarify"), "expected clarification");
        Assert.Contains(contains, (string)r.Entities["clarify"], StringComparison.OrdinalIgnoreCase);
        Assert.False(r.Entities.ContainsKey("fireAtUtc"));
        Assert.False(r.Entities.ContainsKey("recurrence"));
    }

    // ── A. English absolute and relative reminders ────────────────────────────

    [Theory]
    [InlineData("remind me tomorrow at 8 am to call mom", "call mom", 2026, 12, 9, 8, 0)]
    [InlineData("remind me to stretch in 10 minutes", "stretch", 2026, 12, 8, 6, 44)]
    [InlineData("remind me at 6 pm to pay the electricity bill", "pay the electricity bill", 2026, 12, 8, 18, 0)]
    [InlineData("remind me tonight at 9 to read a chapter", "read a chapter", 2026, 12, 8, 21, 0)]
    [InlineData("remind me day after tomorrow at 10 am to file taxes", "file taxes", 2026, 12, 10, 10, 0)]
    public void EnglishAbsoluteAndRelative(string text, string message, int y, int mo, int d, int h, int mi)
    {
        AssertFire(Parse(text), message, new DateTime(y, mo, d, h, mi, 0));
    }

    // ── B. Romanized Hindi reminders ──────────────────────────────────────────

    [Theory]
    [InlineData("Kal subah 8 baje mujhe padhai karne ki yaad dilana.", "padhai karne", 2026, 12, 9, 8, 0)]
    [InlineData("Kal subah 7 baje mujhe class ke liye yaad dilana.", "class", 2026, 12, 9, 7, 0)]
    [InlineData("Aaj shaam 6 baje mujhe dawai lene ki yaad dilana", "dawai lene", 2026, 12, 8, 18, 0)]
    [InlineData("kal dopahar 2 baje mujhe meeting ke liye yaad dilana", "meeting", 2026, 12, 9, 14, 0)]
    [InlineData("Kal raat 9 baje mujhe dawai lene ki yaad dilana", "dawai lene", 2026, 12, 9, 21, 0)]
    [InlineData("Kal 7 PM meeting yaad dilana.", "meeting", 2026, 12, 9, 19, 0)]
    [InlineData("Kal 7 baje PM meeting yaad dilana", "meeting", 2026, 12, 9, 19, 0)]
    [InlineData("Kal 18 baje meeting yaad dilana", "meeting", 2026, 12, 9, 18, 0)]
    public void RomanizedHindi(string text, string message, int y, int mo, int d, int h, int mi)
    {
        AssertFire(Parse(text), message, new DateTime(y, mo, d, h, mi, 0));
    }

    [Theory]
    [InlineData("Kal subh 8 baje mujhe padhai karne ki yaad dilana", "padhai karne", 8, 0)]
    [InlineData("Kal subha 8 baje mujhe padhai karne ki yaad dilana", "padhai karne", 8, 0)]
    [InlineData("Kal subeh 8 baje mujhe padhai karne ki yaad dilana", "padhai karne", 8, 0)]
    [InlineData("Kal savere 8 baje mujhe padhai karne ki yaad dilana", "padhai karne", 8, 0)]
    [InlineData("Kal shyaam 6 baje mujhe dawai lene ki yaad dilana", "dawai lene", 18, 0)]
    [InlineData("Kal raath 9 baje mujhe dawai lene ki yaad dilana", "dawai lene", 21, 0)]
    public void RomanizedSpellingVariations(string text, string message, int h, int mi)
    {
        AssertFire(Parse(text), message, new DateTime(2026, 12, 9, h, mi, 0));
    }

    [Theory]
    [InlineData("Kal subah saat baje mujhe dawai lene ki yaad dilana", "dawai lene", 7, 0)]
    [InlineData("Aaj raat nau baje mujhe padhai karne ki yaad dilana", "padhai karne", 21, 0)]
    [InlineData("Kal shaam chhe baje mujhe class ke liye yaad dilana", "class", 18, 0)]
    [InlineData("Kal subah saade 7 baje mujhe class ke liye yaad dilana", "class", 7, 30)]
    [InlineData("Kal shaam sava 6 baje mujhe class ke liye yaad dilana", "class", 18, 15)]
    [InlineData("Kal subah paune 8 baje mujhe class ke liye yaad dilana", "class", 7, 45)]
    public void RomanizedClockWords(string text, string message, int h, int mi)
    {
        var day = text.StartsWith("Aaj", StringComparison.OrdinalIgnoreCase) ? 8 : 9;
        AssertFire(Parse(text), message, new DateTime(2026, 12, day, h, mi, 0));
    }

    // ── C. Devanagari Hindi reminders ─────────────────────────────────────────

    [Theory]
    [InlineData("कल शाम 6 बजे मुझे कॉल करने की याद दिलाना।", "कॉल करने", 2026, 12, 9, 18, 0)]
    [InlineData("कल सुबह 8 बजे मुझे पढ़ाई करने की याद दिलाना।", "पढ़ाई करने", 2026, 12, 9, 8, 0)]
    [InlineData("आज रात 9 बजे मुझे दवाई लेने की याद दिलाना।", "दवाई लेने", 2026, 12, 8, 21, 0)]
    [InlineData("कल दोपहर 2 बजे मुझे मीटिंग के लिए याद दिलाना।", "मीटिंग", 2026, 12, 9, 14, 0)]
    [InlineData("कल सुबह साढ़े 7 बजे मुझे क्लास के लिए याद दिलाना।", "क्लास", 2026, 12, 9, 7, 30)]
    [InlineData("कल सुबह ८ बजे मुझे पढ़ाई करने की याद दिलाना।", "पढ़ाई करने", 2026, 12, 9, 8, 0)]
    [InlineData("कल रात 9 बजे मुझे दवाई लेने की याद दिलाना।", "दवाई लेने", 2026, 12, 9, 21, 0)]
    public void DevanagariHindi(string text, string message, int y, int mo, int d, int h, int mi)
    {
        AssertFire(Parse(text), message, new DateTime(y, mo, d, h, mi, 0));
    }

    // ── D. Natural Hinglish reminders ─────────────────────────────────────────

    [Theory]
    [InlineData("Aaj raat 9 baje remind me to submit the assignment.", "submit the assignment", 2026, 12, 8, 21, 0)]
    [InlineData("Kal subah 8 baje remind me to call mom", "call mom", 2026, 12, 9, 8, 0)]
    [InlineData("Kal subah 7 baje mujhe class ke liye yaad dilana.", "class", 2026, 12, 9, 7, 0)]
    [InlineData("Kal shaam 5 baje mujhe gym jaane ki yaad dilana", "gym jaane", 2026, 12, 9, 17, 0)]
    [InlineData("Kal subah 8 baje remind me to drink water", "drink water", 2026, 12, 9, 8, 0)]
    [InlineData("Kal dopahar 1 baje remind me to submit the form", "submit the form", 2026, 12, 9, 13, 0)]
    public void Hinglish(string text, string message, int y, int mo, int d, int h, int mi)
    {
        AssertFire(Parse(text), message, new DateTime(y, mo, d, h, mi, 0));
    }

    // ── E. Today and tomorrow, month/year/leap transitions ────────────────────

    [Theory]
    [InlineData("kal subah 8 baje mujhe padhai karne ki yaad dilana", "padhai karne", 2026, 12, 9, 8, 0)]
    [InlineData("aaj subah 10 baje mujhe meeting ke liye yaad dilana", "meeting", 2026, 12, 8, 10, 0)]
    [InlineData("aaj shaam 7 baje remind me to cook dinner", "cook dinner", 2026, 12, 8, 19, 0)]
    public void TodayAndTomorrow(string text, string message, int y, int mo, int d, int h, int mi)
    {
        AssertFire(Parse(text, Morning), message, new DateTime(y, mo, d, h, mi, 0));
    }

    [Fact]
    public void TomorrowCrossesMonthEnd()
    {
        AssertFire(Parse("kal subah 8 baje mujhe padhai karne ki yaad dilana", JanuaryEnd), "padhai karne",
            new DateTime(2027, 2, 1, 8, 0, 0));
    }

    [Fact]
    public void TomorrowCrossesYearEnd()
    {
        AssertFire(Parse("kal subah 8 baje mujhe padhai karne ki yaad dilana", YearEnd), "padhai karne",
            new DateTime(2027, 1, 1, 8, 0, 0));
    }

    [Fact]
    public void TomorrowOnLeapDayEve_LandsOnFebruary29()
    {
        AssertFire(Parse("kal subah 8 baje mujhe padhai karne ki yaad dilana", LeapEve), "padhai karne",
            new DateTime(2028, 2, 29, 8, 0, 0));
    }

    [Fact]
    public void TomorrowOnNonLeapDayEve_LandsOnMarch1()
    {
        AssertFire(Parse("kal subah 8 baje mujhe padhai karne ki yaad dilana", NonLeapEve), "padhai karne",
            new DateTime(2029, 3, 1, 8, 0, 0));
    }

    [Fact]
    public void CloseToMidnight_TomorrowStillBindsTomorrow()
    {
        AssertFire(Parse("kal subah 8 baje mujhe padhai karne ki yaad dilana", NearMidnight), "padhai karne",
            new DateTime(2026, 12, 9, 8, 0, 0));
    }

    [Fact]
    public void CloseToMidnight_KalRaatTwelveIsUpcomingMidnight()
    {
        AssertFire(Parse("kal raat 12 baje mujhe dawai lene ki yaad dilana", NearMidnight), "dawai lene",
            new DateTime(2026, 12, 9, 0, 0, 0));
    }

    // ── F. Day parts and default clock times ──────────────────────────────────

    [Theory]
    [InlineData("Kal subah mujhe padhai karne ki yaad dilana", "padhai karne", 9)]
    [InlineData("Kal dopahar mujhe meeting ke liye yaad dilana", "meeting", 14)]
    [InlineData("Kal shaam mujhe class ke liye yaad dilana", "class", 18)]
    [InlineData("Kal raat mujhe dawai lene ki yaad dilana", "dawai lene", 21)]
    public void DayPartDefaults_InHindiAndHinglish(string text, string message, int hour)
    {
        AssertFire(Parse(text), message, new DateTime(2026, 12, 9, hour, 0, 0));
    }

    [Theory]
    [InlineData("kal subah 8 baje mujhe padhai karne ki yaad dilana", "padhai karne", 8)]
    [InlineData("kal dopahar 3 baje mujhe padhai karne ki yaad dilana", "padhai karne", 15)]
    [InlineData("kal shaam 8 baje mujhe padhai karne ki yaad dilana", "padhai karne", 20)]
    [InlineData("kal raat 9 baje mujhe padhai karne ki yaad dilana", "padhai karne", 21)]
    public void DayPartChoosesHalfOfDay(string text, string message, int hour)
    {
        AssertFire(Parse(text), message, new DateTime(2026, 12, 9, hour, 0, 0));
    }

    // ── G. AM/PM, 24-hour and clock boundaries ────────────────────────────────

    [Theory]
    [InlineData("remind me tomorrow at 8 am to call mom", "call mom", 8, 0)]
    [InlineData("remind me tomorrow at 8 pm to call mom", "call mom", 20, 0)]
    [InlineData("remind me tomorrow at 12 am to call mom", "call mom", 0, 0)]
    [InlineData("remind me tomorrow at 12 pm to call mom", "call mom", 12, 0)]
    [InlineData("remind me tomorrow at 19:30 to call mom", "call mom", 19, 30)]
    [InlineData("kal dopahar 12 baje mujhe meeting ke liye yaad dilana", "meeting", 12, 0)]
    [InlineData("kal raat 12 baje mujhe dawai lene ki yaad dilana", "dawai lene", 0, 0)]
    public void AmPmAndTwentyFourHour(string text, string message, int h, int mi)
    {
        var day = text.StartsWith("remind", StringComparison.Ordinal) ? 9 : 9;
        AssertFire(Parse(text), message, new DateTime(2026, 12, day, h, mi, 0));
    }

    [Fact]
    public void ExplicitMidnight_BindsUpcomingMidnight()
    {
        AssertFire(Parse("remind me at midnight to sleep"), "sleep", new DateTime(2026, 12, 9, 0, 0, 0));
    }

    [Theory]
    [InlineData("remind me tomorrow at 7 pm or so to call mom", "call mom", 19, 0)]
    [InlineData("remind me around 7 am or so to call mom", "call mom", 7, 0)]
    public void ApproximateClockLanguage_BindsTheClockAndStaysOutOfTheMessage(string text, string message, int h, int mi)
    {
        var day = text.Contains("tomorrow") ? 9 : 8;
        AssertFire(Parse(text), message, new DateTime(2026, 12, day, h, mi, 0));
    }

    [Fact]
    public void Noon_BindsNoonToday()
    {
        AssertFire(Parse("remind me at noon to eat lunch"), "eat lunch", new DateTime(2026, 12, 8, 12, 0, 0));
    }

    [Fact]
    public void RemindMeTomorrowMorningAtEight_WithoutSubject_AsksForSubject()
    {
        AssertClarifies(Parse("Remind me tomorrow morning at 8."), "What should I remind you about");
    }

    // ── H. Ambiguous temporal expressions ─────────────────────────────────────

    [Theory]
    [InlineData("Parso subah 8 baje mujhe padhai karne ki yaad dilana", "day after tomorrow or the day before yesterday")]
    [InlineData("परसों सुबह 8 बजे मुझे पढ़ाई करने की याद दिलाना।", "day after tomorrow or the day before yesterday")]
    [InlineData("remind me parso at 8 am to call mom", "day after tomorrow or the day before yesterday")]
    public void Parso_IsClarifiedNotGuessed(string text, string contains)
    {
        AssertClarifies(Parse(text), contains);
    }

    [Theory]
    [InlineData("Kal subah 8 baje yaad dilana.", "What should I remind you about")]
    [InlineData("कल सुबह 8 बजे मुझे याद दिलाना।", "What should I remind you about")]
    [InlineData("Kal 7 PM meeting yaad dilana.", "")]
    public void MissingSubject_IsClarified(string text, string contains)
    {
        if (contains.Length == 0)
        {
            AssertFire(Parse(text), "meeting", new DateTime(2026, 12, 9, 19, 0, 0));
            return;
        }
        AssertClarifies(Parse(text), contains);
    }

    [Theory]
    [InlineData("mujhe padhai karne ki yaad dilana")]
    [InlineData("मुझे पढ़ाई करने की याद दिलाना।")]
    public void MissingTime_IsClarified(string text)
    {
        AssertClarifies(Parse(text), "When should I remind you");
    }

    [Theory]
    [InlineData("remind me tomorrow at 8 am or at 9 am to call mom", "more than one time")]
    [InlineData("remind me at 5 pm at 6 pm to call mom", "more than one time")]
    [InlineData("Kal subah 8 baje kal shaam 6 baje mujhe padhai karne ki yaad dilana", "more than one time")]
    public void ConflictingTimes_AreClarified(string text, string contains)
    {
        AssertClarifies(Parse(text), contains);
    }

    [Theory]
    [InlineData("Kal subah 8 baje har do din mujhe padhai karne ki yaad dilana", "every day")]
    [InlineData("Kal subah 8 baje har 45 minute mujhe padhai karne ki yaad dilana", "every 1, 2, 3")]
    public void UnsupportedOrInvalidRecurrence_IsClarified(string text, string contains)
    {
        AssertClarifies(Parse(text), contains);
    }

    // ── I. Invalid clocks and past times ──────────────────────────────────────

    [Theory]
    [InlineData("kal 25 baje mujhe padhai karne ki yaad dilana", "isn't a valid time")]
    [InlineData("kal 13 pm mujhe padhai karne ki yaad dilana", "isn't a valid time")]
    [InlineData("remind me at 25 pm to x", "isn't a valid time")]
    [InlineData("remind me on 30 february to x", "doesn't exist")]
    public void InvalidClockOrDate_IsClarified(string text, string contains)
    {
        AssertClarifies(Parse(text), contains);
    }

    [Theory]
    [InlineData("yesterday at 8 pm remind me to call mom")]
    [InlineData("remind me yesterday at 8 pm to call mom")]
    [InlineData("beeta kal shaam 6 baje mujhe dawai lene ki yaad dilana")]
    [InlineData("बीता कल शाम 6 बजे मुझे दवाई लेने की याद दिलाना।")]
    [InlineData("remind me on 1 january 2020 at 9 am to renew insurance")]
    public void PastDateOrDay_IsRejectedNotShifted(string text)
    {
        var r = Parse(text);
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.True(r.Entities.ContainsKey("clarify"), "expected past-time clarification");
        Assert.Contains("already passed", (string)r.Entities["clarify"], StringComparison.OrdinalIgnoreCase);
        Assert.False(r.Entities.ContainsKey("fireAtUtc"));
    }

    [Fact]
    public void ExplicitTodayInThePast_IsRejectedNotShiftedToTomorrow()
    {
        AssertClarifies(Parse("Aaj subah 6 baje mujhe padhai karne ki yaad dilana", AfterEight), "already passed");
    }

    [Fact]
    public void ExplicitTodayEnglishInThePast_IsRejectedNotShifted()
    {
        AssertClarifies(Parse("remind me today at 6 am to stretch", AfterEight), "already passed");
    }

    // ── J. Content preservation ───────────────────────────────────────────────

    [Theory]
    [InlineData("Kal subah 8 baje mujhe bill aur milk kharidne ki yaad dilana", "bill aur milk kharidne")]
    [InlineData("Aaj raat 9 baje remind me to submit the assignment", "submit the assignment")]
    [InlineData("Kal subah 8 baje mujhe cancel the subscription karna yaad dilana", "cancel the subscription karna")]
    [InlineData("Aaj raat 9 baje mujhe \"dawai lene\" yaad dilana", "\"dawai lene\"")]
    public void MessageKeepsItsWords(string text, string message)
    {
        var r = Parse(text);
        Assert.False(r.Entities.ContainsKey("clarify"), r.Entities.GetValueOrDefault("clarify")?.ToString());
        Assert.Equal(message, r.Entities["message"]);
    }

    [Fact]
    public void HindiReminder_IsNotTreatedAsCancellation()
    {
        var r = Parse("kal subah 8 baje mujhe cancel the subscription ki yaad dilana");
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.Equal("cancel the subscription", r.Entities["message"]);
    }

    // ── K. Quoted content protection ──────────────────────────────────────────

    [Fact]
    public void QuotedText_IsNotNormalisedOrReadAsTime()
    {
        AssertFire(Parse("remind me tomorrow at 8 to say \"Kal subah 8 baje yaad dilana\""),
            "say \"Kal subah 8 baje yaad dilana\"", new DateTime(2026, 12, 9, 8, 0, 0));
    }

    [Fact]
    public void QuotedEnglishTime_IsPartOfTheMessage()
    {
        AssertFire(Parse("remind me at 5 pm to record \"meet at 9 pm\""),
            "record \"meet at 9 pm\"", new DateTime(2026, 12, 8, 17, 0, 0));
    }

    [Fact]
    public void QuotedWords_AreNotRewritten()
    {
        AssertFire(Parse("remind me at 5 pm to tell \"my boss\""),
            "tell \"my boss\"", new DateTime(2026, 12, 8, 17, 0, 0));
    }

    // ── L. Recurrence extended through the existing grammar ───────────────────

    [Theory]
    [InlineData("Kal subah 8 baje har din mujhe dawai lene ki yaad dilana", "dawai lene", "0 8 * * *")]
    [InlineData("Kal subah 8 baje roz mujhe dawai lene ki yaad dilana", "dawai lene", "0 8 * * *")]
    [InlineData("कल सुबह 8 बजे हर दिन मुझे दवाई लेने की याद दिलाना।", "दवाई लेने", "0 8 * * *")]
    [InlineData("Kal subah 8 baje har 2 ghante mujhe paani peene ki yaad dilana", "paani peene", "34 */2 * * *")]
    public void HindiRecurrence_UsesExistingCronGrammar(string text, string message, string cron)
    {
        var r = Parse(text);
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.False(r.Entities.ContainsKey("clarify"), r.Entities.GetValueOrDefault("clarify")?.ToString());
        Assert.Equal(message, r.Entities["message"]);
        Assert.Equal(cron, r.Entities["recurrence"]);
        Assert.False(r.Entities.ContainsKey("fireAtUtc"));
    }

    // ── M. Existing reminder contracts are preserved ──────────────────────────

    [Theory]
    [InlineData("mujhe 10 minute baad paani peene ki yaad dilana", "paani peene", 10)]
    [InlineData("mujhe lagbhag 10 minute mein paani peene ki yaad dilana", "paani peene", 10)]
    [InlineData("mujhe karib aadhe ghante mein call karna yaad dilana", "call karna", 30)]
    public void ExistingHindiRelativeReminders_StillWork(string text, string message, int minutes)
    {
        var r = Parse(text);
        Assert.Equal("CreateReminder", r.IntentName);
        Assert.False(r.Entities.ContainsKey("clarify"), r.Entities.GetValueOrDefault("clarify")?.ToString());
        Assert.Equal(NowPlus(minutes), DateTimeOffset.Parse((string)r.Entities["fireAtUtc"], CultureInfo.InvariantCulture));
        if (message != "Reminder") Assert.Equal(message, r.Entities["message"]);
    }

    private static DateTimeOffset NowPlus(int minutes) => Morning.AddMinutes(minutes);

    [Theory]
    [InlineData("remind me in 10 minutes to call mom", "call mom", 10)]
    [InlineData("remind me in half an hour or so to water the cactus", "water the cactus", 30)]
    public void ExistingEnglishRelativeReminders_StillWork(string text, string message, int minutes)
    {
        var r = Parse(text);
        Assert.Equal(message, r.Entities["message"]);
        Assert.Equal(NowPlus(minutes), DateTimeOffset.Parse((string)r.Entities["fireAtUtc"], CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("what are my reminders", "ListReminders")]
    [InlineData("show my reminders for tomorrow", "ListReminders")]
    [InlineData("cancel all reminders", "CancelSchedule")]
    [InlineData("stop reminding me to drink water", "CancelSchedule")]
    [InlineData("pause my water reminder", "ModifyReminder")]
    [InlineData("move my gym reminder to 7 pm", "ModifyReminder")]
    [InlineData("snooze for 5 minutes", "SnoozeReminder")]
    public void ExistingReminderManagement_IsUnchanged(string text, string intent)
    {
        var r = Parse(text);
        Assert.Equal(intent, r.IntentName);
    }

    [Fact]
    public void CancellationScopePreservation_IsUnchanged()
    {
        Assert.True(ReminderCommandParser.IsCancellationScopePreserved("cancel all reminders",
            new Dictionary<string, object> { ["scheduleId"] = "all" }));
        Assert.False(ReminderCommandParser.IsCancellationScopePreserved("cancel all reminders",
            new Dictionary<string, object> { ["scheduleId"] = "milk" }));
        Assert.True(ReminderCommandParser.IsCancellationScopePreserved("cancel my milk reminder",
            new Dictionary<string, object> { ["scheduleId"] = "milk" }));
        Assert.False(ReminderCommandParser.IsCancellationScopePreserved("cancel my milk reminder",
            new Dictionary<string, object> { ["scheduleId"] = "gym" }));
    }

    // ── N. Matcher, structure and non-reminder safety ─────────────────────────

    [Theory]
    [InlineData("Kal subah 7 baje mujhe class ke liye yaad dilana.")]
    [InlineData("कल शाम 6 बजे मुझे कॉल करने की याद दिलाना।")]
    [InlineData("Aaj raat 9 baje remind me to submit the assignment.")]
    [InlineData("Kal 7 PM meeting yaad dilana.")]
    public void DeterministicMatcher_SelectsCreateReminder(string text)
    {
        var match = DeterministicCommandMatcher.TryMatch(text);
        Assert.NotNull(match);
        Assert.Equal("CreateReminder", match!.IntentName);
        Assert.Equal(JARVIS.Contracts.Capabilities.CapabilityId.CreateReminder, match.CapabilityId);
        Assert.NotNull(match.Entities);
    }

    [Theory]
    [InlineData("Kal subah 8 baje mujhe bill aur milk kharidne ki yaad dilana")]
    [InlineData("Kal subah 8 baje mujhe padhai karne ki yaad dilana.")]
    [InlineData("आज रात 9 बजे मुझे दवाई लेने की याद दिलाना।")]
    public void HindiReminder_IsAtomic(string text)
    {
        Assert.True(ReminderCommandParser.IsCreate(text));
        Assert.False(CompoundCommandParser.IsCompoundCommand(text));
    }

    [Theory]
    [InlineData("kal subah 8 baje calculator kholo")]
    [InlineData("yaad rakho kal subah 8 baje meeting hai")]
    [InlineData("kal subah 8 baje kya karna hai yaad karo")]
    [InlineData("open notepad")]
    [InlineData("pause the music")]
    public void NonReminderSentences_AreNotTurnedIntoReminders(string text)
    {
        Assert.Null(ReminderCommandParser.TryParse(text, Morning));
    }

    [Fact]
    public void ParsingStaysLightweight()
    {
        const string text = "Kal subah 8 baje mujhe padhai karne ki yaad dilana.";
        for (var i = 0; i < 50; i++) ReminderCommandParser.TryParse(text, Morning);
        var started = ThreadCpuTime();
        for (var i = 0; i < 1000; i++) ReminderCommandParser.TryParse(text, Morning);
        var elapsed = ThreadCpuTime() - started;
        // Thread CPU time, not wall time: the wall clock inflates when test projects run in parallel.
        Assert.True(elapsed.TotalMilliseconds < 2000, $"1000 parses took {elapsed.TotalMilliseconds:F0} ms of CPU time");
    }

    private static TimeSpan ThreadCpuTime()
    {
        if (!GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user))
            return TimeSpan.Zero;
        return TimeSpan.FromTicks(ToTicks(kernel) + ToTicks(user));
    }

    private static long ToTicks(ThreadFileTime time) => (long)(((ulong)time.High << 32) | time.Low);

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadFileTime
    {
        public uint Low;
        public uint High;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetThreadTimes(IntPtr thread, out ThreadFileTime creation,
        out ThreadFileTime exit, out ThreadFileTime kernel, out ThreadFileTime user);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
}
