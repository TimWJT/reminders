using System.Net;
using Reminders.Core;
using Reminders.Core.Sources;
using Xunit;

namespace Reminders.Tests;

/// <summary>Checks for the problems found in the 16 Nov 2026 audit (AUDIT-REPORT.md).</summary>
public class AuditFixTests
{
    // ---------- dates [M1], [N4] ----------

    [Fact]
    public void NextWeekdayIsNeverToday()
    {
        var mondayEarly = new DateTime(2026, 11, 16, 4, 0, 0);
        Assert.Equal(new DateTime(2026, 11, 23, 9, 30, 0), WhenParser.Parse("next mon 9:30am", mondayEarly).At);
        Assert.Equal(new DateTime(2026, 11, 16, 9, 30, 0), WhenParser.Parse("mon 9:30am", mondayEarly).At);
    }

    [Theory]
    [InlineData("at 5 p.m.", 17, 0)]
    [InlineData("5 p.m", 17, 0)]
    [InlineData("11 a.m.", 11, 0)]
    [InlineData("3.30 p.m.", 15, 30)]
    [InlineData("5 p.m. tomorrow", 17, 0)]
    public void DottedAmPm(string text, int h, int m)
    {
        var w = WhenParser.Parse(text, new DateTime(2026, 11, 16, 10, 0, 0));
        Assert.False(w.AllDay);
        Assert.Equal(new TimeSpan(h, m, 0), w.At.TimeOfDay);
    }

    [Theory]
    [InlineData("3 april", 2027, 4, 3)]
    [InlineData("1 aug", 2027, 8, 1)]
    [InlineData("apr 3", 2027, 4, 3)]
    public void MonthNamesStartingWithAOrPAreStillDates(string text, int y, int mo, int d)
    {
        var w = WhenParser.Parse(text, new DateTime(2026, 11, 16, 10, 0, 0));
        Assert.True(w.AllDay);
        Assert.Equal(new DateTime(y, mo, d), w.At);
    }

    [Fact]
    public void LeapDayLooksAhead()
    {
        Assert.Equal(new DateTime(2028, 2, 29), WhenParser.Parse("29 feb", new DateTime(2027, 12, 10, 10, 0, 0)).At);
        Assert.Equal(new DateTime(2028, 2, 29), WhenParser.Parse("29 feb", new DateTime(2026, 11, 16, 10, 0, 0)).At);
        Assert.False(WhenParser.TryParse("29 feb 2027", new DateTime(2026, 11, 16), out _, out _));
    }

    // ---------- notifications [M2] ----------

    [Fact]
    public void LongDeadlineWarningIsSentOnce()
    {
        var s = new NotifySettings { DeadlineHoursBefore = 160, MorningSummary = false, Overdue = false };
        var st = new AppState();
        var start = new DateTime(2026, 11, 16, 10, 0, 0);
        var essay = new Item { Source = SourceIds.Canvas, Id = "e", Title = "Essay", Kind = ItemKind.Deadline, CanComplete = true,
                               When = start.AddDays(6), ListName = "ENG101" };
        int warnings = 0;
        for (var t = start; t < essay.When; t = t.AddMinutes(30))
            warnings += Notifier.Check(new[] { essay }, t, s, st).Count(n => n.Title.StartsWith("Due"));
        Assert.Equal(1, warnings);
    }

    [Fact]
    public void MorningSummaryDoesNotCountEarlyItemsTwice()
    {
        var at8 = new DateTime(2026, 11, 16, 8, 0, 0);
        var early = new Item { Source = SourceIds.Local, Id = "a", Title = "Pills", When = at8.AddHours(-1), CanComplete = true };
        var later = new Item { Source = SourceIds.Local, Id = "b", Title = "Call", When = at8.AddHours(5), CanComplete = true };
        var note = Notifier.Check(new[] { early, later }, at8, new NotifySettings(), new AppState()).First();
        Assert.Equal("1 thing today", note.Title);
        Assert.DoesNotContain("Pills", note.Body);
        Assert.Contains("Overdue: 1", note.Body);
    }

    // ---------- files [H3] ----------

    [Fact]
    public async Task DamagedLocalListIsKeptAsideNotLost()
    {
        using var env = new TestEnv();
        File.WriteAllText(env.Store.PathOf("local.json"), "[{ this is not json");
        await new LocalSource().AddAsync(env.Ctx, null, new NewItem("New one", null, ""), default);
        var kept = Directory.GetFiles(env.Dir, "local.json.broken-*");
        Assert.Single(kept);
        Assert.Contains("this is not json", File.ReadAllText(kept[0]));
        Assert.Empty(Directory.GetFiles(env.Dir, "*.tmp"));
    }

    [Fact]
    public async Task LockedLocalListIsAnErrorNotAWipe()
    {
        using var env = new TestEnv();
        var src = new LocalSource();
        await src.AddAsync(env.Ctx, null, new NewItem("Keep me", null, ""), default);
        using (new FileStream(env.Store.PathOf("local.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAsync<UserError>(() => src.AddAsync(env.Ctx, null, new NewItem("Second", null, ""), default));
        Assert.Contains(env.Store.LoadLocal(), i => i.Title == "Keep me");
    }

    [Fact]
    public async Task ManyWritersAtOnceLoseNothing()
    {
        using var env = new TestEnv();
        // Two separate Store objects on one folder stand in for the tray app and the command line.
        var other = new SourceContext { Store = new Store(env.Dir), Settings = new(), Secrets = new(), Http = new HttpClient(env.Http) };
        var src = new LocalSource();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(n => Task.Run(() =>
            src.AddAsync(n % 2 == 0 ? env.Ctx : other, null, new NewItem("Item " + n, null, ""), default))));
        Assert.Equal(40, env.Store.LoadLocal().Count);
        Assert.Empty(Directory.GetFiles(env.Dir, "*.tmp"));
    }

    // ---------- Google [M3] ----------

    private static void Connect(TestEnv env)
    {
        env.Ctx.Settings.GoogleClientId = "id.apps.googleusercontent.com";
        env.Ctx.Secrets.GoogleClientSecret = "secret";
        env.Ctx.Secrets.GoogleRefreshToken = "refresh";
        env.Ctx.Secrets.GoogleAccessToken = "revoked";
        env.Ctx.Secrets.GoogleExpiresUtc = DateTime.UtcNow.AddMinutes(30);
    }

    [Fact]
    public async Task RevokedAccessTokenIsReplacedOnce()
    {
        using var env = new TestEnv();
        Connect(env);
        env.Http.Handle = (req, _) => req.RequestUri!.ToString() switch
        {
            Google.TokenUrl => FakeHttp.Json("{\"access_token\":\"fresh\",\"expires_in\":\"3600\"}"),
            _ when req.Headers.Authorization?.Parameter == "revoked" => FakeHttp.Json("{\"error\":{\"message\":\"Invalid Credentials\"}}", HttpStatusCode.Unauthorized),
            var u when u.Contains("/users/@me/lists") => FakeHttp.Json("{\"items\":[{\"id\":\"L1\",\"title\":\"My Tasks\"}]}"),
            _ => FakeHttp.Json("{\"items\":[]}"),
        };
        var result = await new GoogleTasksSource().FetchAsync(env.Ctx, default);
        Assert.Single(result.Lists);
        Assert.Single(env.Http.Requests, r => r.Url == Google.TokenUrl);
        Assert.Equal("fresh", env.Ctx.Secrets.GoogleAccessToken);
    }

    [Fact]
    public async Task CalendarFollowsPagesAndSkipsABrokenCalendar()
    {
        using var env = new TestEnv();
        Connect(env);
        env.Ctx.Secrets.GoogleAccessToken = "tok";
        env.Http.Handle = (req, _) => req.RequestUri!.ToString() switch
        {
            var u when u.Contains("/calendarList") && !u.Contains("pageToken") => FakeHttp.Json(
                "{\"items\":[{\"id\":\"a\",\"summary\":\"A\",\"primary\":true}],\"nextPageToken\":\"p2\"}"),
            var u when u.Contains("/calendarList") => FakeHttp.Json("{\"items\":[{\"id\":\"broken\",\"summary\":\"Broken\",\"selected\":true}]}"),
            var u when u.Contains("/calendars/broken/") => FakeHttp.Json("{\"error\":{\"message\":\"Not Found\"}}", HttpStatusCode.NotFound),
            var u when u.Contains("/calendars/a/events") && !u.Contains("pageToken") => FakeHttp.Json(
                "{\"items\":[{\"id\":\"1\",\"summary\":\"First\",\"start\":{\"date\":\"2026-11-18\"}}],\"nextPageToken\":\"e2\"}"),
            var u when u.Contains("/calendars/a/events") => FakeHttp.Json(
                "{\"items\":[{\"id\":\"2\",\"summary\":\"Second\",\"start\":{\"date\":\"2026-11-19\"}}]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
        var result = await new GoogleCalendarSource().FetchAsync(env.Ctx, default);
        Assert.Equal(2, result.Lists.Count);
        Assert.Equal(new[] { "First", "Second" }, result.Items.Select(i => i.Title).OrderBy(t => t));
    }

    // ---------- iCloud [M4] ----------

    private const string Home = "https://p01-caldav.icloud.com/123/calendars/";

    private static string Ms(string inner) =>
        $"<?xml version=\"1.0\"?><d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">{inner}</d:multistatus>";

    private static string Resp(string href, string props) =>
        $"<d:response><d:href>{href}</d:href><d:propstat><d:prop>{props}</d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>";

    private const string Vevent = "<c:supported-calendar-component-set><c:comp name=\"VEVENT\"/></c:supported-calendar-component-set>";

    private static void FakeICloud(TestEnv env, string eventsIcs)
    {
        env.Ctx.Settings.ICloudAppleId = "me@icloud.com";
        env.Ctx.Secrets.ICloudPassword = "pw";
        env.Http.Handle = (req, body) =>
        {
            string url = req.RequestUri!.ToString();
            if (req.Method.Method == "PROPFIND" && url == ICloudSource.Base)
                return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/", "<d:current-user-principal><d:href>/123/principal/</d:href></d:current-user-principal>")));
            if (req.Method.Method == "PROPFIND" && url.EndsWith("/principal/"))
                return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/123/principal/", $"<c:calendar-home-set><d:href>{Home}</d:href></c:calendar-home-set>")));
            if (req.Method.Method == "PROPFIND" && url == Home)
                return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(
                    Resp("/123/calendars/home/", "<d:displayname>Home</d:displayname>" + Vevent +
                         "<d:current-user-privilege-set><d:privilege><d:read/></d:privilege><d:privilege><d:write/></d:privilege></d:current-user-privilege-set>") +
                    Resp("/123/calendars/shared/", "<d:displayname>Shared</d:displayname>" + Vevent +
                         "<d:current-user-privilege-set><d:privilege><d:read/></d:privilege></d:current-user-privilege-set>")));
            if (req.Method.Method == "REPORT" && url.EndsWith("/shared/") && body.Contains("text-match"))
                return new HttpResponseMessage(HttpStatusCode.Forbidden); // read-only calendars may refuse; must not break the rest
            if (req.Method.Method == "REPORT" && url.EndsWith("/home/") && !body.Contains("text-match"))
                return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/123/calendars/home/trip.ics",
                    $"<c:calendar-data>{System.Security.SecurityElement.Escape(eventsIcs)}</c:calendar-data>")));
            if (req.Method.Method == "REPORT")
                return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(""));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
    }

    [Fact]
    public async Task ReadOnlyCalendarIsNotATargetAndDoesNotBreakSync()
    {
        using var env = new TestEnv();
        FakeICloud(env, "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n");
        var src = new ICloudSource();
        var result = await src.FetchAsync(env.Ctx, default);
        Assert.True(result.Lists.Single(l => l.Name == "Home").Writable);
        Assert.False(result.Lists.Single(l => l.Name == "Shared").Writable);
        Assert.Equal("Home", ICloudSource.PickDefault(env.Ctx, result.Lists.OrderByDescending(l => l.Name).ToList()).Name);
        var err = await Assert.ThrowsAsync<UserError>(() => src.AddAsync(env.Ctx, Home + "shared/",
            new NewItem("x", new When(new DateTime(2026, 11, 20), true), ""), default));
        Assert.Contains("read only", err.Message);
    }

    [Fact]
    public async Task OngoingMultiDayEventStillShows()
    {
        using var env = new TestEnv();
        string ics = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:trip\r\nSUMMARY:Trip\r\nDTSTART;VALUE=DATE:20261115\r\nDTEND;VALUE=DATE:20261118\r\nEND:VEVENT\r\n" +
                     "BEGIN:VEVENT\r\nUID:old\r\nSUMMARY:Long gone\r\nDTSTART;VALUE=DATE:20250101\r\nDTEND;VALUE=DATE:20250102\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        FakeICloud(env, ics);
        var result = await new ICloudSource().FetchAsync(env.Ctx, default);
        Assert.Equal("Trip", Assert.Single(result.Items).Title);
    }

    [Fact]
    public void CancelledRemindersAreParsedAsCancelled()
    {
        var ev = Ics.ParseEvents("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:reminders-1\r\nSUMMARY:x\r\nSTATUS:CANCELLED\r\nEND:VEVENT\r\nEND:VCALENDAR").Single();
        Assert.True(ev.Cancelled);
    }

    // ---------- small things [L2], [L3] ----------

    [Fact]
    public async Task UnknownOptionIsRefusedNotAddedToTheTitle()
    {
        using var env = new TestEnv();
        var err = await Assert.ThrowsAsync<UserError>(() =>
            Reminders.Cli.Program.Run(new[] { "add", "Call John", "--nots", "abc" }, TextWriter.Null, TextWriter.Null, env.Store));
        Assert.Contains("--nots", err.Message);
        Assert.Empty(env.Store.LoadLocal());

        var output = new StringWriter();
        Assert.Equal(0, await Reminders.Cli.Program.Run(new[] { "add", "-h" }, output, TextWriter.Null, env.Store));
        Assert.Contains("--no-date", output.ToString());
        Assert.Empty(env.Store.LoadLocal());
    }

    [Theory]
    [InlineData(0, 0, "PT0S")]
    [InlineData(9, 0, "PT9H")]
    [InlineData(8, 30, "PT8H30M")]
    [InlineData(0, 0.5, "PT0S")]
    [InlineData(25, 0, "P1DT1H")]
    public void AlertOffsets(int hours, double minutes, string expected) =>
        Assert.Equal(expected, Ics.Trigger(TimeSpan.FromHours(hours) + TimeSpan.FromMinutes(minutes)));

    // ---------- v2.1.0 audit fixes ----------

    [Fact]
    public void MonthlyAndYearlyRepeatsPreserveAnchorDay()
    {
        var jan31 = new DateTime(2026, 1, 31, 9, 0, 0);
        Assert.Equal(new DateTime(2026, 11, 30, 9, 0, 0), Repeats.Advance(jan31, false, Repeat.Monthly, new DateTime(2026, 11, 17, 10, 0, 0)));
        Assert.Equal(new DateTime(2026, 12, 31, 9, 0, 0), Repeats.Advance(jan31, false, Repeat.Monthly, new DateTime(2026, 12, 1, 10, 0, 0)));

        var leap = new DateTime(2024, 2, 29, 9, 0, 0);
        Assert.Equal(new DateTime(2028, 2, 29, 9, 0, 0), Repeats.Advance(leap, false, Repeat.Yearly, new DateTime(2027, 3, 1, 10, 0, 0)));
    }

    [Fact]
    public void OccurrencesFastForwardsBeyond1000Steps()
    {
        var start = new DateTime(2020, 1, 1, 9, 0, 0);
        var from = new DateTime(2026, 11, 16, 0, 0, 0); // Monday, > 2,500 days later
        var to = from.AddDays(7);

        var daily = Repeats.Occurrences(start, Repeat.Daily, from, to).ToList();
        Assert.Equal(7, daily.Count);
        Assert.Equal(new DateTime(2026, 11, 16, 9, 0, 0), daily[0]);

        var weekdays = Repeats.Occurrences(start, Repeat.Weekdays, from, to).ToList();
        Assert.Equal(5, weekdays.Count);
        Assert.Equal(new DateTime(2026, 11, 16, 9, 0, 0), weekdays[0]);
    }

    [Theory]
    [InlineData("99999999999m")]
    [InlineData("2000000d")]
    [InlineData("1000000h")]
    public void AlertsParseRejectsOverflowAsUserError(string text)
    {
        Assert.Throws<UserError>(() => Alerts.Parse(text));
    }

    [Theory]
    [InlineData("in 99999999 days")]
    [InlineData("in 99999999 months")]
    [InlineData("in 999999999 minutes")]
    public void WhenParserRejectsHugeRelativeOffsets(string text)
    {
        Assert.False(WhenParser.TryParse(text, new DateTime(2026, 11, 16, 10, 0, 0), out _, out var err));
        Assert.NotEmpty(err);
    }

    [Fact]
    public void RepeatingTimedIcsUsesFloatingLocalTimeAndRoundTrips()
    {
        var when = new DateTime(2026, 11, 16, 19, 0, 0);
        string ics = Ics.BuildReminder("Bins", when, false, "", TimeSpan.FromHours(9), "reminders-tz",
            DateTime.UtcNow, Repeat.Weekly, 30, done: false);
        Assert.Contains("DTSTART:20261116T190000\r\n", ics);
        Assert.Contains("DTEND:20261116T191500\r\n", ics);
        Assert.DoesNotContain("TZID=", ics);
        var ev = Assert.Single(Ics.ParseEvents(ics));
        Assert.Equal(when, ev.Start);
        Assert.Equal(Repeat.Weekly, Repeats.FromRRule(ev.Rrule));
    }

    [Fact]
    public void SnoozeDoesNotRefireAfterRepeatingItemAdvances()
    {
        var now = new DateTime(2026, 11, 16, 10, 0, 0);
        var item = new Item { Source = SourceIds.Local, Id = "r1", Title = "Bins", When = now, CanComplete = true, Repeat = Repeat.Weekly };
        var st = new AppState { LastSummary = now, LastNag = now };
        st.Snoozed[item.Key] = now.AddMinutes(10);
        st.SnoozedWhen[item.Key] = now.Ticks;

        // Simulate CLI completing the repeating reminder (same Key, advanced When).
        item.When = now.AddDays(7);
        var notes = Notifier.Check(new[] { item }, now.AddMinutes(10), new NotifySettings(), st);
        Assert.Empty(notes);
        Assert.Empty(st.Snoozed);
        Assert.Empty(st.SnoozedWhen);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    public async Task CliRejectsInvalidDays(string days)
    {
        using var env = new TestEnv();
        var err = await Assert.ThrowsAsync<UserError>(() =>
            Reminders.Cli.Program.Run(new[] { "list", "--days", days }, TextWriter.Null, TextWriter.Null, env.Store));
        Assert.Contains("--days", err.Message);
    }

    [Fact]
    public async Task GoogleTokenRequestRefusesOffHostRedirect()
    {
        using var env = new TestEnv();
        Connect(env);
        env.Ctx.Secrets.GoogleAccessToken = null;
        env.Http.Handle = (_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Redirect);
            r.Headers.Location = new Uri("https://evil.example.com/steal");
            return r;
        };
        var err = await Assert.ThrowsAsync<UserError>(() => Google.AccessTokenAsync(env.Ctx, default));
        Assert.Contains("unexpected address", err.Message);
        Assert.DoesNotContain(env.Http.Requests, r => r.Url.Contains("evil.example.com"));
    }

    [Fact]
    public async Task ICloudHomeReportsHttpErrorStatus()
    {
        using var env = new TestEnv();
        env.Ctx.Settings.ICloudAppleId = "me@icloud.com";
        env.Ctx.Secrets.ICloudPassword = "pw";
        env.Http.Handle = (_, _) => FakeHttp.Text(HttpStatusCode.ServiceUnavailable, "<html>Busy</html>", "text/html");
        var err = await Assert.ThrowsAsync<UserError>(() => new ICloudSource().CalendarsAsync(env.Ctx, default));
        Assert.Contains("503", err.Message);
    }

    [Fact]
    public void LoadSecretsStrictThrowsOnCorruptAndReturnsEmptyWhenMissing()
    {
        using var env = new TestEnv();
        Assert.Null(env.Store.LoadSecrets(strict: true).ICloudPassword);

        File.WriteAllBytes(env.Store.PathOf("secrets.dat"), new byte[] { 1, 2, 3, 4, 5 });
        Assert.Throws<UserError>(() => env.Store.LoadSecrets(strict: true));
        Assert.Single(Directory.GetFiles(env.Dir, "secrets.dat.broken-*"));
    }

    [Fact]
    public async Task SequentialMonthlyTickOffsPreserveAnchorDay()
    {
        using var env = new TestEnv();
        env.Now = new DateTime(2026, 1, 31, 10, 0, 0);
        var service = new ReminderService(env.Ctx);
        var added = (await service.AddAsync("Rent", new When(new DateTime(2026, 1, 31, 9, 0, 0), false), "", null, default, Repeat.Monthly)).Item;

        // Tick off Jan 31 -> Feb 28
        var feb = (await service.SetDoneAsync(added, true)).Next!;
        Assert.Equal(new DateTime(2026, 2, 28, 9, 0, 0), feb.When);

        // Tick off Feb 28 -> Mar 31 (anchor day 31 preserved)
        env.Now = new DateTime(2026, 2, 28, 10, 0, 0);
        var mar = (await service.SetDoneAsync(feb, true)).Next!;
        Assert.Equal(new DateTime(2026, 3, 31, 9, 0, 0), mar.When);

        // Deleting cleans up anchors.json
        await service.DeleteAsync(mar);
        Assert.Empty(env.Store.LoadAnchors());
    }

    [Fact]
    public async Task StaleAnchorIsDroppedWhenDateWasMovedElsewhere()
    {
        using var env = new TestEnv();
        env.Now = new DateTime(2026, 1, 31, 10, 0, 0);
        var service = new ReminderService(env.Ctx);
        var added = (await service.AddAsync("Rent", new When(new DateTime(2026, 1, 31, 9, 0, 0), false), "", null, default, Repeat.Monthly)).Item;
        var feb = (await service.SetDoneAsync(added, true)).Next!;
        Assert.Single(env.Store.LoadAnchors());

        // Moved to the 15th on another device: the 31st anchor must not pull it back.
        feb.When = new DateTime(2026, 2, 15, 9, 0, 0);
        env.Now = new DateTime(2026, 2, 15, 10, 0, 0);
        var mar = (await service.SetDoneAsync(feb, true)).Next!;
        Assert.Equal(new DateTime(2026, 3, 15, 9, 0, 0), mar.When);
        Assert.Empty(env.Store.LoadAnchors());
    }

    [Fact]
    public void AnchorFitsOnlyItsDayOrAShorterMonthsLastDay()
    {
        Assert.True(ReminderService.AnchorFits(new DateTime(2026, 2, 28), Repeat.Monthly, 31));
        Assert.True(ReminderService.AnchorFits(new DateTime(2026, 3, 31), Repeat.Monthly, 31));
        Assert.False(ReminderService.AnchorFits(new DateTime(2026, 3, 30), Repeat.Monthly, 31));
        Assert.False(ReminderService.AnchorFits(new DateTime(2026, 2, 15), Repeat.Monthly, 31));
        Assert.True(ReminderService.AnchorFits(new DateTime(2027, 2, 28), Repeat.Yearly, 29));
        Assert.False(ReminderService.AnchorFits(new DateTime(2027, 3, 1), Repeat.Yearly, 29));
    }

    // ---------- R2: refresh vs tick-off ----------

    [Fact]
    public void RefreshInsideAChangeWaitsAndRunsWhenItEnds()
    {
        var gate = new Reminders.App.MutationGate();
        gate.Begin();                              // tick off starts, network call in flight
        long before = gate.Version;                // refresh starts...
        Assert.Equal(Reminders.App.MutationGate.Verdict.Wait, gate.AfterRead(before)); // ...and ends inside it
        Assert.True(gate.End());                   // the held-back refresh runs now
        Assert.False(gate.Busy);
    }

    [Fact]
    public void RefreshThatOverlapsAChangeReadsAgain()
    {
        var gate = new Reminders.App.MutationGate();
        long before = gate.Version;                // refresh starts
        gate.Begin();                              // change starts and ends meanwhile
        Assert.False(gate.End());                  // no refresh was held back
        Assert.Equal(Reminders.App.MutationGate.Verdict.ReadAgain, gate.AfterRead(before));
        Assert.Equal(Reminders.App.MutationGate.Verdict.Show, gate.AfterRead(gate.Version));
    }

    [Fact]
    public void HeldRefreshWaitsForTheLastOfSeveralChanges()
    {
        var gate = new Reminders.App.MutationGate();
        gate.Begin();
        gate.Begin();
        Assert.Equal(Reminders.App.MutationGate.Verdict.Wait, gate.AfterRead(gate.Version));
        Assert.False(gate.End());
        Assert.True(gate.End());
        Assert.Equal(Reminders.App.MutationGate.Verdict.Show, gate.AfterRead(gate.Version));
    }

    [Fact]
    public async Task TickedOffRepeatComesBackOnlyOnItsNextDate()
    {
        using var env = new TestEnv();
        var service = new ReminderService(env.Ctx);
        var bins = (await service.AddAsync("Bins", new When(env.Now.AddHours(-1), false), "", null, default, Repeat.Weekly)).Item;
        var next = (await service.SetDoneAsync(bins, true)).Next!;
        Assert.Equal(bins.Key, next.Key);         // same key: Replace(item, next) must swap, not add
        var snap = await service.RefreshAsync();
        var only = Assert.Single(snap.Items, i => i.Key == bins.Key);
        Assert.Equal(env.Now.AddHours(-1).AddDays(7), only.When);
        Assert.Empty(Notifier.Check(snap.Items, env.Now, new NotifySettings { MorningSummary = false }, new AppState()));
    }

    // ---------- R5: one broken iCloud calendar ----------

    /// <summary>Two writable calendars, Home and Work; <paramref name="broken"/> answers 500 to every read.</summary>
    private static void FakeTwoCalendars(TestEnv env, string broken, bool eventsOnly = false)
    {
        env.Ctx.Settings.ICloudAppleId = "me@icloud.com";
        env.Ctx.Secrets.ICloudPassword = "pw";
        string Reminder(string uid, string title) => System.Security.SecurityElement.Escape(
            $"BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:{Ics.UidPrefix}{uid}\r\nSUMMARY:{title}\r\nDTSTART:20261120T090000\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n");
        env.Http.Handle = (req, body) =>
        {
            string url = req.RequestUri!.ToString();
            string m = req.Method.Method;
            if (m == "PROPFIND" && url == ICloudSource.Base)
                return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/", "<d:current-user-principal><d:href>/123/principal/</d:href></d:current-user-principal>")));
            if (m == "PROPFIND" && url.EndsWith("/principal/"))
                return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/123/principal/", $"<c:calendar-home-set><d:href>{Home}</d:href></c:calendar-home-set>")));
            if (m == "PROPFIND" && url == Home)
                return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(
                    Resp("/123/calendars/home/", "<d:displayname>Home</d:displayname>" + Vevent) +
                    Resp("/123/calendars/work/", "<d:displayname>Work</d:displayname>" + Vevent)));
            bool isEvents = body.Contains("<c:expand");
            if (m == "REPORT" && url.EndsWith($"/{broken}/") && (isEvents || !eventsOnly))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (m == "REPORT" && !isEvents && url.EndsWith("/home/"))
                return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/123/calendars/home/a.ics", $"<c:calendar-data>{Reminder("a", "Home thing")}</c:calendar-data>")));
            if (m == "REPORT" && !isEvents && url.EndsWith("/work/"))
                return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/123/calendars/work/b.ics", $"<c:calendar-data>{Reminder("b", "Work thing")}</c:calendar-data>")));
            if (m == "REPORT") return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(""));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
    }

    [Fact]
    public async Task BrokenCalendarIsReportedAndOthersStillUpdate()
    {
        using var env = new TestEnv();
        FakeTwoCalendars(env, broken: "work");
        var service = new ReminderService(env.Ctx, new ISource[] { new ICloudSource() });
        var snap = await service.RefreshAsync();
        Assert.Contains("\"Work\"", snap.Errors[SourceIds.ICloud]);
        Assert.Equal("Home thing", Assert.Single(snap.Items).Title);
        Assert.Equal("Work", Assert.Single(snap.FailedLists!).Name);
        Assert.Equal(2, snap.Lists.Count);
    }

    [Fact]
    public async Task BrokenCalendarKeepsItsItemsFromLastTime()
    {
        using var env = new TestEnv();
        FakeTwoCalendars(env, broken: "none");
        var service = new ReminderService(env.Ctx, new ISource[] { new ICloudSource() });
        var before = await service.RefreshAsync();
        Assert.Equal(2, before.Items.Count);

        FakeTwoCalendars(env, broken: "work");
        var merged = ReminderService.KeepFailed(before, await service.RefreshAsync());
        Assert.Equal(new[] { "Home thing", "Work thing" }, merged.Items.Select(i => i.Title).OrderBy(t => t));
        Assert.True(merged.Errors.ContainsKey(SourceIds.ICloud));
        Assert.Equal(2, merged.Lists.Count); // lists aren't doubled
    }

    [Fact]
    public async Task EveryCalendarBrokenIsAWholeSourceError()
    {
        using var env = new TestEnv();
        FakeTwoCalendars(env, broken: "none");
        var service = new ReminderService(env.Ctx, new ISource[] { new ICloudSource() });
        var before = await service.RefreshAsync();
        var inner = env.Http.Handle;
        env.Http.Handle = (req, body) => req.Method.Method == "REPORT" ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : inner(req, body);
        var fresh = await service.RefreshAsync();
        Assert.Empty(fresh.Items);
        Assert.Empty(fresh.FailedLists!);
        var merged = ReminderService.KeepFailed(before, fresh);
        Assert.Equal(2, merged.Items.Count);
        Assert.Equal(2, merged.Lists.Count);
    }

    [Fact]
    public async Task EventReadFailureIsReportedNotSilent()
    {
        using var env = new TestEnv();
        env.Ctx.Settings.ShowICloudEvents = true;
        FakeTwoCalendars(env, broken: "work", eventsOnly: true);
        var snap = await new ReminderService(env.Ctx, new ISource[] { new ICloudSource() }).RefreshAsync();
        Assert.Contains("events in \"Work\"", snap.Errors[SourceIds.ICloud]);
        Assert.Equal("Home thing", Assert.Single(snap.Items).Title);
    }

    [Fact]
    public void LockedSecretsAreNeverOverwrittenWithAnEmptySet()
    {
        using var env = new TestEnv();
        env.Store.SaveSecrets(new Secrets { ICloudPassword = "pw", GoogleRefreshToken = "rt" });
        string path = env.Store.PathOf("secrets.dat");
        byte[] before = File.ReadAllBytes(path);

        Secrets locked;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            locked = env.Store.LoadSecrets();
            Assert.True(locked.Unreadable);

            // Reload keeps the logins already in memory instead of swapping in the empty set.
            env.Ctx.Secrets = new Secrets { ICloudPassword = "pw", GoogleRefreshToken = "rt" };
            env.Ctx.Reload();
            Assert.Equal("pw", env.Ctx.Secrets.ICloudPassword);
        }

        // Started while locked: a later save (e.g. Disconnect) is refused, not written over the real file.
        Assert.Throws<UserError>(() => env.Store.SaveSecrets(locked));
        env.Ctx.Secrets = locked;
        Assert.Throws<UserError>(() => Google.Disconnect(env.Ctx));
        Assert.Equal(before, File.ReadAllBytes(path));
        // ...and the real logins are picked up for the next try.
        Assert.Equal("pw", env.Ctx.Secrets.ICloudPassword);
    }
}
