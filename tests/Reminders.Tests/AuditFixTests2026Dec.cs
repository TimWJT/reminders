using System.Net;
using Reminders.Core;
using Reminders.Core.Sources;
using Xunit;

namespace Reminders.Tests;

/// <summary>Checks for the fixes from the December 2026 audit.</summary>
public class AuditFixTests2026Dec
{
    [Fact]
    public async Task BrokenGoogleCalendarIsReportedAndKept()
    {
        using var env = new TestEnv();
        env.Ctx.Settings.GoogleClientId = "id.apps.googleusercontent.com";
        env.Ctx.Secrets.GoogleClientSecret = "secret";
        env.Ctx.Secrets.GoogleRefreshToken = "refresh";
        env.Http.Handle = (req, body) => req.RequestUri!.ToString() switch
        {
            Google.TokenUrl => FakeHttp.Json("{\"access_token\":\"tok\",\"expires_in\":3600}"),
            var u when u.Contains("/calendarList") => FakeHttp.Json(
                "{\"items\":[{\"id\":\"me\",\"summary\":\"Me\",\"primary\":true},{\"id\":\"club\",\"summary\":\"Club\",\"selected\":true}]}"),
            var u when u.Contains("/calendars/me/events") => FakeHttp.Json(
                "{\"items\":[{\"id\":\"e1\",\"summary\":\"Gym\",\"start\":{\"date\":\"2026-11-17\"}}]}"),
            var u when u.Contains("/calendars/club/events") => FakeHttp.Json("{\"error\":{\"message\":\"Forbidden\"}}", HttpStatusCode.Forbidden),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
        var result = await new GoogleCalendarSource().FetchAsync(env.Ctx, default);
        Assert.Single(result.Items);
        Assert.Contains("Club", result.Error);
        Assert.Equal("club", Assert.Single(result.FailedLists!).Id);
    }

    [Fact]
    public void PopUpsCarryTheDateTheyWereFor()
    {
        var now = new DateTime(2026, 11, 16, 9, 0, 30);
        var item = new Item { Source = "local", Id = "a", Title = "Bins", When = new DateTime(2026, 11, 16, 9, 0, 0), Kind = ItemKind.Reminder, CanComplete = true };
        var notes = Notifier.Check(new[] { item }, now, new NotifySettings { MorningSummary = false }, new AppState());
        var note = Assert.Single(notes);
        Assert.Equal(item.When!.Value.Ticks, note.WhenTicks);
        Assert.True(note.CanDone);
    }

    [Fact]
    public void DeadlineWarningCanBeTickedOff()
    {
        var now = new DateTime(2026, 11, 16, 10, 0, 0);
        var item = new Item { Source = "canvas", Id = "x", Title = "Essay", When = now.AddHours(5), Kind = ItemKind.Deadline, CanComplete = true };
        var notes = Notifier.Check(new[] { item }, now, new NotifySettings { MorningSummary = false }, new AppState());
        Assert.True(Assert.Single(notes).CanDone);
    }

    [Fact]
    public void MonthViewKeepsTheThirtyFirst()
    {
        var item = new Item { Source = "local", Id = "r", When = new DateTime(2026, 1, 31, 9, 0, 0), Repeat = Repeat.Monthly };
        int? anchor = ReminderService.AnchorFor(item, new Dictionary<string, int>());
        Assert.Equal(31, anchor);
        var dates = Repeats.Occurrences(item.When!.Value, Repeat.Monthly, new DateTime(2026, 1, 1), new DateTime(2026, 5, 1), anchor).ToList();
        Assert.Equal(new[] { 31, 28, 31, 30 }, dates.Select(d => d.Day));
    }

    [Fact]
    public async Task CommandLineStopsWhenLoginsAreLocked()
    {
        using var env = new TestEnv();
        env.Store.SaveSecrets(new Secrets { CanvasFeedUrl = "https://example.com/feed.ics" });
        using var hold = File.Open(env.Store.PathOf("secrets.dat"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var output = new StringWriter();
        var err = await Assert.ThrowsAsync<UserError>(() => Reminders.Cli.Program.Run(new[] { "add", "Call John", "--at", "fri 3pm" }, output, output, env.Store));
        Assert.Contains("secrets.dat", err.Message);
        Assert.Empty(env.Store.LoadLocal());
    }
}
