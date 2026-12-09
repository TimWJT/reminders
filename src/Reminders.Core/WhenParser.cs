using System.Globalization;
using System.Text.RegularExpressions;

namespace Reminders.Core;

/// <summary>
/// Understands the way people type dates: "fri 3pm", "tomorrow", "in 2 hours", "5 dec 9:30am",
/// "next monday at noon", "2026-12-05 15:00". Only a day = an all-day reminder.
/// </summary>
public static partial class WhenParser
{
    public const string Examples = "Try \"fri 3pm\", \"tomorrow\", \"in 2 hours\", \"5 dec 9am\" or \"2026-12-05 15:00\".";

    private static readonly Dictionary<string, DayOfWeek> Days = new()
    {
        ["mon"] = DayOfWeek.Monday, ["monday"] = DayOfWeek.Monday,
        ["tue"] = DayOfWeek.Tuesday, ["tues"] = DayOfWeek.Tuesday, ["tuesday"] = DayOfWeek.Tuesday,
        ["wed"] = DayOfWeek.Wednesday, ["weds"] = DayOfWeek.Wednesday, ["wednesday"] = DayOfWeek.Wednesday,
        ["thu"] = DayOfWeek.Thursday, ["thur"] = DayOfWeek.Thursday, ["thurs"] = DayOfWeek.Thursday, ["thursday"] = DayOfWeek.Thursday,
        ["fri"] = DayOfWeek.Friday, ["friday"] = DayOfWeek.Friday,
        ["sat"] = DayOfWeek.Saturday, ["saturday"] = DayOfWeek.Saturday,
        ["sun"] = DayOfWeek.Sunday, ["sunday"] = DayOfWeek.Sunday,
    };

    private static readonly Dictionary<string, int> Months = new()
    {
        ["jan"] = 1, ["january"] = 1, ["feb"] = 2, ["february"] = 2, ["mar"] = 3, ["march"] = 3,
        ["apr"] = 4, ["april"] = 4, ["may"] = 5, ["jun"] = 6, ["june"] = 6, ["jul"] = 7, ["july"] = 7,
        ["aug"] = 8, ["august"] = 8, ["sep"] = 9, ["sept"] = 9, ["september"] = 9, ["oct"] = 10, ["october"] = 10,
        ["nov"] = 11, ["november"] = 11, ["dec"] = 12, ["december"] = 12,
    };

    private static readonly Dictionary<string, int> Numbers = new()
    {
        ["a"] = 1, ["an"] = 1, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5,
        ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10, ["couple"] = 2, ["few"] = 3,
    };

    private static readonly HashSet<string> Filler = new() { "on", "at", "by", "due", "the", "this", "coming", "of", "for", "before" };

    public static When Parse(string? input, DateTime now, bool? monthFirst = null) =>
        TryParse(input, now, out var when, out var error, monthFirst) ? when : throw new UserError(error);

    public static bool TryParse(string? input, DateTime now, out When result, out string error, bool? monthFirst = null)
    {
        result = default;
        error = "";
        string raw = (input ?? "").Trim();
        if (raw.Length == 0) { error = "Enter a day or time. " + Examples; return false; }

        // Exact forms first (what an AI or a script would send).
        if (DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var isoDay))
        { result = new When(isoDay.Date, true); return true; }
        if (DateTime.TryParseExact(raw, new[] { "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm:ss" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var isoTime))
        { result = new When(Ics.Local(isoTime.AddSeconds(-isoTime.Second)), false); return true; }

        string s = raw.ToLowerInvariant();
        s = Ordinal().Replace(s, "$1");
        s = Regex.Replace(s, @"[,!?]", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim().TrimEnd('.');

        var today = now.Date;

        // "in 2 hours", "in half an hour", "in 3 days"
        var rel = Relative().Match(s);
        if (rel.Success)
        {
            double n = rel.Groups["half"].Success ? 0.5
                : int.TryParse(rel.Groups["n"].Value, out int k) ? k
                : Numbers.GetValueOrDefault(rel.Groups["n"].Value, -1);
            if (n <= 0) { error = $"Couldn't understand \"{raw}\". {Examples}"; return false; }
            string unit = rel.Groups["unit"].Value;
            try
            {
                if (unit.StartsWith("m") && !unit.StartsWith("mo"))
                {
                    if (n > 52_560_000) { error = $"That's too far in the future. {Examples}"; return false; }
                    result = new When(Trim(now.AddMinutes(n)), false);
                }
                else if (unit.StartsWith("h"))
                {
                    if (n > 876_000) { error = $"That's too far in the future. {Examples}"; return false; }
                    result = new When(Trim(now.AddMinutes(n * 60)), false);
                }
                else if (unit.StartsWith("d"))
                {
                    if (n > 36_500) { error = $"That's too far in the future. {Examples}"; return false; }
                    result = new When(today.AddDays(Math.Round(n)), true);
                }
                else if (unit.StartsWith("w"))
                {
                    if (n > 5_200) { error = $"That's too far in the future. {Examples}"; return false; }
                    result = new When(today.AddDays(Math.Round(n * 7)), true);
                }
                else
                {
                    if (n > 1_200) { error = $"That's too far in the future. {Examples}"; return false; }
                    result = new When(today.AddMonths((int)Math.Max(1, Math.Round(n))), true);
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                error = $"That's too far in the future. {Examples}";
                return false;
            }
            return true;
        }

        // Pull out the time of day, then read what's left as the day.
        TimeSpan? time = null;
        bool impliesToday = false;
        var tm = Clock().Match(s);
        if (tm.Success)
        {
            if (!TryClock(tm, out var t)) { error = $"\"{tm.Value.Trim()}\" isn't a real time. {Examples}"; return false; }
            time = t;
            s = (s[..tm.Index] + " " + s[(tm.Index + tm.Length)..]).Trim();
        }
        else
        {
            var at = BareAt().Match(s); // "at 3" means 3pm, "at 9" means 9am
            if (at.Success && int.TryParse(at.Groups["h"].Value, out int h) && h is >= 1 and <= 12)
            {
                time = TimeSpan.FromHours(h <= 7 ? h + 12 : h == 12 ? 12 : h);
                s = (s[..at.Index] + " " + s[(at.Index + at.Length)..]).Trim();
            }
            else
            {
                var word = TimeWord().Match(s);
                if (word.Success)
                {
                    (time, impliesToday) = word.Value switch
                    {
                        "noon" or "midday" or "lunch" or "lunchtime" => (TimeSpan.FromHours(12), false),
                        "midnight" => (new TimeSpan(23, 59, 0), false),
                        "morning" => (TimeSpan.FromHours(9), false),
                        "afternoon" => (TimeSpan.FromHours(15), false),
                        "evening" => (TimeSpan.FromHours(18), false),
                        "tonight" => (TimeSpan.FromHours(20), true),
                        "eod" => (TimeSpan.FromHours(17), false),
                        _ => ((TimeSpan?)null, false),
                    };
                    s = (s[..word.Index] + " " + s[(word.Index + word.Length)..]).Trim();
                }
            }
        }

        var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Filler.Contains(w)).ToList();
        // "fri 5 dec": the weekday is just a hint when a date follows.
        if (words.Count > 1 && Days.ContainsKey(words[0]) && !TryWeekday(string.Join(' ', words), out _, out _)) words.RemoveAt(0);
        string rest = string.Join(' ', words);
        DateTime? date = null;

        if (rest.Length == 0) { }
        else if (rest is "today" or "tod") date = today;
        else if (rest is "tomorrow" or "tmr" or "tmrw" or "tomorow" or "tommorow" or "tommorrow" or "2moro") date = today.AddDays(1);
        else if (rest is "day after tomorrow") date = today.AddDays(2);
        else if (rest is "next week") date = today.AddDays(7);
        else if (rest is "weekend") date = Next(today, DayOfWeek.Saturday, allowToday: true);
        else if (rest is "end week" or "eow") date = today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
            ? Next(today, DayOfWeek.Friday, false) : Next(today, DayOfWeek.Friday, allowToday: true);
        else if (rest is "end month" or "eom") date = new DateTime(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month));
        else if (TryWeekday(rest, out var dow, out bool saidNext))
        {
            // "mon 11am" on a Monday morning is today; "next mon 11am" is a week away.
            bool todayOk = !saidNext && time is TimeSpan tt && today + tt > now;
            date = Next(today, dow, todayOk && today.DayOfWeek == dow);
        }
        else if (TryCalendarDate(rest, today, monthFirst ?? MonthFirst(), out var d, out var dateError))
            date = d;
        else
        {
            error = dateError ?? $"Couldn't understand \"{raw}\". {Examples}";
            return false;
        }

        if (date is null && time is null) { error = $"Couldn't understand \"{raw}\". {Examples}"; return false; }
        if (date is null)
        {
            date = today;
            if (!impliesToday && today + time!.Value <= now) date = today.AddDays(1); // "3pm" after 3pm means tomorrow
        }
        result = time is TimeSpan at2 ? new When(date.Value + at2, false) : new When(date.Value, true);
        return true;
    }

    private static DateTime Trim(DateTime t) => Ics.Local(new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0));

    private static DateTime Next(DateTime today, DayOfWeek day, bool allowToday)
    {
        int delta = ((int)day - (int)today.DayOfWeek + 7) % 7;
        if (delta == 0 && !allowToday) delta = 7;
        return today.AddDays(delta);
    }

    private static bool TryWeekday(string rest, out DayOfWeek day, out bool saidNext)
    {
        saidNext = rest.StartsWith("next ");
        return Days.TryGetValue(saidNext ? rest[5..] : rest, out day);
    }

    private static bool MonthFirst() =>
        CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern.TrimStart().StartsWith("M", StringComparison.OrdinalIgnoreCase);

    private static bool TryCalendarDate(string rest, DateTime today, bool monthFirst, out DateTime date, out string? error)
    {
        date = default;
        error = null;
        int day, month, year = 0;

        var m = DayMonth().Match(rest);
        var m2 = MonthDay().Match(rest);
        var n = Numeric().Match(rest);
        if (m.Success && Months.TryGetValue(m.Groups["mon"].Value, out month))
        {
            day = int.Parse(m.Groups["d"].Value);
            if (m.Groups["y"].Success) year = int.Parse(m.Groups["y"].Value);
        }
        else if (m2.Success && Months.TryGetValue(m2.Groups["mon"].Value, out month))
        {
            day = int.Parse(m2.Groups["d"].Value);
            if (m2.Groups["y"].Success) year = int.Parse(m2.Groups["y"].Value);
        }
        else if (n.Success)
        {
            int a = int.Parse(n.Groups["a"].Value), b = int.Parse(n.Groups["b"].Value);
            (day, month) = monthFirst ? (b, a) : (a, b);
            if (n.Groups["y"].Success) year = int.Parse(n.Groups["y"].Value);
        }
        else return false;

        if (year is > 0 and < 100) year += 2000;
        error = $"That date doesn't exist. {Examples}";
        if (month is < 1 or > 12 || day < 1) return false;
        if (year > 0)
        {
            if (day > DateTime.DaysInMonth(year, month)) return false;
            date = new DateTime(year, month, day);
            error = null;
            return true;
        }
        // No year: the next time this date comes round. "5 jan" said in December is next January,
        // and "29 feb" is the next leap year's.
        for (int y = today.Year; y <= today.Year + 8; y++)
        {
            if (day > DateTime.DaysInMonth(y, month)) continue;
            date = new DateTime(y, month, day);
            if (date >= today) { error = null; return true; }
        }
        return false;
    }

    private static bool TryClock(Match m, out TimeSpan time)
    {
        time = default;
        int h = int.Parse(m.Groups["h"].Value);
        int min = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value) : 0;
        string ap = m.Groups["ap"].Success ? m.Groups["ap"].Value.Replace(".", "") : "";
        if (min > 59) return false;
        if (ap.Length > 0)
        {
            if (h is < 1 or > 12) return false;
            bool pm = ap.StartsWith('p');
            h = h == 12 ? (pm ? 12 : 0) : (pm ? h + 12 : h);
        }
        else if (!m.Groups["m"].Success || h > 23) return false;
        time = new TimeSpan(h, min, 0);
        return true;
    }

    [GeneratedRegex(@"\b(\d{1,2})(st|nd|rd|th)\b")]
    private static partial Regex Ordinal();

    [GeneratedRegex(@"^in (?:(?<half>half an?)|(?<n>\d+|a|an|one|two|three|four|five|six|seven|eight|nine|ten|couple|few)(?: of)?) ?(?<unit>minutes?|mins?|m|hours?|hrs?|h|days?|d|weeks?|wks?|w|months?|mo)$")]
    private static partial Regex Relative();

    // 3pm, 3 pm, 3:30pm, 3.30 p.m., 15:00
    [GeneratedRegex(@"\b(?:at )?(?<h>\d{1,2})(?:[:.](?<m>\d{2}))?\s?(?<ap>[ap]\.?m\.?|[ap])(?![a-z0-9])|\b(?:at )?(?<h>\d{1,2}):(?<m>\d{2})\b")]
    private static partial Regex Clock();

    [GeneratedRegex(@"\bat (?<h>\d{1,2})$")]
    private static partial Regex BareAt();

    [GeneratedRegex(@"\b(noon|midday|lunchtime|lunch|midnight|morning|afternoon|evening|tonight|eod)\b")]
    private static partial Regex TimeWord();

    [GeneratedRegex(@"^(?<d>\d{1,2}) (?<mon>[a-z]+)(?: (?<y>\d{4}))?$")]
    private static partial Regex DayMonth();

    [GeneratedRegex(@"^(?<mon>[a-z]+) (?<d>\d{1,2})(?: (?<y>\d{4}))?$")]
    private static partial Regex MonthDay();

    [GeneratedRegex(@"^(?<a>\d{1,2})[/-](?<b>\d{1,2})(?:[/-](?<y>\d{2}|\d{4}))?$")]
    private static partial Regex Numeric();
}
