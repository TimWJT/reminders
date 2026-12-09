namespace Reminders.Core.Sources;

/// <summary>Everything a source needs: settings, logins, a web client and the clock.</summary>
public sealed class SourceContext
{
    public required Store Store { get; init; }
    public required Settings Settings { get; set; }
    public required Secrets Secrets { get; set; }
    public required HttpClient Http { get; init; }
    public Func<DateTime> Now { get; init; } = () => Ics.Local(DateTime.Now);

    public static SourceContext Open(Store? store = null)
    {
        store ??= new Store();
        return new SourceContext { Store = store, Settings = store.LoadSettings(), Secrets = store.LoadSecrets(), Http = Core.Http.Create() };
    }

    /// <summary>
    /// Saves the logins. If they couldn't be read earlier (file locked), the change was made to an empty set,
    /// so saving would erase the real file: re-read them for next time and refuse this save instead.
    /// </summary>
    public void SaveSecrets()
    {
        if (Secrets.Unreadable)
        {
            var latest = Store.LoadSecrets();
            if (!latest.Unreadable) Secrets = latest;
            throw new UserError("Your saved logins couldn't be read a moment ago, so nothing was saved. Try again.");
        }
        Store.SaveSecrets(Secrets);
    }
    public void SaveSettings() => Store.SaveSettings(Settings);

    /// <summary>Re-reads settings and logins (the command line may have changed them).</summary>
    public void Reload()
    {
        Settings = Store.LoadSettings();
        var latest = Store.LoadSecrets();
        // A locked file reads as empty: keep the logins already in memory instead.
        if (!latest.Unreadable || Secrets.Unreadable) Secrets = latest;
    }
}

/// <summary>
/// What a source read. Error with FailedLists: only those lists couldn't be read (their items aren't in Items);
/// the error is still shown, and the app keeps what those lists showed last time.
/// </summary>
public sealed record FetchResult(List<ItemList> Lists, List<Item> Items, string? Error = null, List<ItemList>? FailedLists = null);

public sealed record NewItem(string Title, When? When, string Notes, Repeat Repeat = Repeat.None, int? AlertBefore = null);

public interface ISource
{
    string Id { get; }
    string Label => SourceIds.Label(Id);
    /// <summary>Connected and switched on in Settings.</summary>
    bool IsEnabled(SourceContext c);
    bool CanAdd { get; }
    Task<FetchResult> FetchAsync(SourceContext c, CancellationToken ct);
    Task<Item> AddAsync(SourceContext c, string? listId, NewItem item, CancellationToken ct);
    Task SetDoneAsync(SourceContext c, Item item, bool done, CancellationToken ct);

    /// <summary>Its items can be changed and deleted.</summary>
    bool CanEdit => false;
    /// <summary>Can keep a repeat on the item itself (Google Tasks' API can't).</summary>
    bool CanRepeat => false;
    /// <summary>Keeps each item's alert itself; otherwise it's kept on this PC.</summary>
    bool StoresAlert => false;

    Task<Item> UpdateAsync(SourceContext c, Item item, ReminderEdit edit, CancellationToken ct) =>
        throw new UserError($"{Label} items can't be changed here.");

    Task DeleteAsync(SourceContext c, Item item, CancellationToken ct) =>
        throw new UserError($"{Label} items can't be deleted here.");
}
