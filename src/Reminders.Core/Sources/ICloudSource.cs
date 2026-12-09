using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Reminders.Core.Sources;

/// <summary>
/// iCloud Calendar over CalDAV. Apple stopped letting other apps reach the Reminders app in iOS 13,
/// so a reminder here is a calendar event with an alert: the iPhone and iPad pop it up as normal.
/// Reminders are events whose UID starts with <see cref="Ics.UidPrefix"/>; other events are shown read-only.
/// </summary>
public sealed class ICloudSource : ISource
{
    public const string Base = "https://caldav.icloud.com/";
    private static readonly XNamespace D = "DAV:";
    private static readonly XNamespace C = "urn:ietf:params:xml:ns:caldav";
    private static readonly ConcurrentDictionary<string, Uri> HomeCache = new();

    public string Id => SourceIds.ICloud;
    public bool CanAdd => true;
    public bool CanEdit => true;
    public bool CanRepeat => true;
    public bool StoresAlert => true;

    public bool IsEnabled(SourceContext c) =>
        !string.IsNullOrWhiteSpace(c.Settings.ICloudAppleId) && !string.IsNullOrEmpty(c.Secrets.ICloudPassword);

    internal static bool Allowed(Uri u) =>
        u.Scheme == Uri.UriSchemeHttps && (u.Host.Equals("icloud.com", StringComparison.OrdinalIgnoreCase)
                                          || u.Host.EndsWith(".icloud.com", StringComparison.OrdinalIgnoreCase));

    public static void ForgetHome() => HomeCache.Clear();

    private sealed record DavResult(int Status, string Body, Uri Url, string? ETag);

    private static async Task<DavResult> Dav(SourceContext c, string method, Uri url, string? body, int? depth, CancellationToken ct,
        string contentType = "application/xml; charset=utf-8", Dictionary<string, string>? extra = null)
    {
        string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{c.Settings.ICloudAppleId}:{c.Secrets.ICloudPassword}"));
        using var response = await Http.SendAsync(c.Http, u =>
        {
            var m = new HttpRequestMessage(new HttpMethod(method), u);
            m.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth);
            if (depth is int d) m.Headers.TryAddWithoutValidation("Depth", d.ToString());
            foreach (var (k, v) in extra ?? new()) m.Headers.TryAddWithoutValidation(k, v);
            if (body is not null)
            {
                m.Content = new StringContent(body, Encoding.UTF8);
                m.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }
            return m;
        }, url, Allowed, ct);

        if ((int)response.StatusCode == 401)
            throw new UserError("iCloud didn't accept the Apple ID or app-specific password.");
        string text = await response.Content.ReadAsStringAsync(ct);
        string? etag = response.Headers.TryGetValues("ETag", out var tags) ? tags.FirstOrDefault() : null;
        return new DavResult((int)response.StatusCode, text, response.RequestMessage?.RequestUri ?? url, etag);
    }

    private static IEnumerable<(string Href, Dictionary<XName, XElement> Props)> Multistatus(string xml)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (XmlException) { throw new UserError("iCloud sent back something unreadable."); }
        foreach (var response in doc.Descendants(D + "response"))
        {
            string href = response.Element(D + "href")?.Value.Trim() ?? "";
            var props = new Dictionary<XName, XElement>();
            foreach (var ps in response.Elements(D + "propstat"))
            {
                if (!(ps.Element(D + "status")?.Value ?? "").Contains(" 200 ")) continue;
                foreach (var child in ps.Element(D + "prop")?.Elements() ?? Enumerable.Empty<XElement>())
                    props[child.Name] = child;
            }
            yield return (href, props);
        }
    }

    private static async Task<Uri> Home(SourceContext c, CancellationToken ct)
    {
        string key = c.Settings.ICloudAppleId!;
        if (HomeCache.TryGetValue(key, out var cached)) return cached;

        var r = await Dav(c, "PROPFIND", new Uri(Base), "<d:propfind xmlns:d=\"DAV:\"><d:prop><d:current-user-principal/></d:prop></d:propfind>", 0, ct);
        if (r.Status >= 400) throw new UserError($"iCloud error {r.Status} while finding your account.");
        string? principal = Multistatus(r.Body)
            .Select(x => x.Props.GetValueOrDefault(D + "current-user-principal")?.Element(D + "href")?.Value.Trim())
            .FirstOrDefault(h => !string.IsNullOrEmpty(h));
        if (principal is null) throw new UserError("Couldn't find your iCloud account. Check the app-specific password.");

        r = await Dav(c, "PROPFIND", new Uri(r.Url, principal),
            "<d:propfind xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:prop><c:calendar-home-set/></d:prop></d:propfind>", 0, ct);
        if (r.Status >= 400) throw new UserError($"iCloud error {r.Status} while finding your calendars.");
        string? home = Multistatus(r.Body)
            .Select(x => x.Props.GetValueOrDefault(C + "calendar-home-set")?.Element(D + "href")?.Value.Trim())
            .FirstOrDefault(h => !string.IsNullOrEmpty(h));
        if (home is null) throw new UserError("Couldn't find your iCloud calendars.");
        var uri = new Uri(r.Url, home);
        HomeCache[key] = uri;
        return uri;
    }

    public async Task<List<ItemList>> CalendarsAsync(SourceContext c, CancellationToken ct)
    {
        var home = await Home(c, ct);
        var r = await Dav(c, "PROPFIND", home,
            "<d:propfind xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\"><d:prop><d:displayname/><d:resourcetype/>" +
            "<c:supported-calendar-component-set/><d:current-user-privilege-set/></d:prop></d:propfind>", 1, ct);
        if (r.Status >= 400)
        {
            HomeCache.TryRemove(c.Settings.ICloudAppleId!, out _);
            throw new UserError($"iCloud error {r.Status} while listing calendars.");
        }
        var lists = new List<ItemList>();
        foreach (var (href, props) in Multistatus(r.Body))
        {
            if (!props.TryGetValue(C + "supported-calendar-component-set", out var comps)) continue;
            if (!comps.Elements(C + "comp").Any(e => (string?)e.Attribute("name") == "VEVENT")) continue;
            string name = props.TryGetValue(D + "displayname", out var dn) && dn.Value.Trim().Length > 0 ? dn.Value.Trim() : "Calendar";
            lists.Add(new ItemList { Source = Id, Id = new Uri(r.Url, href).ToString(), Name = name, Writable = CanWrite(props) });
        }
        return lists;
    }

    /// <summary>Read-only shared calendars say so in their privileges. If the server doesn't say, assume it can be written.</summary>
    private static bool CanWrite(Dictionary<XName, XElement> props)
    {
        if (!props.TryGetValue(D + "current-user-privilege-set", out var set)) return true;
        var granted = set.Descendants(D + "privilege").SelectMany(p => p.Elements()).Select(e => e.Name).ToHashSet();
        return granted.Contains(D + "all") || granted.Contains(D + "write") || granted.Contains(D + "write-content");
    }

    public async Task<FetchResult> FetchAsync(SourceContext c, CancellationToken ct)
    {
        var calendars = await CalendarsAsync(c, ct);
        var now = c.Now();
        var perCalendar = await Task.WhenAll(calendars.Select(async cal =>
        {
            var found = new List<Item>();
            try
            {
                if (cal.Writable) await ReadReminders(c, cal, now, found, ct); // reminders are only ever put in writable ones
                if (c.Settings.ShowICloudEvents) await ReadEvents(c, cal, now, found, ct);
            }
            catch (UserError e) { return (cal, found: new List<Item>(), error: (string?)e.Message); }
            return (cal, found, error: (string?)null);
        }));
        // One broken calendar doesn't stop the others: it's reported, and the app keeps what it showed last time.
        var failed = perCalendar.Where(x => x.error is not null).ToList();
        if (failed.Count == 0) return new FetchResult(calendars, perCalendar.SelectMany(x => x.found).ToList());
        string errors = string.Join(" ", failed.Select(x => x.error).Distinct());
        if (failed.Count == perCalendar.Length) throw new UserError(errors);
        return new FetchResult(calendars, perCalendar.SelectMany(x => x.found).ToList(),
            errors + " Your other calendars are up to date.", failed.Select(x => x.cal).ToList());
    }

    private const string Prop = "<d:prop><d:getetag/><c:calendar-data/></d:prop>";

    private async Task ReadReminders(SourceContext c, ItemList cal, DateTime now, List<Item> into, CancellationToken ct)
    {
        var url = new Uri(cal.Id);
        string byUid = "<c:calendar-query xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">" + Prop +
                       "<c:filter><c:comp-filter name=\"VCALENDAR\"><c:comp-filter name=\"VEVENT\"><c:prop-filter name=\"UID\">" +
                       $"<c:text-match collation=\"i;octet\">{Ics.UidPrefix}</c:text-match>" +
                       "</c:prop-filter></c:comp-filter></c:comp-filter></c:filter></c:calendar-query>";
        var r = await Dav(c, "REPORT", url, byUid, 1, ct);
        if (r.Status >= 400)
        {
            // Some servers refuse the UID filter: fall back to a wide date window and filter here.
            r = await Dav(c, "REPORT", url, RangeQuery(now.Date.AddYears(-1), now.Date.AddYears(3), expand: false), 1, ct);
            if (r.Status >= 400) throw new UserError($"iCloud error {r.Status} while reading \"{cal.Name}\".");
        }
        foreach (var (href, props) in Multistatus(r.Body))
        {
            if (!props.TryGetValue(C + "calendar-data", out var data) || string.IsNullOrEmpty(data.Value)) continue;
            var ev = Ics.ParseEvents(data.Value).FirstOrDefault(e => e.Uid.StartsWith(Ics.UidPrefix, StringComparison.Ordinal));
            if (ev is null || ev.Cancelled || ev.Summary.StartsWith(Ics.DoneMark, StringComparison.Ordinal) || ev.Summary.Trim().Length == 0) continue;
            into.Add(new Item
            {
                Source = Id, ListId = cal.Id, ListName = cal.Name, Id = new Uri(r.Url, href).ToString(),
                Title = ev.Summary, Notes = ev.Description, When = ev.Start, AllDay = ev.AllDay,
                Kind = ItemKind.Reminder, CanComplete = true, Repeat = Repeats.FromRRule(ev.Rrule), AlertBefore = ev.Alert,
            });
        }
    }

    private async Task ReadEvents(SourceContext c, ItemList cal, DateTime now, List<Item> into, CancellationToken ct)
    {
        DateTime from = now.Date, to = now.Date.AddDays(Math.Clamp(c.Settings.EventDaysAhead, 1, 90));
        var r = await Dav(c, "REPORT", new Uri(cal.Id), RangeQuery(from, to, expand: true), 1, ct);
        if (r.Status >= 400) throw new UserError($"iCloud error {r.Status} while reading events in \"{cal.Name}\".");
        foreach (var (href, props) in Multistatus(r.Body))
        {
            if (!props.TryGetValue(C + "calendar-data", out var data) || string.IsNullOrEmpty(data.Value)) continue;
            foreach (var ev in Ics.ParseEvents(data.Value))
            {
                if (ev.Uid.StartsWith(Ics.UidPrefix, StringComparison.Ordinal) || ev.Cancelled || ev.Start is not DateTime start) continue;
                // Keep anything that overlaps the window (a 3-day trip that started yesterday still shows).
                // Drops a repeating event the server didn't expand, whose first date is long gone.
                var end = ev.End ?? (ev.AllDay ? start.AddDays(1) : start);
                if (start >= to || (start < from && end <= from)) continue;
                into.Add(new Item
                {
                    Source = Id, ListId = cal.Id, ListName = cal.Name,
                    Id = new Uri(r.Url, href) + "#" + (ev.RecurrenceId ?? start.Ticks.ToString()),
                    Title = ev.Summary.Trim().Length > 0 ? ev.Summary : "(No title)", Notes = ev.Description,
                    When = start, AllDay = ev.AllDay, Kind = ItemKind.Event, CanComplete = false, Url = ev.Url,
                });
            }
        }
    }

    private static string RangeQuery(DateTime fromLocal, DateTime toLocal, bool expand)
    {
        string s = Ics.UtcStamp(Ics.ToUtc(fromLocal)), e = Ics.UtcStamp(Ics.ToUtc(toLocal));
        string data = expand ? $"<c:calendar-data><c:expand start=\"{s}\" end=\"{e}\"/></c:calendar-data>" : "<c:calendar-data/>";
        return "<c:calendar-query xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">" +
               $"<d:prop><d:getetag/>{data}</d:prop>" +
               "<c:filter><c:comp-filter name=\"VCALENDAR\"><c:comp-filter name=\"VEVENT\">" +
               $"<c:time-range start=\"{s}\" end=\"{e}\"/></c:comp-filter></c:comp-filter></c:filter></c:calendar-query>";
    }

    /// <summary>The calendar new reminders go in: the one picked in Settings, else one called "Reminders", else the first.</summary>
    public static ItemList PickDefault(SourceContext c, List<ItemList> calendars)
    {
        calendars = calendars.Where(x => x.Writable).ToList();
        if (calendars.Count == 0) throw new UserError("No iCloud calendars you can add to were found.");
        return calendars.FirstOrDefault(x => x.Id == c.Settings.ICloudCalendarUrl)
               ?? calendars.FirstOrDefault(x => x.Name.Equals("Reminders", StringComparison.OrdinalIgnoreCase))
               ?? calendars[0];
    }

    public async Task<Item> AddAsync(SourceContext c, string? listId, NewItem item, CancellationToken ct)
    {
        if (item.When is not When when)
            throw new UserError("An iCloud reminder needs a day, because the iPhone alert is a calendar alert.");
        var calendars = await CalendarsAsync(c, ct);
        var cal = listId is null ? PickDefault(c, calendars)
            : calendars.FirstOrDefault(x => x.Id == listId) ?? throw new UserError("That iCloud calendar wasn't found.");
        if (!cal.Writable) throw new UserError($"The iCloud calendar \"{cal.Name}\" is read only.");
        string uid = Ics.UidPrefix + Guid.NewGuid();
        var url = new Uri(cal.Id.TrimEnd('/') + "/" + uid + ".ics");
        string ics = Ics.BuildReminder(item.Title, when.At, when.AllDay, item.Notes, c.Settings.Notify.AllDayAt, uid, DateTime.UtcNow,
            item.Repeat, item.AlertBefore, done: false);
        var r = await Dav(c, "PUT", url, ics, null, ct, "text/calendar; charset=utf-8", new() { ["If-None-Match"] = "*" });
        if (r.Status >= 400) throw new UserError($"iCloud error {r.Status} while adding the reminder.");
        return new Item
        {
            Source = Id, ListId = cal.Id, ListName = cal.Name, Id = url.ToString(), Title = item.Title, Notes = item.Notes,
            When = when.At, AllDay = when.AllDay, Kind = ItemKind.Reminder, CanComplete = true,
            Repeat = item.Repeat, AlertBefore = item.AlertBefore,
        };
    }

    private sealed record Ours(Uri Url, string? ETag, IcsEvent Event);

    /// <summary>Reads one of this app's reminders fresh from iCloud. Anything else is never changed.</summary>
    private static async Task<Ours> ReadOursAsync(SourceContext c, Item item, CancellationToken ct)
    {
        var r = await Dav(c, "GET", new Uri(item.Id), null, null, ct);
        if (r.Status == 404) throw new UserError("That reminder isn't in iCloud any more. Refresh to update the list.");
        if (r.Status >= 400) throw new UserError($"iCloud error {r.Status} while reading the reminder.");
        var ev = Ics.ParseEvents(r.Body).FirstOrDefault();
        if (ev is null || !ev.Uid.StartsWith(Ics.UidPrefix, StringComparison.Ordinal))
            throw new UserError("That calendar event wasn't made by Reminders, so it was left alone.");
        return new Ours(r.Url, r.ETag, ev);
    }

    private static async Task PutAsync(SourceContext c, Ours ours, string ics, CancellationToken ct)
    {
        var extra = new Dictionary<string, string>();
        if (ours.ETag is not null) extra["If-Match"] = ours.ETag;
        var put = await Dav(c, "PUT", ours.Url, ics, null, ct, "text/calendar; charset=utf-8", extra);
        if (put.Status == 412) throw new UserError("That reminder changed somewhere else. Refresh and try again.");
        if (put.Status >= 400) throw new UserError($"iCloud error {put.Status} while updating the reminder.");
    }

    private static string Title(IcsEvent ev) =>
        ev.Summary.StartsWith(Ics.DoneMark, StringComparison.Ordinal) ? ev.Summary[Ics.DoneMark.Length..] : ev.Summary;

    public async Task<Item> UpdateAsync(SourceContext c, Item item, ReminderEdit edit, CancellationToken ct)
    {
        if (edit.When is not When when) throw new UserError("An iCloud reminder needs a day, because the iPhone alert is a calendar alert.");
        var ours = await ReadOursAsync(c, item, ct);
        string ics = Ics.BuildReminder(edit.Title, when.At, when.AllDay, edit.Notes, c.Settings.Notify.AllDayAt, ours.Event.Uid,
            DateTime.UtcNow, edit.Repeat, edit.AlertBefore, done: false);
        await PutAsync(c, ours, ics, ct);
        var updated = item.Copy();
        updated.Title = edit.Title; updated.Notes = edit.Notes; updated.When = when.At; updated.AllDay = when.AllDay;
        updated.Repeat = edit.Repeat; updated.AlertBefore = edit.AlertBefore;
        return updated;
    }

    public async Task DeleteAsync(SourceContext c, Item item, CancellationToken ct)
    {
        var ours = await ReadOursAsync(c, item, ct);
        var extra = new Dictionary<string, string>();
        if (ours.ETag is not null) extra["If-Match"] = ours.ETag;
        var r = await Dav(c, "DELETE", ours.Url, null, null, ct, extra: extra);
        if (r.Status == 412) throw new UserError("That reminder changed somewhere else. Refresh and try again.");
        if (r.Status >= 400 && r.Status != 404) throw new UserError($"iCloud error {r.Status} while deleting the reminder.");
    }

    public async Task SetDoneAsync(SourceContext c, Item item, bool done, CancellationToken ct)
    {
        var ours = await ReadOursAsync(c, item, ct);
        var ev = ours.Event;
        if (ev.Start is not DateTime start) throw new UserError("That reminder has no date in iCloud.");
        // Rebuilt from what iCloud has now, so its repeat and alert are kept (and the alert comes back on undo).
        string ics = Ics.BuildReminder(Title(ev), start, ev.AllDay, ev.Description, c.Settings.Notify.AllDayAt, ev.Uid,
            DateTime.UtcNow, Repeats.FromRRule(ev.Rrule), ev.Alert, done);
        await PutAsync(c, ours, ics, ct);
    }
}
