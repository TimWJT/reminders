using System.Globalization;
using System.Text.RegularExpressions;

namespace Reminders.Core;

public enum Repeat { None, Daily, Weekdays, Weekly, Fortnightly, Monthly, Yearly }

/// <summary>What a reminder should become when it's edited. Every field is the new value (not "unchanged").</summary>
public sealed record ReminderEdit(string Title, When? When, string Notes, Repeat Repeat = Repeat.None, int? AlertBefore = null);

/// <summary>Repeating reminders. Ticking one off moves it to its next date instead of removing it.</summary>
public static partial class Repeats
{
    public static readonly (string Label, Repeat Value)[] Options =
    {
        ("Doesn't repeat", Repeat.None), ("Every day", Repeat.Daily), ("Every weekday (Mon–Fri)", Repeat.Weekdays),
        ("Every week", Repeat.Weekly), ("Every 2 weeks", Repeat.Fortnightly), ("Every month", Repeat.Monthly), ("Every year", Repeat.Yearly),
    };

    public static string Label(Repeat r) => Options.First(o => o.Value == r).Label;

    /// <summary>Short form for lists: "repeats weekly".</summary>
    public static string Short(Repeat r) => r switch
    {
        Repeat.Daily => "daily", Repeat.Weekdays => "weekdays", Repeat.Weekly => "weekly",
        Repeat.Fortnightly => "every 2 weeks", Repeat.Monthly => "monthly", Repeat.Yearly => "yearly", _ => "",
    };

    public static Repeat Parse(string? text)
    {
        string t = Regex.Replace((text ?? "").Trim().ToLowerInvariant(), @"\s+", " ");
        return t switch
        {
            "" or "none" or "no" or "never" or "off" or "once" => Repeat.None,
            "daily" or "every day" or "day" or "everyday" => Repeat.Daily,
            "weekdays" or "every weekday" or "weekday" or "mon-fri" => Repeat.Weekdays,
            "weekly" or "every week" or "week" => Repeat.Weekly,
            "fortnightly" or "every 2 weeks" or "every two weeks" or "biweekly" or "2 weeks" => Repeat.Fortnightly,
            "monthly" or "every month" or "month" => Repeat.Monthly,
            "yearly" or "every year" or "annually" or "year" => Repeat.Yearly,
            _ => throw new UserError($"Couldn't understand repeat \"{text}\". Use daily, weekdays, weekly, fortnightly, monthly or yearly."),
        };
    }

    public static DateTime Next(DateTime when, Repeat r) => r switch
    {
        Repeat.Daily => when.AddDays(1),
        Repeat.Weekdays => when.AddDays(when.DayOfWeek switch { DayOfWeek.Friday => 3, DayOfWeek.Saturday => 2, _ => 1 }),
        Repeat.Weekly => when.AddDays(7),
        Repeat.Fortnightly => when.AddDays(14),
        Repeat.Monthly => when.AddMonths(1),
        Repeat.Yearly => when.AddYears(1),
        _ => when,
    };

    /// <summary>Advances <paramref name="start"/> by <paramref name="steps"/> occurrences, keeping the anchor day-of-month.</summary>
    internal static DateTime Step(DateTime start, Repeat r, int steps, int? anchorDay = null)
    {
        if (steps <= 0 || r == Repeat.None) return start;
        return r switch
        {
            Repeat.Daily => start.AddDays(steps),
            Repeat.Weekdays => StepWeekdays(start, steps),
            Repeat.Weekly => start.AddDays(7L * steps),
            Repeat.Fortnightly => start.AddDays(14L * steps),
            Repeat.Monthly => ClampDay(start.AddMonths(steps), anchorDay),
            Repeat.Yearly => ClampDay(start.AddYears(steps), anchorDay),
            _ => start,
        };
    }

    private static DateTime ClampDay(DateTime target, int? anchorDay)
    {
        if (anchorDay is not int d || d <= target.Day) return target;
        int day = Math.Min(d, DateTime.DaysInMonth(target.Year, target.Month));
        return new DateTime(target.Year, target.Month, day, target.Hour, target.Minute, target.Second, target.Kind);
    }

    private static DateTime StepWeekdays(DateTime start, int steps)
    {
        var first = Next(start, Repeat.Weekdays);
        int rem = steps - 1;
        var w = first.AddDays(7L * (rem / 5));
        for (int i = 0; i < rem % 5; i++) w = Next(w, Repeat.Weekdays);
        return w;
    }

    private static int EstimateSteps(DateTime start, Repeat r, DateTime target)
    {
        if (target <= start) return 0;
        double days = (target.Date - start.Date).TotalDays;
        return r switch
        {
            Repeat.Daily => Math.Max(0, (int)days - 1),
            Repeat.Weekdays => Math.Max(0, (int)(days * 5.0 / 7.0) - 5),
            Repeat.Weekly => Math.Max(0, (int)(days / 7.0) - 1),
            Repeat.Fortnightly => Math.Max(0, (int)(days / 14.0) - 1),
            Repeat.Monthly => Math.Max(0, (target.Year - start.Year) * 12 + (target.Month - start.Month) - 1),
            Repeat.Yearly => Math.Max(0, (target.Year - start.Year) - 1),
            _ => 0,
        };
    }

    /// <summary>The next date after ticking off: at least one step on, and not in the past.</summary>
    public static DateTime Advance(DateTime when, bool allDay, Repeat r, DateTime now, int? anchorDay = null)
    {
        if (r == Repeat.None) return when;
        int k = Math.Max(1, EstimateSteps(when, r, now));
        for (int i = 0; i < 5000; i++, k++)
        {
            var w = Step(when, r, k, anchorDay);
            if (allDay ? w.Date > now.Date : w > now) return w;
        }
        return Step(when, r, k, anchorDay);
    }

    /// <summary>Every date the reminder lands on from its date onward, within [from, to).</summary>
    public static IEnumerable<DateTime> Occurrences(DateTime start, Repeat r, DateTime from, DateTime to, int? anchorDay = null)
    {
        if (r == Repeat.None)
        {
            if (start < to && (start >= from || (start.Date >= from.Date && start.Date < to.Date)))
                yield return start;
            yield break;
        }
        int k = EstimateSteps(start, r, from);
        for (int i = 0; i < 1000; i++, k++)
        {
            DateTime w;
            try { w = Step(start, r, k, anchorDay); }
            catch (ArgumentOutOfRangeException) { yield break; }
            if (w >= to) yield break;
            if (w >= from || (w.Date >= from.Date && w.Date < to.Date)) yield return w;
        }
    }

    public static string? ToRRule(Repeat r) => r switch
    {
        Repeat.Daily => "FREQ=DAILY",
        Repeat.Weekdays => "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR",
        Repeat.Weekly => "FREQ=WEEKLY",
        Repeat.Fortnightly => "FREQ=WEEKLY;INTERVAL=2",
        Repeat.Monthly => "FREQ=MONTHLY",
        Repeat.Yearly => "FREQ=YEARLY",
        _ => null,
    };

    public static Repeat FromRRule(string? rrule)
    {
        if (string.IsNullOrWhiteSpace(rrule)) return Repeat.None;
        var parts = rrule.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim().ToUpperInvariant(), p => p[1].Trim().ToUpperInvariant());
        string freq = parts.GetValueOrDefault("FREQ", "");
        int interval = int.TryParse(parts.GetValueOrDefault("INTERVAL", "1"), out int n) ? n : 1;
        return (freq, interval) switch
        {
            ("DAILY", 1) => Repeat.Daily,
            ("WEEKLY", 1) when parts.GetValueOrDefault("BYDAY") == "MO,TU,WE,TH,FR" => Repeat.Weekdays,
            ("WEEKLY", 1) => Repeat.Weekly,
            ("WEEKLY", 2) => Repeat.Fortnightly,
            ("MONTHLY", 1) => Repeat.Monthly,
            ("YEARLY", 1) => Repeat.Yearly,
            _ => Repeat.None,
        };
    }
}

/// <summary>
/// When a reminder pops up, per reminder: minutes before its time. Null = at the time (day-only: at the
/// day-only alert time in Settings). <see cref="None"/> = no pop-up and no iPhone alert.
/// </summary>
public static partial class Alerts
{
    public const int None = -1;

    public static readonly (string Label, int? Value)[] Options =
    {
        ("At the time", null), ("5 min before", 5), ("10 min before", 10), ("15 min before", 15), ("30 min before", 30),
        ("1 hour before", 60), ("2 hours before", 120), ("1 day before", 1440), ("No alert", None),
    };

    public static string Label(int? minutes)
    {
        foreach (var (label, value) in Options) if (value == minutes) return label;
        return minutes switch
        {
            null or 0 => "At the time",
            None => "No alert",
            int m when m % 1440 == 0 => $"{m / 1440} days before",
            int m when m % 60 == 0 => $"{m / 60} hours before",
            int m => $"{m} min before",
        };
    }

    /// <summary>"15m", "1 hour before", "1d", "none", "at the time".</summary>
    public static int? Parse(string? text)
    {
        string t = (text ?? "").Trim().ToLowerInvariant();
        if (t is "" or "0" or "on time" or "at time" or "at the time" or "default") return null;
        if (t is "none" or "no" or "off" or "never" or "no alert" or "silent") return None;
        var m = Amount().Match(t);
        if (!m.Success) throw new UserError($"Couldn't understand alert \"{text}\". Try 15m, 1h, 1d or none.");
        int n = 1;
        if (m.Groups["n"].Success && (!int.TryParse(m.Groups["n"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n <= 0 || n > 40320))
            throw new UserError("An alert can be up to 4 weeks before.");
        string u = m.Groups["u"].Value;
        long minutes = u.StartsWith('d') ? (long)n * 1440 : u.StartsWith('h') ? (long)n * 60 : n;
        if (minutes is <= 0 or > 40320) throw new UserError("An alert can be up to 4 weeks before.");
        return (int)minutes;
    }

    [GeneratedRegex(@"^(?:(?<n>\d+)|an?)\s*(?<u>m|mins?|minutes?|h|hrs?|hours?|d|days?)(?:\s*(?:before|early|earlier))?$")]
    private static partial Regex Amount();
}
