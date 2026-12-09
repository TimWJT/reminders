namespace Reminders.Core.Sources;

/// <summary>
/// Canvas due dates from the calendar feed link (Canvas → Calendar → Calendar Feed). Read only and
/// needs no login; ticking one off just hides it on this PC.
/// </summary>
public sealed class CanvasSource : ISource
{
    public string Id => SourceIds.Canvas;
    public bool CanAdd => false;
    public bool IsEnabled(SourceContext c) => !string.IsNullOrWhiteSpace(c.Secrets.CanvasFeedUrl);

    public static Uri FeedUri(string text)
    {
        text = text.Trim();
        if (text.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) text = "https://" + text[9..];
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new UserError("The Canvas feed link should start with https:// (copy it from Canvas → Calendar → Calendar Feed).");
        return uri;
    }

    public async Task<FetchResult> FetchAsync(SourceContext c, CancellationToken ct)
    {
        var url = FeedUri(c.Secrets.CanvasFeedUrl!);
        using var response = await Http.SendAsync(c.Http, u => new HttpRequestMessage(HttpMethod.Get, u), url,
            u => u.Scheme == Uri.UriSchemeHttps, ct);
        if (!response.IsSuccessStatusCode) throw new UserError($"Canvas feed error {(int)response.StatusCode}. Check the feed link in Settings.");
        string text = await response.Content.ReadAsStringAsync(ct);
        if (!text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
            throw new UserError("That Canvas link isn't a calendar feed. Copy it from Canvas → Calendar → Calendar Feed.");

        var now = c.Now();
        var list = new ItemList { Source = Id, Id = "canvas", Name = "Canvas" };
        var items = new List<Item>();
        foreach (var ev in Ics.ParseEvents(text))
        {
            if (ev.Start is not DateTime start || ev.Cancelled) continue;
            if (start < now.Date.AddDays(-14) || start > now.Date.AddDays(120)) continue;
            items.Add(new Item
            {
                Source = Id, ListId = list.Id, ListName = Course(ev.Summary) ?? "Canvas",
                Id = string.IsNullOrEmpty(ev.Uid) ? ev.Summary + "@" + start.Ticks : ev.Uid,
                Title = ev.Summary.Trim().Length > 0 ? ev.Summary : "(No title)", Notes = ev.Description,
                When = start, AllDay = ev.AllDay, Kind = ItemKind.Deadline, CanComplete = true, Url = ev.Url,
            });
        }
        return new FetchResult(new() { list }, items);
    }

    /// <summary>Canvas puts the course in square brackets at the end: "Essay 2 [ENG101]".</summary>
    private static string? Course(string title)
    {
        int open = title.LastIndexOf('['), close = title.LastIndexOf(']');
        return open >= 0 && close > open + 1 ? title[(open + 1)..close].Trim() : null;
    }

    public Task<Item> AddAsync(SourceContext c, string? listId, NewItem item, CancellationToken ct) =>
        throw new UserError("Canvas is read only.");

    public Task SetDoneAsync(SourceContext c, Item item, bool done, CancellationToken ct) =>
        Task.CompletedTask; // handled by ReminderService as a local tick
}

/// <summary>Reminders kept only on this PC. Used when no account is connected, or chosen on purpose.</summary>
public sealed class LocalSource : ISource
{
    public string Id => SourceIds.Local;
    public bool CanAdd => true;
    public bool CanEdit => true;
    public bool CanRepeat => true;
    public bool StoresAlert => true;
    public bool IsEnabled(SourceContext c) => true;
    private static readonly ItemList List = new() { Source = SourceIds.Local, Id = "local", Name = "This PC", Writable = true };

    public Task<FetchResult> FetchAsync(SourceContext c, CancellationToken ct)
    {
        var items = c.Store.LoadLocal().Where(i => !i.Done).ToList();
        return Task.FromResult(new FetchResult(new() { List }, items));
    }

    public Task<Item> AddAsync(SourceContext c, string? listId, NewItem item, CancellationToken ct)
    {
        var made = new Item
        {
            Source = Id, ListId = List.Id, ListName = List.Name, Id = Guid.NewGuid().ToString("N"), Title = item.Title,
            Notes = item.Notes, When = item.When?.At, AllDay = item.When?.AllDay ?? false, Kind = ItemKind.Reminder,
            CanComplete = true, Created = c.Now(), Repeat = item.Repeat, AlertBefore = item.AlertBefore,
        };
        c.Store.Locked(() =>
        {
            var all = c.Store.LoadLocal();
            all.Add(made);
            c.Store.SaveLocal(all);
        });
        return Task.FromResult(made);
    }

    public Task SetDoneAsync(SourceContext c, Item item, bool done, CancellationToken ct)
    {
        c.Store.Locked(() =>
        {
            var all = c.Store.LoadLocal();
            var found = all.FirstOrDefault(i => i.Id == item.Id) ?? throw new UserError("That reminder wasn't found on this PC.");
            found.Done = done;
            // Keep ticked-off items a month so "undo" works, then forget them.
            var cutoff = c.Now().AddDays(-30);
            all.RemoveAll(i => i.Done && i != found && (i.When ?? i.Created ?? DateTime.MaxValue) < cutoff);
            c.Store.SaveLocal(all);
        });
        return Task.CompletedTask;
    }

    public Task<Item> UpdateAsync(SourceContext c, Item item, ReminderEdit edit, CancellationToken ct)
    {
        var updated = c.Store.Locked(() =>
        {
            var all = c.Store.LoadLocal();
            var found = all.FirstOrDefault(i => i.Id == item.Id) ?? throw new UserError("That reminder wasn't found on this PC.");
            found.Title = edit.Title;
            found.Notes = edit.Notes;
            found.When = edit.When?.At;
            found.AllDay = edit.When?.AllDay ?? false;
            found.Repeat = edit.Repeat;
            found.AlertBefore = edit.AlertBefore;
            found.Done = false;
            c.Store.SaveLocal(all);
            return found;
        });
        return Task.FromResult(updated);
    }

    public Task DeleteAsync(SourceContext c, Item item, CancellationToken ct)
    {
        c.Store.Locked(() =>
        {
            var all = c.Store.LoadLocal();
            if (all.RemoveAll(i => i.Id == item.Id) == 0) throw new UserError("That reminder wasn't found on this PC.");
            c.Store.SaveLocal(all);
        });
        return Task.CompletedTask;
    }
}
