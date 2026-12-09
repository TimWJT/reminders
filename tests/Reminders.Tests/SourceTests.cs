using System.Net;
using Reminders.Core;
using Reminders.Core.Sources;
using Xunit;

namespace Reminders.Tests;

public class ICloudTests
{
    private const string Principal = "https://p01-caldav.icloud.com/123/principal/";
    private const string Home = "https://p01-caldav.icloud.com/123/calendars/";
    private const string Cal = "https://p01-caldav.icloud.com/123/calendars/home/";

    private static string Ms(string inner) => $"<?xml version=\"1.0\"?><d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">{inner}</d:multistatus>";

    private static string Resp(string href, string props) =>
        $"<d:response><d:href>{href}</d:href><d:propstat><d:prop>{props}</d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>";

    /// <summary>A small pretend iCloud: one "Home" calendar holding one reminder and one ordinary event.</summary>
    private static Dictionary<string, string> FakeICloud(TestEnv env, DateTime eventStart)
    {
        var files = new Dictionary<string, string>
        {
            [Cal + "reminders-1.ics"] = Ics.BuildReminder("Pay rent", new DateTime(2026, 11, 18, 9, 0, 0), false, "", TimeSpan.FromHours(9), "reminders-1", DateTime.UtcNow),
            [Cal + "work.ics"] = $"BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:work-1\r\nSUMMARY:Shift\r\nDTSTART:{Ics.UtcStamp(Ics.ToUtc(eventStart))}\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n",
        };
        env.Ctx.Settings.ICloudAppleId = "me@icloud.com";
        env.Ctx.Secrets.ICloudPassword = "abcd-efgh-ijkl-mnop";
        env.Http.Handle = (req, body) =>
        {
            string url = req.RequestUri!.ToString();
            if (req.Headers.Authorization?.Scheme != "Basic") return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            switch (req.Method.Method)
            {
                case "PROPFIND" when url == ICloudSource.Base:
                    return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp("/", $"<d:current-user-principal><d:href>{Principal}</d:href></d:current-user-principal>")));
                case "PROPFIND" when url == Principal:
                    return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(Resp(Principal, $"<c:calendar-home-set><d:href>{Home}</d:href></c:calendar-home-set>")));
                case "PROPFIND" when url == Home:
                    return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(
                        Resp("/123/calendars/", "<d:resourcetype><d:collection/></d:resourcetype>") +
                        Resp("/123/calendars/home/", "<d:displayname>Home</d:displayname><c:supported-calendar-component-set><c:comp name=\"VEVENT\"/></c:supported-calendar-component-set>") +
                        Resp("/123/calendars/tasks/", "<d:displayname>Old tasks</d:displayname><c:supported-calendar-component-set><c:comp name=\"VTODO\"/></c:supported-calendar-component-set>")));
                case "REPORT" when url == Cal:
                    bool byUid = body.Contains("text-match");
                    var matching = files.Where(f => byUid ? f.Value.Contains("UID:reminders-") : !f.Value.Contains("UID:reminders-"));
                    return FakeHttp.Text(HttpStatusCode.MultiStatus, Ms(string.Concat(matching.Select(f =>
                        Resp(new Uri(f.Key).AbsolutePath, $"<d:getetag>\"e1\"</d:getetag><c:calendar-data>{System.Security.SecurityElement.Escape(f.Value)}</c:calendar-data>")))));
                case "PUT" when url.StartsWith(Cal):
                    files[url] = body;
                    return new HttpResponseMessage(HttpStatusCode.Created);
                case "GET" when files.ContainsKey(url):
                    var r = FakeHttp.Text(HttpStatusCode.OK, files[url], "text/calendar");
                    r.Headers.TryAddWithoutValidation("ETag", "\"e1\"");
                    return r;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        return files;
    }

    [Fact]
    public async Task ReadsRemindersAndEventsButOnlyEventCalendars()
    {
        using var env = new TestEnv();
        FakeICloud(env, env.Now.AddDays(1));
        var result = await new ICloudSource().FetchAsync(env.Ctx, default);

        var cal = Assert.Single(result.Lists);
        Assert.Equal("Home", cal.Name);
        Assert.Equal(Cal, cal.Id);

        var reminder = Assert.Single(result.Items, i => i.Kind == ItemKind.Reminder);
        Assert.Equal("Pay rent", reminder.Title);
        Assert.True(reminder.CanComplete);
        Assert.Equal(new DateTime(2026, 11, 18, 9, 0, 0), reminder.When);

        var ev = Assert.Single(result.Items, i => i.Kind == ItemKind.Event);
        Assert.Equal("Shift", ev.Title);
        Assert.False(ev.CanComplete);
    }

    [Fact]
    public async Task AddsIntoTheCalendarAndTicksOff()
    {
        using var env = new TestEnv();
        var files = FakeICloud(env, env.Now.AddDays(1));
        var src = new ICloudSource();

        var made = await src.AddAsync(env.Ctx, null, new NewItem("Dentist", new When(new DateTime(2026, 11, 19, 14, 0, 0), false), "bring card"), default);
        Assert.StartsWith(Cal + "reminders-", made.Id);
        var put = env.Http.Requests.Last(r => r.Method == "PUT");
        Assert.Equal("*", put.Headers["If-None-Match"]);
        Assert.Contains("SUMMARY:Dentist", files[made.Id]);

        await src.SetDoneAsync(env.Ctx, made, true, default);
        Assert.Contains("SUMMARY:✓ Dentist", files[made.Id]);
        Assert.DoesNotContain("VALARM", files[made.Id]);
        Assert.Equal("\"e1\"", env.Http.Requests.Last(r => r.Method == "PUT").Headers["If-Match"]);

        // Ticked-off reminders drop out of the list.
        var after = await src.FetchAsync(env.Ctx, default);
        Assert.DoesNotContain(after.Items, i => i.Title == "Dentist");
    }

    [Fact]
    public async Task NeverTouchesEventsItDidntMake()
    {
        using var env = new TestEnv();
        FakeICloud(env, env.Now.AddDays(1));
        var item = new Item { Source = SourceIds.ICloud, Id = Cal + "work.ics", CanComplete = true };
        var err = await Assert.ThrowsAsync<UserError>(() => new ICloudSource().SetDoneAsync(env.Ctx, item, true, default));
        Assert.Contains("wasn't made by Reminders", err.Message);
        Assert.DoesNotContain(env.Http.Requests, r => r.Method == "PUT");
    }

    [Fact]
    public async Task NeedsADay()
    {
        using var env = new TestEnv();
        FakeICloud(env, env.Now);
        await Assert.ThrowsAsync<UserError>(() => new ICloudSource().AddAsync(env.Ctx, null, new NewItem("x", null, ""), default));
    }

    [Fact]
    public async Task RefusesToSendTheLoginElsewhere()
    {
        using var env = new TestEnv();
        FakeICloud(env, env.Now);
        var evil = new Item { Source = SourceIds.ICloud, Id = "https://evil.example.com/steal.ics", CanComplete = true };
        await Assert.ThrowsAsync<UserError>(() => new ICloudSource().SetDoneAsync(env.Ctx, evil, true, default));
        Assert.DoesNotContain(env.Http.Requests, r => r.Url.Contains("evil"));
    }

    [Fact]
    public async Task WrongPasswordSaysSo()
    {
        using var env = new TestEnv();
        env.Ctx.Settings.ICloudAppleId = "me@icloud.com";
        env.Ctx.Secrets.ICloudPassword = "wrong";
        env.Http.Handle = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var err = await Assert.ThrowsAsync<UserError>(() => new ICloudSource().FetchAsync(env.Ctx, default));
        Assert.Contains("app-specific password", err.Message);
    }
}

public class GoogleTests
{
    private static void Connect(TestEnv env)
    {
        env.Ctx.Settings.GoogleClientId = "id.apps.googleusercontent.com";
        env.Ctx.Secrets.GoogleClientSecret = "secret";
        env.Ctx.Secrets.GoogleRefreshToken = "refresh";
    }

    [Fact]
    public async Task RefreshesTokenThenReadsTasks()
    {
        using var env = new TestEnv();
        Connect(env);
        env.Http.Handle = (req, body) => req.RequestUri!.ToString() switch
        {
            Google.TokenUrl => FakeHttp.Json("{\"access_token\":\"tok\",\"expires_in\":3600}"),
            var u when u.EndsWith("/users/@me/lists?maxResults=100") => FakeHttp.Json("{\"items\":[{\"id\":\"L1\",\"title\":\"My Tasks\"}]}"),
            var u when u.Contains("/lists/L1/tasks") => FakeHttp.Json(
                "{\"items\":[{\"id\":\"t1\",\"title\":\"Buy milk\",\"due\":\"2026-11-18T00:00:00.000Z\"}," +
                "{\"id\":\"t2\",\"title\":\"Old\",\"status\":\"completed\"},{\"id\":\"t3\",\"title\":\"Someday\"}]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
        var result = await new GoogleTasksSource().FetchAsync(env.Ctx, default);
        Assert.Equal(2, result.Items.Count);
        var milk = result.Items.Single(i => i.Title == "Buy milk");
        Assert.Equal(new DateTime(2026, 11, 18), milk.When);
        Assert.True(milk.AllDay);
        Assert.Null(result.Items.Single(i => i.Title == "Someday").When);
        Assert.Equal("Bearer tok", env.Http.Requests.Last().Headers["Authorization"]);
        Assert.Single(env.Http.Requests, r => r.Url == Google.TokenUrl); // token reused
        Assert.Equal("tok", env.Store.LoadSecrets().GoogleAccessToken); // saved encrypted
    }

    [Fact]
    public async Task AddKeepsOnlyTheDay()
    {
        using var env = new TestEnv();
        Connect(env);
        env.Http.Handle = (req, body) => req.RequestUri!.ToString() == Google.TokenUrl
            ? FakeHttp.Json("{\"access_token\":\"tok\",\"expires_in\":3600}")
            : FakeHttp.Json("{\"id\":\"new\"}");
        await new GoogleTasksSource().AddAsync(env.Ctx, null, new NewItem("Essay", new When(new DateTime(2026, 11, 20, 15, 0, 0), false), ""), default);
        var post = env.Http.Requests.Last();
        Assert.EndsWith("/lists/%40default/tasks", post.Url);
        Assert.Contains("\"due\":\"2026-11-20T00:00:00.000Z\"", post.Body);
    }

    [Fact]
    public async Task ExpiredSignInIsExplained()
    {
        using var env = new TestEnv();
        Connect(env);
        env.Http.Handle = (_, _) => FakeHttp.Json("{\"error\":\"invalid_grant\"}", HttpStatusCode.BadRequest);
        var err = await Assert.ThrowsAsync<UserError>(() => new GoogleTasksSource().FetchAsync(env.Ctx, default));
        Assert.Contains("connect Google again", err.Message);
    }

    [Fact]
    public async Task CalendarReadsSelectedCalendarsOnly()
    {
        using var env = new TestEnv();
        Connect(env);
        env.Http.Handle = (req, body) => req.RequestUri!.ToString() switch
        {
            Google.TokenUrl => FakeHttp.Json("{\"access_token\":\"tok\",\"expires_in\":3600}"),
            var u when u.Contains("/calendarList") => FakeHttp.Json(
                "{\"items\":[{\"id\":\"me@gmail.com\",\"summary\":\"Me\",\"primary\":true},{\"id\":\"hidden\",\"summary\":\"Hidden\",\"selected\":false}]}"),
            var u when u.Contains("/calendars/me%40gmail.com/events") => FakeHttp.Json(
                "{\"items\":[{\"id\":\"e1\",\"summary\":\"Gym\",\"start\":{\"dateTime\":\"2026-11-17T07:00:00Z\"},\"htmlLink\":\"https://calendar.google.com/x\"}," +
                "{\"id\":\"e2\",\"summary\":\"Holiday\",\"start\":{\"date\":\"2026-11-20\"}},{\"id\":\"e3\",\"status\":\"cancelled\",\"start\":{\"date\":\"2026-11-20\"}}]}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
        var result = await new GoogleCalendarSource().FetchAsync(env.Ctx, default);
        Assert.Equal(2, result.Items.Count);
        Assert.DoesNotContain(env.Http.Requests, r => r.Url.Contains("/calendars/hidden"));
        var gym = result.Items.Single(i => i.Title == "Gym");
        Assert.Equal(DateTime.SpecifyKind(new DateTime(2026, 11, 17, 7, 0, 0), DateTimeKind.Utc).ToLocalTime(), gym.When);
        Assert.True(result.Items.Single(i => i.Title == "Holiday").AllDay);
    }

    [Fact]
    public void ReadsTheSignInAnswer()
    {
        var q = Google.ParseQuery("/?state=abc&code=4%2F0Ab_x&scope=a+b");
        Assert.Equal("abc", q["state"]);
        Assert.Equal("4/0Ab_x", q["code"]);
        Assert.Equal("a b", q["scope"]);
    }
}

public class CanvasTests
{
    [Fact]
    public async Task ReadsDueDatesFromTheFeed()
    {
        using var env = new TestEnv();
        env.Ctx.Secrets.CanvasFeedUrl = "webcal://uni.instructure.com/feeds/calendars/user_abc.ics";
        env.Http.Handle = (req, _) => req.RequestUri!.ToString() == "https://uni.instructure.com/feeds/calendars/user_abc.ics"
            ? FakeHttp.Text(HttpStatusCode.OK, string.Join("\r\n",
                "BEGIN:VCALENDAR",
                "BEGIN:VEVENT", "UID:event-assignment-1", "SUMMARY:Essay 2 [ENG101]", "DTSTART:20261120T125900Z", "URL:https://uni.instructure.com/a/1", "END:VEVENT",
                "BEGIN:VEVENT", "UID:event-assignment-2", "SUMMARY:Ancient [ENG101]", "DTSTART:20250101T000000Z", "END:VEVENT",
                "END:VCALENDAR"), "text/calendar")
            : new HttpResponseMessage(HttpStatusCode.NotFound);
        var result = await new CanvasSource().FetchAsync(env.Ctx, default);
        var essay = Assert.Single(result.Items);
        Assert.Equal("Essay 2 [ENG101]", essay.Title);
        Assert.Equal("ENG101", essay.ListName);
        Assert.Equal(ItemKind.Deadline, essay.Kind);
        Assert.Equal("https://uni.instructure.com/a/1", essay.Url);
    }

    [Fact]
    public void RejectsNonHttpsLinks()
    {
        Assert.Throws<UserError>(() => CanvasSource.FeedUri("http://uni.instructure.com/feed.ics"));
        Assert.Throws<UserError>(() => CanvasSource.FeedUri("not a link"));
    }
}
