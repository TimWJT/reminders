using System.Net;
using Reminders.Core;
using Reminders.Core.Sources;
using Xunit;

namespace Reminders.Tests;

/// <summary>Repeating reminders, per-reminder alerts, snooze, edit and delete.</summary>
public class PlanningTests
{
    private static readonly DateTime Monday10 = new(2026, 11, 16, 10, 0, 0);

    [Theory]
    [InlineData(Repeat.Daily, 2026, 11, 17)]
    [InlineData(Repeat.Weekly, 2026, 11, 23)]
    [InlineData(Repeat.Fortnightly, 2026, 11, 30)]
    [InlineData(Repeat.Monthly, 2026, 12, 16)]
    [InlineData(Repeat.Yearly, 2027, 11, 16)]
    public void NextDates(Repeat r, int y, int m, int d) =>
        Assert.Equal(new DateTime(y, m, d, 10, 0, 0), Repeats.Next(Monday10, r));

    [Fact]
    public void WeekdaysSkipTheWeekend()
    {
        var friday = new DateTime(2026, 11, 20, 9, 0, 0);
        Assert.Equal(new DateTime(2026, 11, 23, 9, 0, 0), Repeats.Next(friday, Repeat.Weekdays));
    }

    [Fact]
    public void TickingOffAnOldDailyOneJumpsToTheFuture()
    {
        var threeDaysAgo = new DateTime(2026, 11, 13, 8, 0, 0);
        Assert.Equal(new DateTime(2026, 11, 17, 8, 0, 0), Repeats.Advance(threeDaysAgo, false, Repeat.Daily, Monday10));
        Assert.Equal(new DateTime(2026, 11, 17), Repeats.Advance(new DateTime(2026, 11, 16), true, Repeat.Daily, Monday10));
        // Ticked off early: still just one step on.
        Assert.Equal(new DateTime(2026, 11, 27, 9, 0, 0), Repeats.Advance(new DateTime(2026, 11, 20, 9, 0, 0), false, Repeat.Weekly, Monday10));
    }

    [Theory]
    [InlineData(Repeat.Daily)] [InlineData(Repeat.Weekdays)] [InlineData(Repeat.Weekly)]
    [InlineData(Repeat.Fortnightly)] [InlineData(Repeat.Monthly)] [InlineData(Repeat.Yearly)]
    public void RepeatsSurviveTheCalendarFormat(Repeat r) => Assert.Equal(r, Repeats.FromRRule(Repeats.ToRRule(r)));

    [Fact]
    public void OccurrencesInAWeek()
    {
        var dates = Repeats.Occurrences(new DateTime(2026, 11, 2, 9, 0, 0), Repeat.Weekdays, Monday10.Date, Monday10.Date.AddDays(7)).ToList();
        Assert.Equal(5, dates.Count);
        Assert.Equal(new DateTime(2026, 11, 16, 9, 0, 0), dates[0]);
    }

    [Theory]
    [InlineData("15m", 15)] [InlineData("1 hour before", 60)] [InlineData("2h", 120)] [InlineData("1d", 1440)]
    [InlineData("none", Alerts.None)] [InlineData("an hour before", 60)]
    public void AlertWords(string text, int minutes) => Assert.Equal(minutes, Alerts.Parse(text));

    [Fact]
    public void AlertAtTheTimeIsNull()
    {
        Assert.Null(Alerts.Parse("at the time"));
        Assert.Throws<UserError>(() => Alerts.Parse("soonish"));
        Assert.Equal(Repeat.Weekly, Repeats.Parse("every week"));
        Assert.Throws<UserError>(() => Repeats.Parse("sometimes"));
    }

    // ---------- iCalendar ----------

    [Fact]
    public void ReminderEventCarriesRepeatAndAlert()
    {
        string ics = Ics.BuildReminder("Bins", new DateTime(2026, 11, 16, 19, 0, 0), false, "", TimeSpan.FromHours(9), "reminders-x",
            DateTime.UtcNow, Repeat.Weekly, 30, done: false);
        Assert.Contains("RRULE:FREQ=WEEKLY", ics);
        Assert.Contains("TRIGGER:-PT30M", ics);
        var ev = Ics.ParseEvents(ics).Single();
        Assert.Equal(30, ev.Alert);
        Assert.Equal(Repeat.Weekly, Repeats.FromRRule(ev.Rrule));

        string dayBefore = Ics.BuildReminder("Essay", new DateTime(2026, 11, 20), true, "", TimeSpan.FromHours(9), "reminders-y",
            DateTime.UtcNow, Repeat.None, 1440, done: false);
        Assert.Contains("TRIGGER:-PT15H", dayBefore); // 9am the day before

        string silent = Ics.BuildReminder("Quiet", new DateTime(2026, 11, 20), true, "", TimeSpan.FromHours(9), "reminders-z",
            DateTime.UtcNow, Repeat.None, Alerts.None, done: false);
        Assert.DoesNotContain("VALARM", silent);
    }

    // ---------- notifications ----------

    private static Item R(string title, DateTime when, int? alert = null) => new()
    {
        Source = SourceIds.Local, Id = title, Title = title, When = when, CanComplete = true, ListName = "This PC", AlertBefore = alert,
    };

    private static AppState Quiet() => new() { LastSummary = Monday10, LastNag = Monday10 };

    [Fact]
    public void EarlyAlertPopsUpBeforeTheTime()
    {
        var st = Quiet();
        var items = new[] { R("Dentist", Monday10.AddHours(1), alert: 15) };
        Assert.Empty(Notifier.Check(items, Monday10.AddMinutes(44), new NotifySettings(), st));
        var note = Assert.Single(Notifier.Check(items, Monday10.AddMinutes(45), new NotifySettings(), st));
        Assert.StartsWith("Due Today at 11", note.Body);
        Assert.True(note.CanDone);
        Assert.Empty(Notifier.Check(items, Monday10.AddHours(1), new NotifySettings(), st)); // not twice
    }

    [Fact]
    public void NoAlertMeansNoPopUp()
    {
        var items = new[] { R("Quiet one", Monday10.AddMinutes(5), alert: Alerts.None) };
        Assert.Empty(Notifier.Check(items, Monday10.AddMinutes(5), new NotifySettings(), Quiet()));
    }

    [Fact]
    public void SnoozeComesBackOnce()
    {
        var st = Quiet();
        var items = new[] { R("Call John", Monday10) };
        Assert.Single(Notifier.Check(items, Monday10, new NotifySettings(), st));
        st.Snoozed[items[0].Key] = Monday10.AddMinutes(10);
        Assert.Empty(Notifier.Check(items, Monday10.AddMinutes(9), new NotifySettings(), st));
        var again = Assert.Single(Notifier.Check(items, Monday10.AddMinutes(10), new NotifySettings(), st));
        Assert.StartsWith("Snoozed", again.Body);
        Assert.Empty(Notifier.Check(items, Monday10.AddMinutes(11), new NotifySettings(), st));
        Assert.Empty(st.Snoozed);
    }

    // ---------- this PC ----------

    [Fact]
    public async Task RepeatingLocalReminderMovesOnAndUndoMovesItBack()
    {
        using var env = new TestEnv();
        var service = new ReminderService(env.Ctx);
        var start = new When(new DateTime(2026, 11, 16, 9, 0, 0), false);
        var added = await service.AddAsync("Vitamins", start, "", null, default, Repeat.Daily, 5);
        Assert.Contains("every day", added.Message);

        var item = Assert.Single((await service.RefreshAsync()).Items);
        Assert.Equal(Repeat.Daily, item.Repeat);
        Assert.Equal(5, item.AlertBefore);

        var done = await service.SetDoneAsync(item, true);
        Assert.Equal(new DateTime(2026, 11, 17, 9, 0, 0), done.Next!.When);
        Assert.Contains("Next: Tomorrow", done.Message);
        Assert.Equal(new DateTime(2026, 11, 17, 9, 0, 0), Assert.Single((await service.RefreshAsync()).Items).When);

        await service.SetDoneAsync(env.Store.LoadRecentDone()[0], false);
        Assert.Equal(new DateTime(2026, 11, 16, 9, 0, 0), Assert.Single((await service.RefreshAsync()).Items).When);
    }

    [Fact]
    public async Task EditAndDeleteOnThisPc()
    {
        using var env = new TestEnv();
        var service = new ReminderService(env.Ctx);
        var made = (await service.AddAsync("Call Jon", null)).Item;
        var updated = await service.UpdateAsync(made, new ReminderEdit("Call John", new When(new DateTime(2026, 11, 20), true), "about the car", Repeat.None, 60));
        Assert.Equal("Call John", updated.Title);
        var read = Assert.Single((await service.RefreshAsync()).Items);
        Assert.Equal(("Call John", "about the car", 60), (read.Title, read.Notes, read.AlertBefore));

        await service.DeleteAsync(read);
        Assert.Empty((await service.RefreshAsync()).Items);
        Assert.Empty(env.Store.LoadLocal());
    }

    [Fact]
    public async Task RepeatNeedsADayAndAPlaceThatCanKeepIt()
    {
        using var env = new TestEnv();
        var service = new ReminderService(env.Ctx);
        await Assert.ThrowsAsync<UserError>(() => service.AddAsync("x", null, "", null, default, Repeat.Weekly));

        env.Ctx.Settings.GoogleClientId = "id"; env.Ctx.Secrets.GoogleClientSecret = "s"; env.Ctx.Secrets.GoogleRefreshToken = "r";
        var day = new When(new DateTime(2026, 11, 20), true);
        Assert.Equal(SourceIds.Local, (await service.ResolveTargetAsync(null, day, default, repeating: true)).Source.Id);
        var err = await Assert.ThrowsAsync<UserError>(() => service.AddAsync("x", day, "", "google", default, Repeat.Weekly));
        Assert.Contains("can't keep a repeat", err.Message);
    }

    // ---------- Google Tasks ----------

    [Fact]
    public async Task GoogleTaskEditDeleteAndAlertKeptOnThisPc()
    {
        using var env = new TestEnv();
        env.Ctx.Settings.GoogleClientId = "id"; env.Ctx.Secrets.GoogleClientSecret = "s"; env.Ctx.Secrets.GoogleRefreshToken = "r";
        env.Ctx.Secrets.GoogleAccessToken = "tok"; env.Ctx.Secrets.GoogleExpiresUtc = DateTime.UtcNow.AddHours(1);
        env.Http.Handle = (req, _) => req.RequestUri!.ToString() switch
        {
            var u when u.EndsWith("/users/@me/lists?maxResults=100") => FakeHttp.Json("{\"items\":[{\"id\":\"L1\",\"title\":\"My Tasks\"}]}"),
            var u when u.Contains("/lists/L1/tasks?") => FakeHttp.Json("{\"items\":[{\"id\":\"t1\",\"title\":\"Buy milk\"}]}"),
            _ when req.Method == HttpMethod.Delete => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => FakeHttp.Json("{\"id\":\"t1\"}"),
        };
        var service = new ReminderService(env.Ctx);
        var milk = (await service.RefreshAsync()).Items.Single(i => i.Title == "Buy milk");
        Assert.True(milk.CanEdit);

        await service.UpdateAsync(milk, new ReminderEdit("Buy oat milk", new When(new DateTime(2026, 11, 18), true), "", Repeat.None, 30));
        var patch = env.Http.Requests.Last(r => r.Method == "PATCH");
        Assert.EndsWith("/lists/L1/tasks/t1", patch.Url);
        Assert.Contains("\"title\":\"Buy oat milk\"", patch.Body);
        Assert.Contains("\"due\":\"2026-11-18T00:00:00.000Z\"", patch.Body);
        Assert.Equal(30, (await service.RefreshAsync()).Items.Single().AlertBefore); // kept on this PC

        await service.DeleteAsync(milk);
        Assert.Contains(env.Http.Requests, r => r.Method == "DELETE" && r.Url.EndsWith("/lists/L1/tasks/t1"));
        Assert.Empty(env.Store.LoadAlerts());
    }

    // ---------- iCloud ----------

    private const string Cal = "https://p01-caldav.icloud.com/123/calendars/home/";

    private static Dictionary<string, string> FakeICloud(TestEnv env)
    {
        var files = new Dictionary<string, string>();
        env.Ctx.Settings.ICloudAppleId = "me@icloud.com";
        env.Ctx.Secrets.ICloudPassword = "pw";
        string Ms(string inner) => $"<?xml version=\"1.0\"?><d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">{inner}</d:multistatus>";
        string Resp(string href, string props) =>
            $"<d:response><d:href>{href}</d:href><d:propstat><d:prop>{props}</d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>";
        env.Http.Handle = (req, body) =>
        {
            string url = req.RequestUri!.ToString();
            switch (req.Method.Method)
            {
                case "PROPFIND" when url == ICloudSource.Base:
                    return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/", "<d:current-user-principal><d:href>/123/principal/</d:href></d:current-user-principal>")));
                case "PROPFIND" when url.EndsWith("/principal/"):
                    return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/123/principal/", "<c:calendar-home-set><d:href>/123/calendars/</d:href></c:calendar-home-set>")));
                case "PROPFIND":
                    return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/123/calendars/home/",
                        "<d:displayname>Home</d:displayname><c:supported-calendar-component-set><c:comp name=\"VEVENT\"/></c:supported-calendar-component-set>")));
                case "REPORT":
                    return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(string.Concat(files.Where(f => body.Contains("text-match")).Select(f =>
                        Resp(new Uri(f.Key).AbsolutePath, $"<c:calendar-data>{System.Security.SecurityElement.Escape(f.Value)}</c:calendar-data>")))));
                case "PUT":
                    files[url] = body;
                    return new HttpResponseMessage(HttpStatusCode.Created);
                case "GET" when files.ContainsKey(url):
                    var r = FakeHttp.Text(HttpStatusCode.OK, files[url], "text/calendar");
                    r.Headers.TryAddWithoutValidation("ETag", "\"e1\"");
                    return r;
                case "DELETE" when files.Remove(url):
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        return files;
    }

    [Fact]
    public async Task ICloudRepeatAlertEditTickAndDelete()
    {
        using var env = new TestEnv();
        var files = FakeICloud(env);
        var service = new ReminderService(env.Ctx);
        var made = (await service.AddAsync("Bins", new When(new DateTime(2026, 11, 16, 19, 0, 0), false), "", null, default, Repeat.Weekly, 30)).Item;
        Assert.Contains("RRULE:FREQ=WEEKLY", files[made.Id]);

        var read = (await service.RefreshAsync()).Items.Single(i => i.Kind == ItemKind.Reminder);
        Assert.Equal((Repeat.Weekly, (int?)30), (read.Repeat, read.AlertBefore));

        var next = (await service.SetDoneAsync(read, true)).Next!;
        Assert.Equal(new DateTime(2026, 11, 23, 19, 0, 0), next.When);
        Assert.Contains("TRIGGER:-PT30M", files[made.Id]); // still alerts, now next week
        Assert.Equal("\"e1\"", env.Http.Requests.Last(r => r.Method == "PUT").Headers["If-Match"]);

        await service.UpdateAsync(next, new ReminderEdit("Bins and recycling", new When(new DateTime(2026, 11, 23, 18, 0, 0), false), "", Repeat.None, null));
        var ev = Ics.ParseEvents(files[made.Id]).Single();
        Assert.Equal("Bins and recycling", ev.Summary);
        Assert.Null(ev.Rrule);

        await service.DeleteAsync(next);
        Assert.Empty(files);
        Assert.Equal("\"e1\"", env.Http.Requests.Last(r => r.Method == "DELETE").Headers["If-Match"]);
    }

    [Fact]
    public async Task NeverEditsOrDeletesEventsItDidntMake()
    {
        using var env = new TestEnv();
        var files = FakeICloud(env);
        files[Cal + "work.ics"] = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:work-1\r\nSUMMARY:Shift\r\nDTSTART:20261117T090000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var item = new Item { Source = SourceIds.ICloud, Id = Cal + "work.ics", Kind = ItemKind.Reminder, CanComplete = true, Title = "Shift" };
        var service = new ReminderService(env.Ctx);
        await Assert.ThrowsAsync<UserError>(() => service.DeleteAsync(item));
        await Assert.ThrowsAsync<UserError>(() => service.UpdateAsync(item, new ReminderEdit("x", new When(Monday10, false), "")));
        Assert.True(files.ContainsKey(Cal + "work.ics"));
        Assert.DoesNotContain(env.Http.Requests, r => r.Method is "DELETE" or "PUT");
    }

    // ---------- command line ----------

    private static async Task<(int Code, string Out, string Err)> Run(TestEnv env, params string[] args)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        int code = await Reminders.Cli.Program.Run(args, output, errors, env.Store, () => env.Now);
        return (code, output.ToString(), errors.ToString());
    }

    [Fact]
    public async Task CommandLineRepeatAlertEditDelete()
    {
        using var env = new TestEnv();
        var (code, output, _) = await Run(env, "add", "Bins out", "--at", "mon 7pm", "--repeat", "weekly", "--alert", "30m");
        Assert.Equal(0, code);
        Assert.Contains("every week, alert 30 min before", output);

        (code, output, _) = await Run(env, "list");
        Assert.Contains("repeats weekly", output);

        (code, output, _) = await Run(env, "edit", "bins", "--title", "Bins and recycling", "--alert", "none");
        Assert.Equal(0, code);
        Assert.Contains("Changed \"Bins and recycling\"", output);
        Assert.Equal(Alerts.None, Assert.Single(env.Store.LoadLocal()).AlertBefore);

        var nothing = await Assert.ThrowsAsync<UserError>(() => Run(env, "edit", "bins"));
        Assert.Contains("Nothing to change", nothing.Message);

        (code, output, _) = await Run(env, "done", "bins");
        Assert.Contains("Next:", output);

        (code, output, _) = await Run(env, "delete", "bins");
        Assert.Equal(0, code);
        Assert.Empty(env.Store.LoadLocal());
    }
}
