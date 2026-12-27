using JARVIS.InteractionAndSession;
using Xunit;

namespace JARVIS.Notifications.Tests;

/// <summary>What JARVIS says when a reminder goes off: a sentence to a person, never "Reminder: x" or a handler name.</summary>
public sealed class ReminderAnnouncementTests
{
    private static readonly DateTimeOffset At = new(new DateTime(2026, 12, 8, 17, 0, 0), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 8, 17, 0, 0)));

    private static ReminderAnnouncement.Announcement Say(string name, int variant = 0, bool missed = false, string? category = null, DateTimeOffset? now = null) =>
        ReminderAnnouncement.Compose(name, At, missed, category, now ?? At, variant);

    [Theory]
    [InlineData("Reminder: call mom", 0, "Sir, it's time to call mom.")]
    [InlineData("Reminder: call mom", 1, "Excuse me, sir. You asked me to remind you to call mom.")]
    [InlineData("Reminder: call mom", 2, "Sir, just a reminder to call mom.")]
    [InlineData("Reminder: Drink water", 0, "Sir, it's time to drink water.")]
    [InlineData("Reminder: to drink water", 0, "Sir, it's time to drink water.")]
    [InlineData("Reminder: take your medicine [k1]", 0, "Sir, it's time to take your medicine.")]
    [InlineData("Reminder: the dentist appointment", 0, "Sir, you have a reminder: the dentist appointment.")]
    [InlineData("Reminder: the dentist appointment", 2, "Sir, a quick reminder about the dentist appointment.")]
    public void Reminder(string name, int variant, string expected)
    {
        var a = Say(name, variant);
        Assert.Equal(expected, a.Text);
        Assert.Equal("Reminder · 5:00 PM", a.Title);
    }

    [Theory]
    [InlineData("Reminder: Time to wake up", "Good evening, sir. It's 5:00 PM, time to wake up.")]
    [InlineData("Reminder: Alarm", "Sir, it's 5:00 PM. This is your alarm.")]
    [InlineData("Reminder: Alarm: leave for the airport", "Sir, it's 5:00 PM. Your alarm: leave for the airport.")]
    public void Alarm(string name, string expected)
    {
        var a = Say(name);
        Assert.Equal(expected, a.Text);
        Assert.Equal("Alarm · 5:00 PM", a.Title);
    }

    [Fact]
    public void Missed_SaysWhenAndApologises()
    {
        var a = Say("Reminder: call mom", missed: true, now: At.AddDays(1).AddHours(-8));
        Assert.Equal("Sir, I'm sorry, you missed a reminder yesterday at 5:00 PM while I was away: it was time to call mom.", a.Text);
        Assert.Equal("Missed reminder · 5:00 PM", a.Title);
    }

    [Fact]
    public void Nag_AsksForDone()
    {
        var a = Say("Reminder: drink water", category: ReminderAnnouncement.NagCategory);
        Assert.Equal("Sir, just checking in: you still need to drink water. Say \"done\" once you have.", a.Text);
    }

    [Fact]
    public void NeverShowsTheInternalName()
    {
        Assert.DoesNotContain("notification:", Say("Reminder: stretch").Text);
        Assert.DoesNotContain("Reminder:", Say("Reminder: stretch").Text);
    }
}
