using System.Globalization;
using System.Text;

namespace Reminders.Core;

public sealed class IcsEvent
{
    public string Uid { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Description { get; set; } = "";
    public string? Url { get; set; }
    public DateTime? Start { get; set; }
    /// <summary>DTEND (for all-day events, the day after the last day).</summary>
    public DateTime? End { get; set; }
    public bool AllDay { get; set; }
    public string? RecurrenceId { get; set; }
    public bool Cancelled { get; set; }
    public string? Rrule { get; set; }
    /// <summary>This app's own note of the reminder's alert (X-REMINDERS-ALERT), in minutes before.</summary>
    public int? Alert { get; set; }
}

/// <summary>Just enough iCalendar (.ics) to read events and write reminder events.</summary>
public static class Ics
{
    /// <summary>Every event this app makes has a UID starting with this, so it never touches anything else.</summary>
    public const string UidPrefix = "reminders-";
    /// <summary>Ticked-off reminders get this in front of their title (and lose their alert).</summary>
    public const string DoneMark = "✓ ";
    public const int EventMinutes = 15;

    public static List<string> Unfold(string text)
    {
        var lines = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t') && lines.Count > 0)
                lines[^1] += raw[1..];
            else
                lines.Add(raw);
        }
        return lines;
    }

    public static string Unescape(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if (ch == '\\' && i + 1 < value.Length)
            {
                char next = value[++i];
                sb.Append(next is 'n' or 'N' ? '\n' : next);
            }
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string Escape(string value) =>
        value.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r", "").Replace("\n", "\\n");

    /// <summary>Splits "NAME;PARAM=x:value" at the colon that isn't inside a quoted parameter.</summary>
    private static (string head, string value)? Split(string line)
    {
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ':' && !quoted) return (line[..i], line[(i + 1)..]);
        }
        return null;
    }

    private static string NameOf(string head)
    {
        int semi = head.IndexOf(';');
        return (semi < 0 ? head : head[..semi]).ToUpperInvariant();
    }

    public static List<IcsEvent> ParseEvents(string text)
    {
        var events = new List<IcsEvent>();
        IcsEvent? current = null;
        int nested = 0;
        foreach (var line in Unfold(text))
        {
            if (line.Length == 0) continue;
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase)) { current = new IcsEvent(); nested = 0; continue; }
            if (current is null) continue;
            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase)) { events.Add(current); current = null; continue; }
            if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase)) { nested++; continue; }
            if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase)) { nested--; continue; }
            if (nested > 0 || Split(line) is not (string head, string value)) continue;
            switch (NameOf(head))
            {
                case "UID": current.Uid = value.Trim(); break;
                case "SUMMARY": current.Summary = Unescape(value); break;
                case "DESCRIPTION": current.Description = Unescape(value); break;
                case "URL": current.Url = value.Trim(); break;
                case "DTSTART": (current.Start, current.AllDay) = ParseDate(head, value); break;
                case "DTEND": current.End = ParseDate(head, value).when; break;
                case "RECURRENCE-ID": current.RecurrenceId = value.Trim(); break;
                case "STATUS": current.Cancelled = value.Trim().Equals("CANCELLED", StringComparison.OrdinalIgnoreCase); break;
                case "RRULE": current.Rrule = value.Trim(); break;
                case "X-REMINDERS-ALERT":
                    if (int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int alert)) current.Alert = alert;
                    break;
            }
        }
        return events;
    }

    /// <summary>Reads a DTSTART-style value into local time. Date-only values are all-day.</summary>
    public static (DateTime? when, bool allDay) ParseDate(string head, string value)
    {
        value = value.Trim();
        string? tzid = null;
        foreach (var part in head.Split(';').Skip(1))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals("TZID", StringComparison.OrdinalIgnoreCase)) tzid = kv[1].Trim('"');
        }
        if (value.Length == 8 && DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return (day.Date, true);

        bool utc = value.EndsWith('Z');
        string core = utc ? value[..^1] : value;
        if (!DateTime.TryParseExact(core, new[] { "yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm" }, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var t))
            return (null, false);

        if (utc) return (Local(DateTime.SpecifyKind(t, DateTimeKind.Utc).ToLocalTime()), false);
        if (tzid is not null && FindZone(tzid) is TimeZoneInfo zone)
        {
            try { return (Local(TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), zone, TimeZoneInfo.Local)), false); }
            catch (ArgumentException) { }
        }
        return (t, false); // floating time: same clock time wherever you are
    }

    private static TimeZoneInfo? FindZone(string id)
    {
        foreach (var candidate in new[] { id, id[(id.LastIndexOf('/') + 1)..] })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(candidate); }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { }
        }
        // "/mozilla.org/.../America/Argentina/Buenos_Aires" style ids: try the last two and three parts.
        var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int take = 2; take <= Math.Min(3, parts.Length); take++)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(string.Join('/', parts[^take..])); }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { }
        }
        return null;
    }

    public static DateTime Local(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Unspecified);

    public static DateTime ToUtc(DateTime local)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        // A time skipped when the clocks go forward (say 1:30am that night) means the same time an hour later.
        if (TimeZoneInfo.Local.IsInvalidTime(local)) local = local.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local);
    }

    public static string UtcStamp(DateTime utc) => utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    /// <summary>"PT0S", "PT9H", "PT8H30M": an alert this long after the event starts (all-day: after midnight).</summary>
    public static string Trigger(TimeSpan after)
    {
        after = TimeSpan.FromMinutes(Math.Floor(after.TotalMinutes));
        if (after <= TimeSpan.Zero) return "PT0S";
        var sb = new StringBuilder("P");
        if (after.Days > 0) sb.Append(after.Days).Append('D');
        if (after.Hours > 0 || after.Minutes > 0) sb.Append('T');
        if (after.Hours > 0) sb.Append(after.Hours).Append('H');
        if (after.Minutes > 0) sb.Append(after.Minutes).Append('M');
        return sb.ToString();
    }

    /// <summary>A TRIGGER value that may be before the start: "-PT15M".</summary>
    public static string SignedTrigger(TimeSpan offset) => offset < TimeSpan.Zero ? "-" + Trigger(-offset) : Trigger(offset);

    private static IEnumerable<string> Alarm(bool allDay, TimeSpan allDayAlert, int? alertBefore = null)
    {
        if (alertBefore == Alerts.None) return Array.Empty<string>();
        var before = TimeSpan.FromMinutes(Math.Max(0, alertBefore ?? 0));
        var offset = (allDay ? allDayAlert : TimeSpan.Zero) - before;
        return new[]
        {
            "BEGIN:VALARM", "UID:" + Guid.NewGuid(), "ACTION:DISPLAY", "DESCRIPTION:Reminder",
            "TRIGGER:" + SignedTrigger(offset), "END:VALARM",
        };
    }

    /// <summary>A calendar event with an alert. Timed: a short event that alerts as it starts. Day only: an all-day event that alerts at <paramref name="allDayAlert"/>.</summary>
    public static string BuildReminder(string title, DateTime when, bool allDay, string notes, TimeSpan allDayAlert, string uid, DateTime utcNow) =>
        BuildReminder(title, when, allDay, notes, allDayAlert, uid, utcNow, Repeat.None, null, done: false);

    /// <summary>The full reminder event, with its repeat, its alert, and (when ticked off) the tick and no alert.</summary>
    public static string BuildReminder(string title, DateTime when, bool allDay, string notes, TimeSpan allDayAlert, string uid,
        DateTime utcNow, Repeat repeat, int? alertBefore, bool done)
    {
        string now = UtcStamp(utcNow);
        if (done && !title.StartsWith(DoneMark, StringComparison.Ordinal)) title = DoneMark + title;
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Reminders//EN", "CALSCALE:GREGORIAN", "BEGIN:VEVENT",
            "UID:" + uid, "DTSTAMP:" + now, "CREATED:" + now, "SUMMARY:" + Escape(title),
            "TRANSP:TRANSPARENT", // doesn't show you as busy
        };
        if (!string.IsNullOrWhiteSpace(notes)) lines.Add("DESCRIPTION:" + Escape(notes));
        if (allDay)
        {
            lines.Add("DTSTART;VALUE=DATE:" + when.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            lines.Add("DTEND;VALUE=DATE:" + when.Date.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }
        else if (repeat != Repeat.None)
        {
            // Floating local time (RFC 5545) needs no VTIMEZONE and preserves wall-clock time across DST.
            var start = Local(when);
            if (TimeZoneInfo.Local.IsInvalidTime(start)) start = start.AddHours(1);
            lines.Add("DTSTART:" + start.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
            lines.Add("DTEND:" + start.AddMinutes(EventMinutes).ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
        }
        else
        {
            var start = ToUtc(when);
            lines.Add("DTSTART:" + UtcStamp(start));
            lines.Add("DTEND:" + UtcStamp(start.AddMinutes(EventMinutes)));
        }
        if (Repeats.ToRRule(repeat) is string rrule) lines.Add("RRULE:" + rrule);
        if (alertBefore is int a) lines.Add("X-REMINDERS-ALERT:" + a.ToString(CultureInfo.InvariantCulture));
        if (!done) lines.AddRange(Alarm(allDay, allDayAlert, alertBefore));
        lines.AddRange(new[] { "END:VEVENT", "END:VCALENDAR" });
        return string.Join("\r\n", lines.Select(Fold)) + "\r\n";
    }

    /// <summary>Marks the event done (tick in front of the title, alerts removed) or not done (tick removed, alert put back).</summary>
    public static string SetDone(string text, bool done, TimeSpan allDayAlert)
    {
        var output = new List<string>();
        bool inEvent = false, skippingAlarm = false, hasAlarm = false, dateOnly = false;
        int depth = 0;
        foreach (var line in Unfold(text))
        {
            if (line.Length == 0) continue;
            if (!inEvent)
            {
                if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase)) { inEvent = true; depth = 0; hasAlarm = false; dateOnly = false; }
                output.Add(line);
                continue;
            }
            if (skippingAlarm)
            {
                if (line.Equals("END:VALARM", StringComparison.OrdinalIgnoreCase)) { skippingAlarm = false; depth--; }
                continue;
            }
            if (depth == 0 && line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (!done && !hasAlarm) output.AddRange(Alarm(dateOnly, allDayAlert));
                inEvent = false;
                output.Add(line);
                continue;
            }
            if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase))
            {
                depth++;
                if (depth == 1 && line.Equals("BEGIN:VALARM", StringComparison.OrdinalIgnoreCase))
                {
                    if (done) { skippingAlarm = true; continue; }
                    hasAlarm = true;
                }
                output.Add(line);
                continue;
            }
            if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase)) { depth--; output.Add(line); continue; }

            if (depth == 0 && Split(line) is (string head, string value))
            {
                string name = NameOf(head);
                if (name == "SUMMARY")
                {
                    string title = value.StartsWith(DoneMark, StringComparison.Ordinal) ? value[DoneMark.Length..] : value;
                    output.Add(head + ":" + (done ? DoneMark : "") + title);
                    continue;
                }
                if (name == "DTSTART")
                    dateOnly = head.Contains("VALUE=DATE", StringComparison.OrdinalIgnoreCase) && !head.Contains("VALUE=DATE-TIME", StringComparison.OrdinalIgnoreCase)
                               || value.Trim().Length == 8;
            }
            output.Add(line);
        }
        return string.Join("\r\n", output.Select(Fold)) + "\r\n";
    }

    /// <summary>Wraps lines longer than 75 bytes, as the iCalendar format asks.</summary>
    internal static string Fold(string line)
    {
        if (Encoding.UTF8.GetByteCount(line) <= 75) return line;
        var sb = new StringBuilder();
        int count = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            int size = rune.Utf8SequenceLength;
            if (count + size > 75) { sb.Append("\r\n "); count = 1; }
            sb.Append(rune.ToString());
            count += size;
        }
        return sb.ToString();
    }
}
