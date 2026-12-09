using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Reminders.Core;

/// <summary>An error whose message is safe and useful to show to the user.</summary>
public sealed class UserError : Exception
{
    public UserError(string message) : base(message) { }
}

public enum ItemKind
{
    /// <summary>Something you asked to be reminded about (iCloud or this PC).</summary>
    Reminder,
    /// <summary>A Google task.</summary>
    Task,
    /// <summary>A calendar event (read only).</summary>
    Event,
    /// <summary>A Canvas due date.</summary>
    Deadline,
}

public static class SourceIds
{
    public const string ICloud = "icloud";
    public const string GoogleTasks = "google-tasks";
    public const string GoogleCalendar = "google-calendar";
    public const string Canvas = "canvas";
    public const string Local = "local";

    public static string Label(string id) => id switch
    {
        ICloud => "iCloud",
        GoogleTasks => "Google Tasks",
        GoogleCalendar => "Google Calendar",
        Canvas => "Canvas",
        Local => "This PC",
        _ => id,
    };
}

public sealed class Item
{
    public string Source { get; set; } = "";
    public string ListId { get; set; } = "";
    public string ListName { get; set; } = "";
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Notes { get; set; } = "";
    /// <summary>Local time. When <see cref="AllDay"/> only the date part counts.</summary>
    public DateTime? When { get; set; }
    public bool AllDay { get; set; }
    public ItemKind Kind { get; set; }
    public bool CanComplete { get; set; }
    public bool Done { get; set; }
    public string? Url { get; set; }
    /// <summary>When it was added (this PC's own list only).</summary>
    public DateTime? Created { get; set; }
    public Repeat Repeat { get; set; }
    /// <summary>Minutes before its time to pop up; null = at the time; <see cref="Alerts.None"/> = never.</summary>
    public int? AlertBefore { get; set; }

    /// <summary>Its title, date, notes, repeat and alert can be changed, and it can be deleted.</summary>
    [JsonIgnore] public bool CanEdit => Kind != ItemKind.Event && Source is SourceIds.Local or SourceIds.ICloud or SourceIds.GoogleTasks;

    public Item Copy() => (Item)MemberwiseClone();

    [JsonIgnore] public string Key => Source + "|" + Id;
    [JsonIgnore] public string ShortId => ShortHash(Key);

    /// <summary>The moment it should pop up: its time, or the all-day alert time on its day.</summary>
    public DateTime? FireTime(TimeSpan allDayAt) =>
        When is not DateTime w ? null : AllDay ? w.Date + allDayAt : w;

    public bool IsOverdue(DateTime now) =>
        When is DateTime w && (AllDay ? w.Date < now.Date : w < now);

    internal static string ShortHash(string s) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)), 0, 3).ToLowerInvariant();
}

public sealed class ItemList
{
    public string Source { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Writable { get; set; }
}

/// <summary>A point in time typed by a person: either a day, or a day and a time.</summary>
public readonly record struct When(DateTime At, bool AllDay)
{
    public string Describe(DateTime now)
    {
        string day = At.Date == now.Date ? "Today"
            : At.Date == now.Date.AddDays(1) ? "Tomorrow"
            : At.Date == now.Date.AddDays(-1) ? "Yesterday"
            : At.Year == now.Year ? At.ToString("ddd d MMM", Fmt.Culture)
            : At.ToString("ddd d MMM yyyy", Fmt.Culture);
        return AllDay ? day : day + ", " + Fmt.Time(At);
    }
}

public static class Fmt
{
    public static readonly System.Globalization.CultureInfo Culture = System.Globalization.CultureInfo.InvariantCulture;

    public static string Time(DateTime t) =>
        t.ToString(t.Minute == 0 ? "h tt" : "h:mm tt", Culture).ToLowerInvariant().Replace(" ", "");

    /// <summary>"Fri 20 Nov, 3pm", "Today", "No date".</summary>
    public static string When(Item item, DateTime now) =>
        item.When is DateTime w ? new When(w, item.AllDay).Describe(now) : "No date";

    public static TimeSpan ParseClock(string? text, TimeSpan fallback) =>
        TimeSpan.TryParseExact(text?.Trim(), new[] { @"h\:mm", @"hh\:mm" }, Culture, out var t) && t < TimeSpan.FromDays(1)
            ? t : fallback;
}
