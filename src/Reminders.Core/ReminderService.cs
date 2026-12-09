using Reminders.Core.Sources;

namespace Reminders.Core;

/// <summary>FailedLists: lists of a source in Errors that couldn't be read while the rest of it could.</summary>
public sealed record Snapshot(List<ItemList> Lists, List<Item> Items, Dictionary<string, string> Errors, DateTime Time,
    List<ItemList>? FailedLists = null);

public sealed record AddResult(Item Item, string Message);

/// <summary>After ticking off: for a repeating reminder, the same reminder on its next date.</summary>
public sealed record DoneResult(Item? Next, string Message);

/// <summary>The one place that reads every source, adds reminders and ticks them off. Used by the tray app and the command line.</summary>
public sealed class ReminderService
{
    public SourceContext Ctx { get; }
    public IReadOnlyList<ISource> Sources { get; }

    public ReminderService(SourceContext ctx, IEnumerable<ISource>? sources = null)
    {
        Ctx = ctx;
        Sources = sources?.ToList() ?? new List<ISource>
        {
            new ICloudSource(), new GoogleTasksSource(), new GoogleCalendarSource(), new CanvasSource(), new LocalSource(),
        };
    }

    public ISource Source(string id) => Sources.First(s => s.Id == id);

    public static List<Item> Sorted(IEnumerable<Item> items) => items
        .OrderBy(i => i.When is null)
        .ThenBy(i => i.When?.Date ?? DateTime.MaxValue)
        .ThenBy(i => i.AllDay ? 0 : 1)
        .ThenBy(i => i.When ?? DateTime.MaxValue)
        .ThenBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    /// <summary>Reads every connected source at once. A source that fails is reported in Errors; the rest still show.</summary>
    public async Task<Snapshot> RefreshAsync(CancellationToken ct = default)
    {
        var active = Sources.Where(s => s.IsEnabled(Ctx)).ToList();
        var results = await Task.WhenAll(active.Select(async s =>
        {
            try { return (s, (FetchResult?)await s.FetchAsync(Ctx, ct), (string?)null); }
            catch (UserError e) { return (s, (FetchResult?)null, e.Message); }
            catch (Exception e) when (e is not OperationCanceledException)
            { return (s, (FetchResult?)null, $"Something went wrong reading {s.Label}."); }
        }));

        HashSet<string> dismissed;
        try { dismissed = Ctx.Store.LoadDismissed(); }
        catch (UserError) { dismissed = new(); }
        Dictionary<string, int> alerts;
        try { alerts = Ctx.Store.LoadAlerts(); }
        catch (UserError) { alerts = new(); }
        var lists = new List<ItemList>();
        var items = new List<Item>();
        var errors = new Dictionary<string, string>();
        var failedLists = new List<ItemList>();
        foreach (var (source, result, error) in results)
        {
            if (result is null) { errors[source.Id] = error ?? "Unknown error."; continue; }
            // Partly read (one broken calendar): show the error, keep the rest.
            if (result.Error is not null) errors[source.Id] = result.Error;
            failedLists.AddRange(result.FailedLists ?? new());
            lists.AddRange(result.Lists);
            foreach (var i in result.Items.Where(i => !dismissed.Contains(i.Key)))
            {
                if (!source.StoresAlert && alerts.TryGetValue(i.Key, out int a)) i.AlertBefore = a;
                items.Add(i);
            }
        }
        return new Snapshot(lists, Sorted(items), errors, Ctx.Now(), failedLists);
    }

    /// <summary>
    /// A source that failed (offline, say) keeps what it showed last time. If only some of its lists
    /// failed (one broken iCloud calendar), just those lists keep their old items.
    /// </summary>
    public static Snapshot KeepFailed(Snapshot previous, Snapshot fresh)
    {
        var partly = fresh.FailedLists ?? new();
        var whole = fresh.Errors.Keys.Where(s => !partly.Any(l => l.Source == s)).ToHashSet();
        var kept = previous.Items.Where(i => whole.Contains(i.Source) || partly.Any(l => l.Source == i.Source && l.Id == i.ListId));
        var keptLists = previous.Lists.Where(l => whole.Contains(l.Source));
        return fresh with
        {
            Items = Sorted(fresh.Items.Where(i => !partly.Any(l => l.Source == i.Source && l.Id == i.ListId)).Concat(kept)),
            Lists = fresh.Lists.Concat(keptLists).ToList(),
        };
    }

    /// <summary>
    /// Where a new reminder goes. "auto": iCloud when it has a day (so the iPhone alerts), Google Tasks when
    /// it has no time, otherwise this PC. Or a name: icloud, google, pc, or the name of a calendar/list.
    /// </summary>
    public async Task<(ISource Source, string? ListId)> ResolveTargetAsync(string? to, When? when, CancellationToken ct, bool repeating = false)
    {
        string t = (to ?? "auto").Trim().ToLowerInvariant();
        var icloud = Source(SourceIds.ICloud);
        var gtasks = Source(SourceIds.GoogleTasks);
        var local = Source(SourceIds.Local);

        switch (t)
        {
            case "" or "auto" or "default":
                if (icloud.IsEnabled(Ctx) && when is not null) return (icloud, null);
                if (gtasks.IsEnabled(Ctx) && (when is null || when.Value.AllDay) && !repeating) return (gtasks, null);
                return (local, null);
            case "icloud" or "apple" or "iphone" or "ipad" or "phone" or "calendar":
                if (!icloud.IsEnabled(Ctx)) throw new UserError("iCloud isn't connected yet. Open Settings to connect it.");
                return (icloud, null);
            case "google" or "gtasks" or "google tasks" or "tasks":
                if (!gtasks.IsEnabled(Ctx)) throw new UserError("Google Tasks isn't connected yet. Open Settings to connect it.");
                return (gtasks, null);
            case "pc" or "local" or "this pc" or "computer" or "laptop":
                return (local, null);
        }

        // A calendar or list by name.
        // Both accounts are asked at once; one being offline doesn't stop a match in the other.
        var asks = new List<Task<List<ItemList>>>();
        if (icloud.IsEnabled(Ctx)) asks.Add(((ICloudSource)icloud).CalendarsAsync(Ctx, ct));
        if (gtasks.IsEnabled(Ctx)) asks.Add(((GoogleTasksSource)gtasks).ListsAsync(Ctx, ct));
        var candidates = new List<ItemList>();
        var problems = new List<string>();
        foreach (var ask in asks)
        {
            try { candidates.AddRange(await ask); }
            catch (UserError e) { problems.Add(e.Message); }
        }
        candidates = candidates.Where(l => l.Writable).ToList();
        var match = candidates.FirstOrDefault(l => l.Name.Equals(to!.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? candidates.FirstOrDefault(l => l.Name.StartsWith(to!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            string names = candidates.Count == 0 ? "none connected" : string.Join(", ", candidates.Select(l => l.Name));
            string extra = problems.Count > 0 ? " (" + string.Join(" ", problems) + ")" : "";
            throw new UserError($"No list called \"{to}\". Use icloud, google or pc, or one of: {names}.{extra}");
        }
        return (Source(match.Source), match.Id);
    }

    public async Task<AddResult> AddAsync(string title, When? when, string notes = "", string? to = null, CancellationToken ct = default,
        Repeat repeat = Repeat.None, int? alert = null)
    {
        if (title.Trim().Length == 0) throw new UserError("Enter what to be reminded about.");
        var (source, listId) = await ResolveTargetAsync(to, when, ct, repeat != Repeat.None);
        return await AddToAsync(source, listId, title, when, notes, ct, repeat, alert);
    }

    private static void CheckRepeat(ISource source, When? when, Repeat repeat)
    {
        if (repeat == Repeat.None) return;
        if (when is null) throw new UserError("A repeating reminder needs a day to start from.");
        if (!source.CanRepeat) throw new UserError($"{source.Label} can't keep a repeat. Save it to iCloud or this PC instead.");
    }

    /// <summary>Keeps the alert on this PC for services that can't keep one.</summary>
    private void SaveAlert(ISource source, string key, int? alert)
    {
        if (source.StoresAlert) return;
        Ctx.Store.Locked(() =>
        {
            var alerts = Ctx.Store.LoadAlerts();
            bool changed = alert is int a ? !alerts.TryGetValue(key, out int old) || old != a : alerts.Remove(key);
            if (alert is int a2) alerts[key] = a2;
            if (changed) Ctx.Store.SaveAlerts(alerts);
        });
    }

    /// <summary>Adds to a specific source and list (listId null = that source's default).</summary>
    public async Task<AddResult> AddToAsync(ISource source, string? listId, string title, When? when, string notes = "", CancellationToken ct = default,
        Repeat repeat = Repeat.None, int? alert = null)
    {
        title = title.Trim();
        if (title.Length == 0) throw new UserError("Enter what to be reminded about.");
        if (!source.CanAdd) throw new UserError($"{source.Label} is read only.");
        CheckRepeat(source, when, repeat);
        var item = await source.AddAsync(Ctx, listId, new NewItem(title, when, notes.Trim(), repeat, alert), ct);
        item.Repeat = repeat;
        item.AlertBefore = alert;
        SaveAlert(source, item.Key, alert);
        Ctx.Store.Signal();

        string where = source.Id == SourceIds.ICloud ? $"iCloud ({item.ListName})" : SourceIds.Label(source.Id);
        string whenText = when is When w ? w.Describe(Ctx.Now()) : "no date";
        string extra = source.Id == SourceIds.GoogleTasks && when is { AllDay: false } ? " Google Tasks keeps only the day, so the time was dropped." : "";
        string past = when is When w2 && (w2.AllDay ? w2.At.Date < Ctx.Now().Date : w2.At < Ctx.Now()) ? " (that's in the past)" : "";
        string how = (repeat != Repeat.None ? ", " + Repeats.Label(repeat).ToLowerInvariant() : "")
                     + (alert is not null ? ", alert " + Alerts.Label(alert).ToLowerInvariant() : "");
        return new AddResult(item, $"Added \"{title}\" to {where}: {whenText}{how}{past}.{extra}");
    }

    /// <summary>Keeps the anchor day-of-month (29–31) so monthly/yearly repeats don't drift after shorter months.</summary>
    private void SaveAnchor(string key, int? anchorDay)
    {
        Ctx.Store.Locked(() =>
        {
            var anchors = Ctx.Store.LoadAnchors();
            bool changed = anchorDay is int d ? !anchors.TryGetValue(key, out int old) || old != d : anchors.Remove(key);
            if (anchorDay is int d2) anchors[key] = d2;
            if (changed) Ctx.Store.SaveAnchors(anchors);
        });
    }

    /// <summary>
    /// The date still matches the saved anchor: on that day, or on the month's last day when the month is shorter.
    /// If not, the date was changed somewhere else (e.g. on the iPhone) and the old anchor no longer applies.
    /// </summary>
    internal static bool AnchorFits(DateTime w, Repeat repeat, int anchor)
    {
        if (repeat == Repeat.Yearly && w.Month != 2) return false;
        int last = DateTime.DaysInMonth(w.Year, w.Month);
        return w.Day == anchor || (w.Day == last && last < anchor);
    }

    /// <summary>The day-of-month a monthly/yearly repeat keeps to (for showing its future dates), or null.</summary>
    public static int? AnchorFor(Item item, IReadOnlyDictionary<string, int> anchors)
    {
        if (item.When is not DateTime w || item.Repeat is not (Repeat.Monthly or Repeat.Yearly)) return null;
        if (anchors.TryGetValue(item.Key, out int saved) && AnchorFits(w, item.Repeat, saved)) return saved;
        return NeedsAnchor(new When(w, item.AllDay), item.Repeat);
    }

    private static int? NeedsAnchor(When? when, Repeat repeat) => when is When w &&
        ((repeat == Repeat.Monthly && w.At.Day >= 29) || (repeat == Repeat.Yearly && w.At.Month == 2 && w.At.Day == 29))
        ? w.At.Day : null;

    /// <summary>Changes an item's title, date, notes, repeat and alert. It stays in the same place.</summary>
    public async Task<Item> UpdateAsync(Item item, ReminderEdit edit, CancellationToken ct = default)
    {
        var source = Source(item.Source);
        if (!item.CanEdit || !source.CanEdit) throw new UserError($"{source.Label} items can't be changed here.");
        edit = edit with { Title = edit.Title.Trim(), Notes = edit.Notes.Trim() };
        if (edit.Title.Length == 0) throw new UserError("A reminder needs a title.");
        CheckRepeat(source, edit.When, edit.Repeat);
        var updated = await source.UpdateAsync(Ctx, item, edit, ct);
        updated.Repeat = edit.Repeat;
        updated.AlertBefore = edit.AlertBefore;
        SaveAlert(source, item.Key, edit.AlertBefore);
        SaveAnchor(item.Key, NeedsAnchor(edit.When, edit.Repeat));
        Ctx.Store.Signal();
        return updated;
    }

    /// <summary>Deletes it for good (from iCloud or Google too). Ticking off is the gentler choice.</summary>
    public async Task DeleteAsync(Item item, CancellationToken ct = default)
    {
        var source = Source(item.Source);
        if (!item.CanEdit || !source.CanEdit) throw new UserError($"{source.Label} items can't be deleted here.");
        await source.DeleteAsync(Ctx, item, ct);
        SaveAlert(source, item.Key, null);
        SaveAnchor(item.Key, null);
        Ctx.Store.Signal();
    }

    /// <summary>
    /// Ticks an item off (or back on). Canvas items are only hidden on this PC. A repeating reminder moves
    /// on to its next date instead (and back again on undo).
    /// </summary>
    public async Task<DoneResult> SetDoneAsync(Item item, bool done, CancellationToken ct = default)
    {
        if (!item.CanComplete) throw new UserError("Calendar events can't be ticked off.");
        Item? next = null;
        if (item.Repeat != Repeat.None && item.When is DateTime w && item.CanEdit)
        {
            int? anchorDay = null;
            if (done && item.Repeat is Repeat.Monthly or Repeat.Yearly)
            {
                Dictionary<string, int> anchors;
                try { anchors = Ctx.Store.LoadAnchors(); }
                catch (UserError) { anchors = new(); }
                if (anchors.TryGetValue(item.Key, out int saved) && AnchorFits(w, item.Repeat, saved))
                {
                    anchorDay = saved;
                }
                else if (NeedsAnchor(new When(w, item.AllDay), item.Repeat) is int d)
                {
                    anchorDay = d;
                    SaveAnchor(item.Key, d);
                }
                else if (anchors.ContainsKey(item.Key))
                {
                    SaveAnchor(item.Key, null); // stale: the date was moved elsewhere
                }
            }
            // Undo puts back the date it had (the copy in recent-done has the old date).
            var date = done ? Repeats.Advance(w, item.AllDay, item.Repeat, Ctx.Now(), anchorDay) : w;
            next = await Source(item.Source).UpdateAsync(Ctx, item,
                new ReminderEdit(item.Title, new When(date, item.AllDay), item.Notes, item.Repeat, item.AlertBefore), ct);
            next.Repeat = item.Repeat;
            next.AlertBefore = item.AlertBefore;
        }
        else if (item.Source == SourceIds.Canvas)
        {
            Ctx.Store.Locked(() =>
            {
                var dismissed = Ctx.Store.LoadDismissed();
                if (done) dismissed.Add(item.Key); else dismissed.Remove(item.Key);
                Ctx.Store.SaveDismissed(dismissed);
            });
        }
        else
        {
            await Source(item.Source).SetDoneAsync(Ctx, item, done, ct);
        }
        Ctx.Store.Locked(() =>
        {
            var recent = Ctx.Store.LoadRecentDone();
            recent.RemoveAll(i => i.Key == item.Key);
            if (done) recent.Insert(0, item);
            Ctx.Store.SaveRecentDone(recent.Take(30).ToList());
        });
        Ctx.Store.Signal();
        string message = !done ? $"Put \"{item.Title}\" back."
            : next is not null ? $"Ticked off \"{item.Title}\". Next: {Fmt.When(next, Ctx.Now())}."
            : $"Ticked off \"{item.Title}\".";
        return new DoneResult(done ? next : null, message);
    }

    /// <summary>Finds an item by its short id ("a1b2c3") or by words from its title.</summary>
    public static List<Item> Find(IEnumerable<Item> items, string query)
    {
        var all = items.ToList();
        string q = query.Trim().ToLowerInvariant();
        var byId = all.Where(i => i.ShortId == q).ToList();
        if (byId.Count > 0) return byId;
        if (q.Length >= 3) byId = all.Where(i => i.ShortId.StartsWith(q, StringComparison.Ordinal)).ToList();
        if (byId.Count > 0) return byId;
        var exact = all.Where(i => i.Title.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) return exact;
        return all.Where(i => i.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
