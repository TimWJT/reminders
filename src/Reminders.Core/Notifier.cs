namespace Reminders.Core;

/// <summary>
/// A pop-up. With <see cref="CanDone"/> it gets Tick off and Snooze buttons. <see cref="WhenTicks"/> is the
/// item's date when it popped up, so a pop-up left open after the item moved on can't tick off the next one.
/// </summary>
public sealed record Note(string Title, string Body, string? ItemKey = null, bool CanDone = false, long? WhenTicks = null);

/// <summary>
/// Decides what to pop up right now. Pure: give it the items, the time, the settings and what was
/// already sent; it returns the notes and records them as sent.
/// </summary>
public static class Notifier
{
    /// <summary>A reminder missed while the PC was off still pops up if it's this recent.</summary>
    public static readonly TimeSpan LateWindow = TimeSpan.FromHours(2);
    public const int NagFromHour = 9, NagUntilHour = 21;

    public static List<Note> Check(IReadOnlyList<Item> items, DateTime now, NotifySettings s, AppState st)
    {
        var notes = new List<Note>();
        var allDayAt = s.AllDayAt;
        bool Once(string key)
        {
            if (st.Sent.ContainsKey(key)) return false;
            st.Sent[key] = now;
            return true;
        }

        // Morning summary: once a day, the first check after the chosen time.
        if (s.MorningSummary && now.TimeOfDay >= s.MorningAt && st.LastSummary?.Date != now.Date)
        {
            st.LastSummary = now;
            st.LastNag = now; // the summary already mentions anything overdue
            // Something due earlier this morning is counted as overdue, not listed twice.
            var today = items.Where(i => i.When?.Date == now.Date && !(i.CanComplete && i.IsOverdue(now))).ToList();
            int overdue = items.Count(i => i.CanComplete && i.IsOverdue(now));
            if (today.Count > 0 || overdue > 0)
            {
                string body = today.Count == 0 ? "Nothing else due today."
                    : "Today: " + Join(today.Select(i => i.AllDay ? i.Title : $"{i.Title} ({Fmt.Time(i.When!.Value)})"));
                if (overdue > 0) body += $"\nOverdue: {overdue}.";
                notes.Add(new Note(today.Count == 1 ? "1 thing today" : $"{today.Count} things today", body));
            }
        }

        foreach (var item in items)
        {
            if (item.When is not DateTime when) continue;

            if (item.Kind == ItemKind.Event)
            {
                if (!s.Events || item.AllDay) continue;
                var fire = when.AddMinutes(-Math.Max(0, s.EventMinutesBefore));
                if (now >= fire && now <= when.AddMinutes(1) && Once($"event|{item.Key}|{when.Ticks}"))
                {
                    int mins = (int)Math.Round((when - now).TotalMinutes);
                    notes.Add(new Note(item.Title, (mins <= 0 ? "Starting now" : $"In {mins} min") + $" · {Fmt.Time(when)} · {item.ListName}", item.Key));
                }
                continue;
            }

            var due = item.FireTime(allDayAt)!.Value;
            // Each reminder can pop up early, or not at all.
            var alertAt = item.AlertBefore is int before && before > 0 ? due.AddMinutes(-before) : due;
            if (s.Deadlines && item.Kind == ItemKind.Deadline && s.DeadlineHoursBefore > 0)
            {
                var soon = due.AddHours(-s.DeadlineHoursBefore);
                if (now >= soon && now < due && Once($"soon|{item.Key}|{when.Ticks}"))
                    notes.Add(new Note("Due " + Fmt.When(item, now).Replace(", ", " at "), $"{item.Title} · {item.ListName}", item.Key, item.CanComplete, when.Ticks));
            }

            if (s.OnTime && item.AlertBefore != Alerts.None && now >= alertAt && now - alertAt <= LateWindow
                && Once($"due|{item.Key}|{when.Ticks}|{item.AlertBefore}"))
            {
                string body = now < due ? "Due " + Fmt.When(item, now).Replace(", ", " at ")
                    : item.AllDay ? "Due today" : "Due now · " + Fmt.Time(when);
                notes.Add(new Note(item.Title, body + Where(item), item.Key, item.CanComplete, when.Ticks));
            }
        }

        // Snoozed pop-ups come back once, at the time picked.
        foreach (var (key, until) in st.Snoozed.ToList())
        {
            if (now < until) continue;
            st.Snoozed.Remove(key);
            bool hadWhen = st.SnoozedWhen.Remove(key, out var expectedTicks);
            var item = items.FirstOrDefault(i => i.Key == key);
            if (item is null || now - until > LateWindow) continue;
            if (hadWhen && item.When?.Ticks != expectedTicks) continue;
            string when = item.When is null ? "No date" : Fmt.When(item, now);
            notes.Add(new Note(item.Title, "Snoozed · " + when + Where(item), item.Key, item.CanComplete, item.When?.Ticks));
        }

        // Overdue nag: every few hours during the day while anything is overdue.
        if (s.Overdue && s.OverdueEveryHours > 0 && now.Hour >= NagFromHour && now.Hour < NagUntilHour
            && (st.LastNag is null || now - st.LastNag.Value >= TimeSpan.FromHours(s.OverdueEveryHours)))
        {
            var overdue = items.Where(i => i.CanComplete && i.IsOverdue(now) && !st.Snoozed.ContainsKey(i.Key)
                                           && now - i.FireTime(allDayAt)!.Value > LateWindow).ToList();
            if (overdue.Count > 0)
            {
                st.LastNag = now;
                notes.Add(new Note(overdue.Count == 1 ? "1 thing overdue" : $"{overdue.Count} things overdue", Join(overdue.Select(i => i.Title))));
            }
        }

        // Forget what was sent a while ago: 3 days, or longer than the deadline warning reaches so it isn't sent twice.
        var keep = TimeSpan.FromDays(3);
        if (TimeSpan.FromHours(s.DeadlineHoursBefore + 24) > keep) keep = TimeSpan.FromHours(s.DeadlineHoursBefore + 24);
        foreach (var key in st.Sent.Where(kv => now - kv.Value > keep).Select(kv => kv.Key).ToList())
            st.Sent.Remove(key);
        return notes;
    }

    private static string Where(Item item) => item.Source switch
    {
        SourceIds.Local => "",
        _ => " · " + item.ListName,
    };

    private static string Join(IEnumerable<string> parts)
    {
        var list = parts.ToList();
        string text = string.Join(", ", list.Take(4));
        if (list.Count > 4) text += $" +{list.Count - 4} more";
        return text.Length > 230 ? text[..227] + "..." : text;
    }
}
