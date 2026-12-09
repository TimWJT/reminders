using Reminders.Core;
using Reminders.Core.Sources;
using Xunit;

namespace Reminders.Tests;

public class ServiceTests
{
    [Fact]
    public async Task WithNothingConnectedRemindersStayOnThisPc()
    {
        using var env = new TestEnv();
        var service = new ReminderService(env.Ctx);
        var result = await service.AddAsync("Call John", new When(new DateTime(2026, 11, 20, 15, 0, 0), false));
        Assert.Equal(SourceIds.Local, result.Item.Source);
        Assert.Equal("Added \"Call John\" to This PC: Fri 20 Nov, 3pm.", result.Message);

        var snap = await service.RefreshAsync();
        var item = Assert.Single(snap.Items);
        Assert.Empty(snap.Errors);

        await service.SetDoneAsync(item, true);
        Assert.Empty((await service.RefreshAsync()).Items);
        Assert.Single(env.Store.LoadRecentDone());

        await service.SetDoneAsync(item, false); // undo
        Assert.Single((await service.RefreshAsync()).Items);
        Assert.True(File.Exists(env.Store.PathOf(Store.SignalFile)));
    }

    [Fact]
    public async Task AutoPicksTheRightPlace()
    {
        using var env = new TestEnv();
        var service = new ReminderService(env.Ctx);
        var day = new When(new DateTime(2026, 11, 20), true);
        var timed = new When(new DateTime(2026, 11, 20, 9, 0, 0), false);

        Assert.Equal(SourceIds.Local, (await service.ResolveTargetAsync(null, timed, default)).Source.Id);

        env.Ctx.Settings.GoogleClientId = "id"; env.Ctx.Secrets.GoogleClientSecret = "s"; env.Ctx.Secrets.GoogleRefreshToken = "r";
        Assert.Equal(SourceIds.GoogleTasks, (await service.ResolveTargetAsync(null, null, default)).Source.Id);
        Assert.Equal(SourceIds.GoogleTasks, (await service.ResolveTargetAsync(null, day, default)).Source.Id);
        Assert.Equal(SourceIds.Local, (await service.ResolveTargetAsync(null, timed, default)).Source.Id); // Google would drop the time

        env.Ctx.Settings.ICloudAppleId = "me@icloud.com"; env.Ctx.Secrets.ICloudPassword = "pw";
        Assert.Equal(SourceIds.ICloud, (await service.ResolveTargetAsync(null, timed, default)).Source.Id);
        Assert.Equal(SourceIds.ICloud, (await service.ResolveTargetAsync(null, day, default)).Source.Id);
        Assert.Equal(SourceIds.GoogleTasks, (await service.ResolveTargetAsync(null, null, default)).Source.Id);
        Assert.Equal(SourceIds.Local, (await service.ResolveTargetAsync("pc", timed, default)).Source.Id);
    }

    [Fact]
    public async Task AskingForAnUnconnectedAccountExplains()
    {
        using var env = new TestEnv();
        var service = new ReminderService(env.Ctx);
        var err = await Assert.ThrowsAsync<UserError>(() => service.ResolveTargetAsync("icloud", null, default));
        Assert.Contains("isn't connected", err.Message);
    }

    [Fact]
    public async Task OneBrokenSourceDoesNotHideTheOthers()
    {
        using var env = new TestEnv();
        env.Ctx.Secrets.CanvasFeedUrl = "https://uni.instructure.com/feed.ics";
        env.Http.Handle = (_, _) => throw new HttpRequestException("offline");
        var service = new ReminderService(env.Ctx);
        await service.AddAsync("Local one", null);
        var snap = await service.RefreshAsync();
        Assert.Single(snap.Items);
        Assert.Contains(SourceIds.Canvas, snap.Errors.Keys);
    }

    [Fact]
    public async Task CanvasTicksAreRememberedOnThisPc()
    {
        using var env = new TestEnv();
        var service = new ReminderService(env.Ctx);
        var item = new Item { Source = SourceIds.Canvas, Id = "event-assignment-1", CanComplete = true };
        await service.SetDoneAsync(item, true);
        Assert.Contains(item.Key, env.Store.LoadDismissed());
        await service.SetDoneAsync(item, false);
        Assert.DoesNotContain(item.Key, env.Store.LoadDismissed());
    }

    [Fact]
    public void FindsByIdOrTitle()
    {
        var a = new Item { Source = "local", Id = "1", Title = "Call John" };
        var b = new Item { Source = "local", Id = "2", Title = "Call Mum" };
        var items = new[] { a, b };
        Assert.Same(a, Assert.Single(ReminderService.Find(items, a.ShortId)));
        Assert.Same(b, Assert.Single(ReminderService.Find(items, "mum")));
        Assert.Equal(2, ReminderService.Find(items, "call").Count);
        Assert.Same(a, Assert.Single(ReminderService.Find(items, "call john")));
    }

    [Fact]
    public void LoginsAreEncryptedOnDisk()
    {
        using var env = new TestEnv();
        env.Store.SaveSecrets(new Secrets { ICloudPassword = "abcd-efgh-ijkl-mnop" });
        byte[] raw = File.ReadAllBytes(env.Store.PathOf("secrets.dat"));
        Assert.DoesNotContain("abcd-efgh", System.Text.Encoding.UTF8.GetString(raw));
        Assert.DoesNotContain("abcd-efgh", System.Text.Encoding.Unicode.GetString(raw));
        Assert.Equal("abcd-efgh-ijkl-mnop", env.Store.LoadSecrets().ICloudPassword);
    }
}

public class NotifierTests
{
    private static readonly NotifySettings S = new();
    private static readonly DateTime Monday10 = new(2026, 11, 16, 10, 0, 0);

    private static Item R(string title, DateTime when, bool allDay = false, ItemKind kind = ItemKind.Reminder) => new()
    {
        Source = SourceIds.Local, Id = title, Title = title, When = when, AllDay = allDay, Kind = kind,
        CanComplete = kind != ItemKind.Event, ListName = "This PC",
    };

    [Fact]
    public void PopsUpOnceWhenDue()
    {
        var st = new AppState { LastSummary = Monday10, LastNag = Monday10 };
        var items = new[] { R("Call John", Monday10.AddMinutes(5)) };
        Assert.Empty(Notifier.Check(items, Monday10, S, st));
        var notes = Notifier.Check(items, Monday10.AddMinutes(5), S, st);
        Assert.Equal("Call John", Assert.Single(notes).Title);
        Assert.Empty(Notifier.Check(items, Monday10.AddMinutes(6), S, st));
    }

    [Fact]
    public void DayOnlyRemindersPopUpAtTheChosenTime()
    {
        var st = new AppState { LastSummary = Monday10, LastNag = Monday10 };
        var items = new[] { R("Bins", Monday10.Date, allDay: true) };
        Assert.Empty(Notifier.Check(items, Monday10.Date.AddHours(8), S, st));
        Assert.Single(Notifier.Check(items, Monday10.Date.AddHours(9), S, st));
    }

    [Fact]
    public void MorningSummaryOnceADay()
    {
        var st = new AppState();
        var items = new[] { R("Gym", Monday10.AddHours(7)), R("Old", Monday10.AddDays(-2)) };
        var notes = Notifier.Check(items, Monday10.Date.AddHours(8), S, st);
        var summary = Assert.Single(notes);
        Assert.Equal("1 thing today", summary.Title);
        Assert.Contains("Gym (5pm)", summary.Body);
        Assert.Contains("Overdue: 1", summary.Body);
        Assert.Empty(Notifier.Check(items, Monday10.Date.AddHours(8.5), S, st));
    }

    [Fact]
    public void NagsAboutOverdueEveryFewHoursInTheDaytime()
    {
        var st = new AppState { LastSummary = Monday10 };
        var items = new[] { R("Tax", Monday10.AddDays(-1)) };
        Assert.Equal("1 thing overdue", Assert.Single(Notifier.Check(items, Monday10, S, st)).Title);
        Assert.Empty(Notifier.Check(items, Monday10.AddHours(1), S, st));
        Assert.Single(Notifier.Check(items, Monday10.AddHours(3), S, st));
        st.LastNag = null;
        Assert.Empty(Notifier.Check(items, Monday10.Date.AddHours(22), S, st)); // not at night
    }

    [Fact]
    public void WarnsBeforeDeadlinesAndEvents()
    {
        var st = new AppState { LastSummary = Monday10, LastNag = Monday10 };
        var essay = R("Essay", Monday10.AddHours(20), kind: ItemKind.Deadline);
        var lecture = R("Lecture", Monday10.AddMinutes(10), kind: ItemKind.Event);
        var notes = Notifier.Check(new[] { essay, lecture }, Monday10, S, st);
        Assert.Equal(2, notes.Count);
        Assert.Contains(notes, n => n.Title.StartsWith("Due Tomorrow") && n.Body.StartsWith("Essay"));
        Assert.Contains(notes, n => n.Title == "Lecture" && n.Body.StartsWith("In 10 min"));
    }

    [Fact]
    public void SwitchedOffMeansQuiet()
    {
        var off = new NotifySettings { OnTime = false, MorningSummary = false, Overdue = false, Deadlines = false, Events = false };
        var items = new[] { R("A", Monday10), R("B", Monday10.AddDays(-1)), R("C", Monday10, kind: ItemKind.Event) };
        Assert.Empty(Notifier.Check(items, Monday10, off, new AppState()));
    }

    [Fact]
    public void OldMissedRemindersWaitForTheNagInstead()
    {
        var st = new AppState { LastSummary = Monday10, LastNag = Monday10 };
        Assert.Empty(Notifier.Check(new[] { R("Ages ago", Monday10.AddHours(-5)) }, Monday10, S, st));
    }
}

public class CliTests
{
    private static async Task<(int Code, string Out, string Err)> Run(TestEnv env, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = await Reminders.Cli.Program.Run(args, o, e, env.Store, () => env.Now);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task AddListDoneUndo()
    {
        using var env = new TestEnv();
        var (code, output, _) = await Run(env, "add", "Call John", "--at", "fri 3pm");
        Assert.Equal(0, code);
        Assert.Contains("Added \"Call John\" to This PC: Fri 20 Nov, 3pm.", output);

        (code, output, _) = await Run(env, "list");
        Assert.Contains("Call John", output);
        Assert.Contains("Fri 20 Nov, 3pm", output);

        (code, output, _) = await Run(env, "list", "--json");
        Assert.Contains("\"when\": \"2026-11-20T15:00\"", output);

        (code, output, _) = await Run(env, "done", "john");
        Assert.Equal(0, code);
        Assert.Contains("Ticked off", output);
        (_, output, _) = await Run(env, "list");
        Assert.Contains("Nothing coming up", output);

        (code, output, _) = await Run(env, "undo", "john");
        Assert.Equal(0, code);
        (_, output, _) = await Run(env, "list");
        Assert.Contains("Call John", output);
    }

    [Fact]
    public async Task ReadsTheDateOffTheEndOfTheTitle()
    {
        using var env = new TestEnv();
        var (_, output, _) = await Run(env, "add", "Call mum on sunday at 5pm");
        Assert.Contains("Added \"Call mum\" to This PC: Sun 22 Nov, 5pm.", output);
        (_, output, _) = await Run(env, "add", "Read chapter 5");
        Assert.Contains("Added \"Read chapter 5\" to This PC: no date.", output);
    }

    [Fact]
    public async Task ExplainsMistakes()
    {
        using var env = new TestEnv();
        await Assert.ThrowsAsync<UserError>(() => Run(env, "add", "x", "--at", "whenever"));
        var (code, _, err) = await Run(env, "done", "nothing");
        Assert.Equal(3, code);
        Assert.Contains("Nothing matches", err);
        (code, var output, _) = await Run(env, "when", "next mon 9:30am");
        Assert.Contains("Mon 23 Nov, 9:30am", output);
    }
}
