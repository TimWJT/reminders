using System.Text;
using System.Text.Json;
using Reminders.Core;
using Reminders.Core.Sources;

namespace Reminders.Cli;

/// <summary>
/// remind: the command line for Reminders, made so an AI (or you) can log things quickly.
/// It talks to iCloud, Google and Canvas directly, then nudges the tray app to refresh.
/// </summary>
public static class Program
{
    public const string Help = """
        remind - add and check reminders from the command line

          remind add "Call John" --at "fri 3pm"         add a reminder (iCloud if connected, so the iPhone alerts)
          remind add "Buy milk"                         no date: goes to Google Tasks, or this PC
          remind add "Essay plan" --at tomorrow --to google --notes "Intro + 3 points"
          remind add "Bins out" --at "mon 7pm" --repeat weekly --alert 30m
          remind list                                   what's coming up (next 14 days, overdue, no date)
          remind list --days 30 --json                  more days, as JSON
          remind done a1b2c3                            tick off by id (shown in list) or by title words
          remind undo a1b2c3                            un-tick something ticked off by mistake
          remind edit a1b2c3 --at "sat 10am" --title "Call Mum"   change it (only what you pass changes)
          remind delete a1b2c3                          delete it for good (from iCloud or Google too)
          remind when "next mon 9:30am"                 check how a date is understood
          remind status                                 which accounts are connected

        --at / --when   fri 3pm, tomorrow, tonight, in 2 hours, 5 dec 9am, 2026-12-05 15:00
                        A day with no time = all-day (alerts at 9am by default).
        --to            auto (default), icloud, google, pc, or the name of a calendar or task list
        --notes         extra text
        --repeat        daily, weekdays, weekly, fortnightly, monthly, yearly, or none
                        Ticking off a repeating reminder moves it to its next date.
        --alert         when it pops up: 15m, 1h, 1d (before), "at the time", or none
        --title         edit: the new title
        --no-date       add: don't read a date off the end of the title. edit: remove the date
        --days N        list: how many days ahead (default 14)
        --all           list: everything, however far ahead
        --reminders     list: only things you can tick off (no calendar events)
        --json          machine-readable output
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            return await Run(args, Console.Out, Console.Error, store: null);
        }
        catch (UserError e)
        {
            Console.Error.WriteLine("Error: " + e.Message);
            return 1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Error: something unexpected went wrong (" + e.GetType().Name + ": " + e.Message + ")");
            return 1;
        }
    }

    internal sealed class Args
    {
        public string Command = "";
        public List<string> Words = new();
        public Dictionary<string, string> Options = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase);

        public string? Opt(params string[] names) => names.Select(n => Options.GetValueOrDefault(n)).FirstOrDefault(v => v is not null);

        public static Args Parse(string[] argv)
        {
            var a = new Args();
            var valued = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "at", "when", "on", "to", "list", "notes", "note", "days", "repeat", "alert", "title" };
            var switches = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "json", "no-date", "all", "reminders", "help", "version" };
            for (int i = 0; i < argv.Length; i++)
            {
                string x = argv[i];
                if (x is "-h" or "/?") { a.Flags.Add("help"); continue; }
                if (x.StartsWith("--") && x.Length > 2)
                {
                    string name = x[2..];
                    string? inline = null;
                    int eq = name.IndexOf('=');
                    if (eq > 0) { inline = name[(eq + 1)..]; name = name[..eq]; }
                    if (valued.Contains(name))
                    {
                        string? value = inline ?? (i + 1 < argv.Length ? argv[++i] : null);
                        if (value is null) throw new UserError($"--{name} needs a value.");
                        a.Options[name] = value;
                    }
                    else if (switches.Contains(name)) a.Flags.Add(name);
                    else throw new UserError($"Unknown option --{name}. Run remind help to see the options.");
                }
                else if (a.Command.Length == 0) a.Command = x.ToLowerInvariant();
                else a.Words.Add(x);
            }
            return a;
        }
    }

    public static async Task<int> Run(string[] argv, TextWriter output, TextWriter errors, Store? store, Func<DateTime>? clock = null)
    {
        var a = Args.Parse(argv);
        if (a.Command is "" or "help" or "-h" or "/?" || a.Flags.Contains("help")) { output.WriteLine(Help); return 0; }
        if (a.Command is "version" || a.Flags.Contains("version")) { output.WriteLine("remind 2.1.1"); return 0; }

        var now = clock ?? (() => Ics.Local(DateTime.Now));
        if (a.Command == "when")
        {
            var w = WhenParser.Parse(string.Join(' ', a.Words), now());
            output.WriteLine(w.AllDay ? $"{w.Describe(now())} (all day)  =  {w.At.ToString("yyyy-MM-dd", Fmt.Culture)}"
                : $"{w.Describe(now())}  =  {w.At.ToString("yyyy-MM-dd HH:mm", Fmt.Culture)}");
            return 0;
        }

        store ??= new Store();
        // strict: a locked secrets.dat is an error, not "nothing connected" (that would quietly put a reminder on this PC only).
        var ctx = new SourceContext { Store = store, Settings = store.LoadSettings(), Secrets = LoadSecrets(store), Http = Http.Create(), Now = now };
        var service = new ReminderService(ctx);

        switch (a.Command)
        {
            case "add" or "new" or "remind":
                return await Add(a, service, output);
            case "list" or "ls" or "show":
                return await List(a, service, output, errors);
            case "done" or "tick" or "complete":
                return await Done(a, service, output, errors, done: true);
            case "undo" or "undone" or "untick":
                return await Done(a, service, output, errors, done: false);
            case "edit" or "change" or "move":
                return await Edit(a, service, output, errors);
            case "delete" or "del" or "remove" or "rm":
                return await Delete(a, service, output, errors);
            case "status":
                return Status(service, output);
            default:
                errors.WriteLine($"Unknown command \"{a.Command}\".");
                output.WriteLine(Help);
                return 2;
        }
    }

    private static Secrets LoadSecrets(Store store)
    {
        var secrets = store.LoadSecrets();
        if (secrets.Unreadable)
            throw new UserError($"Couldn't read the saved logins (secrets.dat in {store.Home} is busy). Try again in a moment.");
        return secrets;
    }

    private static async Task<int> Add(Args a, ReminderService service, TextWriter output)
    {
        string title = string.Join(' ', a.Words).Trim();
        string? whenText = a.Opt("at", "when", "on");
        When? when = null;
        string? note = null;
        if (whenText is not null)
        {
            when = WhenParser.Parse(whenText, service.Ctx.Now());
        }
        else if (!a.Flags.Contains("no-date") && SplitTrailingWhen(title, service.Ctx.Now()) is (string rest, When found))
        {
            // "Call John fri 3pm" with no --at: take the date off the end of the title.
            title = rest;
            when = found;
            note = "(date read from the end of the title; use --at to set it yourself)";
        }
        if (title.Length == 0) throw new UserError("Say what to be reminded about, like: remind add \"Call John\" --at \"fri 3pm\"");

        var repeat = Repeats.Parse(a.Opt("repeat"));
        int? alert = a.Opt("alert") is string alertText ? Alerts.Parse(alertText) : null;
        var result = await service.AddAsync(title, when, a.Opt("notes", "note") ?? "", a.Opt("to", "list"), default, repeat, alert);
        if (a.Flags.Contains("json"))
        {
            output.WriteLine(JsonSerializer.Serialize(ToJson(result.Item), Store.Json));
            return 0;
        }
        output.WriteLine(result.Message);
        output.WriteLine($"id {result.Item.ShortId}" + (note is null ? "" : "  " + note));
        return 0;
    }

    /// <summary>Tries the last 1 to 5 words of the title as a date; the longest that works wins.</summary>
    internal static (string Remainder, When When)? SplitTrailingWhen(string title, DateTime now)
    {
        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int take = Math.Min(5, words.Length - 1); take >= 1; take--)
        {
            string tail = string.Join(' ', words[^take..]);
            if (WhenParser.TryParse(tail, now, out var w, out _))
            {
                var rest = words[..^take].ToList();
                while (rest.Count > 1 && rest[^1].ToLowerInvariant() is "at" or "on" or "by" or "due" or "for") rest.RemoveAt(rest.Count - 1);
                return (string.Join(' ', rest), w);
            }
        }
        return null;
    }

    private static object ToJson(Item i) => new
    {
        id = i.ShortId,
        title = i.Title,
        when = i.When is DateTime w ? (i.AllDay ? w.ToString("yyyy-MM-dd", Fmt.Culture) : w.ToString("yyyy-MM-ddTHH:mm", Fmt.Culture)) : null,
        allDay = i.AllDay,
        repeat = i.Repeat == Repeat.None ? null : i.Repeat.ToString().ToLowerInvariant(),
        alertMinutesBefore = i.AlertBefore,
        kind = i.Kind.ToString().ToLowerInvariant(),
        source = i.Source,
        list = i.ListName,
        notes = i.Notes,
        canTickOff = i.CanComplete,
        url = i.Url,
    };

    private static void WriteErrors(Snapshot snap, TextWriter errors)
    {
        foreach (var (source, message) in snap.Errors)
            errors.WriteLine($"Warning: couldn't read {SourceIds.Label(source)}: {message}");
    }

    private static async Task<int> List(Args a, ReminderService service, TextWriter output, TextWriter errors)
    {
        var snap = await service.RefreshAsync();
        WriteErrors(snap, errors);
        var now = service.Ctx.Now();
        int days = 14;
        if (a.Opt("days") is string daysText)
        {
            if (!int.TryParse(daysText, out days) || days <= 0)
                throw new UserError($"--days must be a whole number above 0 (got \"{daysText}\").");
        }
        var items = snap.Items.Where(i => a.Flags.Contains("all") || i.When is null || i.When.Value.Date <= now.Date.AddDays(days)
                                          || (i.CanComplete && i.IsOverdue(now))).ToList();
        if (a.Flags.Contains("reminders")) items = items.Where(i => i.CanComplete).ToList();

        if (a.Flags.Contains("json"))
        {
            output.WriteLine(JsonSerializer.Serialize(items.Select(ToJson), Store.Json));
            return 0;
        }
        if (items.Count == 0) { output.WriteLine("Nothing coming up."); return 0; }

        string? group = null;
        foreach (var i in items)
        {
            string g = i.When is not DateTime w ? "No date"
                : i.CanComplete && i.IsOverdue(now) ? "Overdue"
                : w.Date <= now.Date ? "Today"
                : w.Date == now.Date.AddDays(1) ? "Tomorrow"
                : "Later";
            if (g != group) { output.WriteLine((group is null ? "" : "\n") + g); group = g; }
            string when = i.When is null ? "" : Fmt.When(i, now);
            string tick = i.CanComplete ? "[ ]" : " - ";
            string repeats = i.Repeat == Repeat.None ? "" : " · repeats " + Repeats.Short(i.Repeat);
            output.WriteLine($"  {tick} {i.ShortId}  {when,-22} {i.Title}  ({SourceIds.Label(i.Source)}{(i.ListName.Length > 0 && i.ListName != SourceIds.Label(i.Source) ? " · " + i.ListName : "")}{repeats})");
        }
        return 0;
    }

    private static async Task<int> Done(Args a, ReminderService service, TextWriter output, TextWriter errors, bool done)
    {
        string query = string.Join(' ', a.Words).Trim();
        if (query.Length == 0) throw new UserError("Say which one: remind done <id or title words>. Run remind list to see ids.");

        List<Item> pool;
        if (done)
        {
            var snap = await service.RefreshAsync();
            WriteErrors(snap, errors);
            pool = snap.Items.Where(i => i.CanComplete).ToList();
        }
        else
        {
            // Ticked-off items aren't listed any more, so look in the recently ticked-off list.
            pool = service.Ctx.Store.LoadRecentDone();
        }

        var (item, code) = PickOne(pool, query, service, errors);
        if (item is null) return code;
        var result = await service.SetDoneAsync(item, done);
        output.WriteLine(result.Message.TrimEnd('.') + $" ({SourceIds.Label(item.Source)}).");
        return 0;
    }

    /// <summary>Exactly one match, or a message and the exit code (3 nothing matches, 4 too many).</summary>
    private static (Item? Item, int Code) PickOne(List<Item> pool, string query, ReminderService service, TextWriter errors)
    {
        var matches = ReminderService.Find(pool, query);
        if (matches.Count == 0) { errors.WriteLine($"Nothing matches \"{query}\". Run remind list to see ids."); return (null, 3); }
        if (matches.Count > 1)
        {
            errors.WriteLine($"\"{query}\" matches {matches.Count} things. Use the id:");
            foreach (var m in matches.Take(10)) errors.WriteLine($"  {m.ShortId}  {Fmt.When(m, service.Ctx.Now()),-22} {m.Title}");
            return (null, 4);
        }
        return (matches[0], 0);
    }

    private static async Task<(Item? Item, int Code)> FindEditable(Args a, ReminderService service, TextWriter errors, string verb)
    {
        string query = string.Join(' ', a.Words).Trim();
        if (query.Length == 0) throw new UserError($"Say which one: remind {verb} <id or title words>. Run remind list to see ids.");
        var snap = await service.RefreshAsync();
        WriteErrors(snap, errors);
        return PickOne(snap.Items.Where(i => i.CanEdit).ToList(), query, service, errors);
    }

    private static async Task<int> Edit(Args a, ReminderService service, TextWriter output, TextWriter errors)
    {
        var (item, code) = await FindEditable(a, service, errors, "edit");
        if (item is null) return code;
        var now = service.Ctx.Now();
        When? when = item.When is DateTime w ? new When(w, item.AllDay) : null;
        if (a.Opt("at", "when", "on") is string at) when = WhenParser.Parse(at, now);
        else if (a.Flags.Contains("no-date")) when = null;
        var edit = new ReminderEdit(
            a.Opt("title") ?? item.Title,
            when,
            a.Opt("notes", "note") ?? item.Notes,
            a.Opt("repeat") is string r ? Repeats.Parse(r) : item.Repeat,
            a.Opt("alert") is string al ? Alerts.Parse(al) : item.AlertBefore);
        if (edit == new ReminderEdit(item.Title, item.When is DateTime w0 ? new When(w0, item.AllDay) : null, item.Notes, item.Repeat, item.AlertBefore))
            throw new UserError("Nothing to change. Pass --title, --at, --notes, --repeat or --alert.");
        var updated = await service.UpdateAsync(item, edit);
        if (a.Flags.Contains("json")) { output.WriteLine(JsonSerializer.Serialize(ToJson(updated), Store.Json)); return 0; }
        string repeats = updated.Repeat == Repeat.None ? "" : ", repeats " + Repeats.Short(updated.Repeat);
        string alertText = updated.AlertBefore is null ? "" : ", alert " + Alerts.Label(updated.AlertBefore).ToLowerInvariant();
        output.WriteLine($"Changed \"{updated.Title}\": {(updated.When is null ? "no date" : Fmt.When(updated, now))}{repeats}{alertText}.");
        return 0;
    }

    private static async Task<int> Delete(Args a, ReminderService service, TextWriter output, TextWriter errors)
    {
        var (item, code) = await FindEditable(a, service, errors, "delete");
        if (item is null) return code;
        await service.DeleteAsync(item);
        output.WriteLine($"Deleted \"{item.Title}\" ({SourceIds.Label(item.Source)}).");
        return 0;
    }

    private static int Status(ReminderService service, TextWriter output)
    {
        var c = service.Ctx;
        output.WriteLine($"Settings folder: {c.Store.Home}");
        foreach (var s in service.Sources)
        {
            string state = s.Id switch
            {
                SourceIds.ICloud => s.IsEnabled(c) ? $"connected ({c.Settings.ICloudAppleId})" : "not connected",
                SourceIds.GoogleTasks or SourceIds.GoogleCalendar => !Google.Connected(c) ? "not connected" : s.IsEnabled(c) ? "connected" : "connected, hidden in Settings",
                SourceIds.Canvas => s.IsEnabled(c) ? "feed saved" : "not set up",
                _ => "always on",
            };
            output.WriteLine($"  {s.Label,-16} {state}");
        }
        output.WriteLine("New reminders with a day go to " + (service.Source(SourceIds.ICloud).IsEnabled(c) ? "iCloud." : "this PC (connect iCloud in the app's Settings for iPhone alerts)."));
        return 0;
    }
}
