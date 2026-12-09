using Reminders.Core;
using Xunit;

namespace Reminders.Tests;

public class IcsTests
{
    [Fact]
    public void TimedReminderRoundTrips()
    {
        var when = new DateTime(2026, 11, 20, 15, 0, 0);
        string ics = Ics.BuildReminder("Call John, re: car; urgent", when, false, "line one\nline two", TimeSpan.FromHours(9), "reminders-abc", DateTime.UtcNow);
        Assert.Contains("TRIGGER:PT0S", ics);
        Assert.Contains("SUMMARY:Call John\\, re: car\\; urgent", ics);
        Assert.Contains("DTSTART:" + Ics.UtcStamp(Ics.ToUtc(when)), ics);

        var ev = Assert.Single(Ics.ParseEvents(ics));
        Assert.Equal("reminders-abc", ev.Uid);
        Assert.Equal("Call John, re: car; urgent", ev.Summary);
        Assert.Equal("line one\nline two", ev.Description);
        Assert.Equal(when, ev.Start);
        Assert.False(ev.AllDay);
    }

    [Fact]
    public void AllDayReminderAlertsAtChosenTime()
    {
        string ics = Ics.BuildReminder("Bins", new DateTime(2026, 11, 20), true, "", new TimeSpan(8, 30, 0), "reminders-x", DateTime.UtcNow);
        Assert.Contains("DTSTART;VALUE=DATE:20261120", ics);
        Assert.Contains("DTEND;VALUE=DATE:20261121", ics);
        Assert.Contains("TRIGGER:PT8H30M", ics);
        var ev = Assert.Single(Ics.ParseEvents(ics));
        Assert.True(ev.AllDay);
        Assert.Equal(new DateTime(2026, 11, 20), ev.Start);
    }

    [Fact]
    public void DoneAddsTickAndRemovesAlarmThenUndoPutsThemBack()
    {
        string ics = Ics.BuildReminder("Bins", new DateTime(2026, 11, 20), true, "", TimeSpan.FromHours(9), "reminders-x", DateTime.UtcNow);
        string done = Ics.SetDone(ics, true, TimeSpan.FromHours(9));
        Assert.DoesNotContain("VALARM", done);
        Assert.StartsWith(Ics.DoneMark, Ics.ParseEvents(done)[0].Summary);

        string again = Ics.SetDone(done, true, TimeSpan.FromHours(9));
        Assert.Equal(Ics.DoneMark + "Bins", Ics.ParseEvents(again)[0].Summary); // no double tick

        string undone = Ics.SetDone(done, false, TimeSpan.FromHours(9));
        Assert.Equal("Bins", Ics.ParseEvents(undone)[0].Summary);
        Assert.Contains("BEGIN:VALARM", undone);
        Assert.Contains("TRIGGER:PT9H", undone);
    }

    [Fact]
    public void ReadsTimeZonesFoldedLinesAndManyEvents()
    {
        string text = string.Join("\r\n",
            "BEGIN:VCALENDAR",
            "BEGIN:VEVENT", "UID:a", "SUMMARY:Lecture with a very long title that goes on and on and on and wraps over", "  to the next line",
            "DTSTART;TZID=UTC:20261120T090000", "BEGIN:VALARM", "SUMMARY:not me", "END:VALARM", "END:VEVENT",
            "BEGIN:VEVENT", "UID:b", "SUMMARY:Exam", "DTSTART:20261121T010000Z", "STATUS:CANCELLED", "URL:https://x.test/b", "END:VEVENT",
            "END:VCALENDAR");
        var events = Ics.ParseEvents(text);
        Assert.Equal(2, events.Count);
        Assert.Equal("Lecture with a very long title that goes on and on and on and wraps over to the next line", events[0].Summary);
        Assert.Equal(DateTime.SpecifyKind(new DateTime(2026, 11, 20, 9, 0, 0), DateTimeKind.Utc).ToLocalTime(), events[0].Start);
        Assert.True(events[1].Cancelled);
        Assert.Equal("https://x.test/b", events[1].Url);
    }

    [Fact]
    public void FoldsLongLinesAtSeventyFiveBytes()
    {
        string line = "SUMMARY:" + new string('é', 60);
        string folded = Ics.Fold(line);
        foreach (var part in folded.Split("\r\n"))
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(part) <= 75);
        Assert.Equal(line, string.Join("", Ics.Unfold(folded)));
    }
}
