using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;
using Reminders.Core;
using Reminders.Core.Sources;

namespace Reminders.App;

/// <summary>
/// Runs in the background: refreshes every few minutes (and straight away when the command line
/// changes something), keeps the last list for when the internet is down, and sends notifications.
/// </summary>
internal sealed class Engine : IDisposable
{
    private readonly TrayIcon _tray;
    private readonly DispatcherTimer _refreshTimer = new();
    private readonly DispatcherTimer _tickTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _signalDebounce = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private FileSystemWatcher? _watcher;
    private bool _refreshing, _again, _disposed, _synced;
    private readonly MutationGate _gate = new();
    private DateTime _ignoreSignalsUntil;

    public ReminderService Service { get; }
    public SourceContext Ctx => Service.Ctx;
    public AppState State { get; }
    public Snapshot Snapshot { get; private set; }
    public bool Refreshing => _refreshing;
    public event Action? Changed;
    /// <summary>The pop-ups in the corner (with Tick off and Snooze).</summary>
    public Popups Popups { get; } = new();

    public Engine(TrayIcon tray)
    {
        _tray = tray;
        var store = new Store();
        Service = new ReminderService(SourceContext.Open(store));
        State = store.LoadState();
        Snapshot = new Snapshot(new(), ReminderService.Sorted(State.Cache), new(), State.LastSync ?? DateTime.MinValue);
        Popups.Done = note => _ = DoneFromPopupAsync(note);
        Popups.Snooze = Snooze;
        Popups.SnoozeMinutes = () => Ctx.Settings.Notify.SnoozeMinutes;
    }

    public void Start()
    {
        Startup.Apply(Ctx.Settings.StartWithWindows, Ctx.Store);
        _refreshTimer.Interval = TimeSpan.FromMinutes(Math.Clamp(Ctx.Settings.RefreshMinutes, 1, 120));
        _refreshTimer.Tick += (_, _) => _ = RefreshAsync();
        _tickTimer.Tick += (_, _) => Check();
        _signalDebounce.Tick += (_, _) =>
        {
            _signalDebounce.Stop();
            Ctx.Reload();
            _ = RefreshAsync();
        };
        _refreshTimer.Start();
        _tickTimer.Start();

        // The command line writes changed.signal after it adds or ticks something.
        _watcher = new FileSystemWatcher(Ctx.Store.Home, Store.SignalFile)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        FileSystemEventHandler onSignal = (_, _) => _tickTimer.Dispatcher.BeginInvoke(() =>
        {
            if (DateTime.Now < _ignoreSignalsUntil) return;
            _signalDebounce.Stop();
            _signalDebounce.Start();
        });
        _watcher.Changed += onSignal;
        _watcher.Created += onSignal;
        _watcher.Renamed += (s, e) => onSignal(s, e);

        SystemEvents.PowerModeChanged += OnPower;
        // Only the tray icon from the saved list: pop-ups wait for the first check, so something
        // ticked off on the iPhone while the PC was off doesn't pop up again.
        UpdateTray(Ics.Local(DateTime.Now));
        _ = RefreshAsync();
    }

    private void OnPower(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            _tickTimer.Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10)); // let Wi-Fi come back
                await RefreshAsync();
            });
    }

    public async Task RefreshAsync()
    {
        if (_disposed) return;
        if (_refreshing) { _again = true; return; }
        _refreshing = true;
        Changed?.Invoke();
        bool held = false;
        try
        {
            do
            {
                _again = false;
                long versionBefore = _gate.Version;
                var snap = await Service.RefreshAsync();
                var verdict = _gate.AfterRead(versionBefore);
                if (verdict == MutationGate.Verdict.ReadAgain)
                {
                    _again = true;
                    continue;
                }
                // A change is still on its way to the server, so this read may be stale: it runs again when the change ends.
                if (verdict == MutationGate.Verdict.Wait) { held = true; break; }
                // A source (or one of its lists) that failed keeps what it showed last time.
                Snapshot = ReminderService.KeepFailed(Snapshot, snap);
                State.Cache = Snapshot.Items;
                State.LastSync = snap.Time;
                SaveState();
                CloseStalePopups();
            } while (_again && !_disposed);
        }
        catch (Exception) { /* RefreshAsync already turns source errors into messages */ }
        finally
        {
            _refreshing = false;
            if (!held) _synced = true;
            Changed?.Invoke();
            Check();
        }
    }

    public void ApplySettings()
    {
        Ctx.SaveSettings();
        Startup.Apply(Ctx.Settings.StartWithWindows, Ctx.Store);
        _refreshTimer.Interval = TimeSpan.FromMinutes(Math.Clamp(Ctx.Settings.RefreshMinutes, 1, 120));
        _ = RefreshAsync();
    }

    public async Task<AddResult> AddAsync(ISource? source, string? listId, string title, When? when, string notes,
        Repeat repeat = Repeat.None, int? alert = null)
    {
        _gate.Begin();
        AddResult result;
        IgnoreSignalsWhileBusy();
        try
        {
            result = source is null
                ? await Service.AddAsync(title, when, notes, null, default, repeat, alert)
                : await Service.AddToAsync(source, listId, title, when, notes, default, repeat, alert);
        }
        finally { EndMutation(); }
        Replace(null, result.Item);
        _ = RefreshAsync();
        return result;
    }

    /// <summary>Swaps one item in the list for another (either can be null), saves and re-checks.</summary>
    private void Replace(Item? remove, Item? add)
    {
        var items = Snapshot.Items.Where(i => remove is null || i.Key != remove.Key);
        if (add is not null) items = items.Where(i => i.Key != add.Key).Append(add);
        Snapshot = Snapshot with { Items = ReminderService.Sorted(items) };
        State.Cache = Snapshot.Items;
        SaveState();
        Changed?.Invoke();
        Check();
    }

    public async Task<Item> UpdateAsync(Item item, ReminderEdit edit)
    {
        _gate.Begin();
        IgnoreSignalsWhileBusy();
        Item updated;
        try { updated = await Service.UpdateAsync(item, edit); }
        finally { EndMutation(); }
        Popups.CloseFor(item.Key);
        Replace(item, updated);
        return updated;
    }

    public async Task DeleteAsync(Item item)
    {
        _gate.Begin();
        IgnoreSignalsWhileBusy();
        try { await Service.DeleteAsync(item); }
        finally { EndMutation(); }
        Popups.CloseFor(item.Key);
        State.Snoozed.Remove(item.Key);
        State.SnoozedWhen.Remove(item.Key);
        Replace(item, null);
    }

    /// <summary>Puts a deleted reminder back, as a new one in the same place.</summary>
    public async Task<Item> RestoreAsync(Item item)
    {
        var source = Service.Source(item.Source);
        var when = item.When is DateTime w ? new When(w, item.AllDay) : (When?)null;
        var result = await AddAsync(source, item.ListId, item.Title, when, item.Notes, item.Repeat, item.AlertBefore);
        return result.Item;
    }

    public void Snooze(string key, int minutes)
    {
        if (key == TestKey) return;
        var item = Snapshot.Items.FirstOrDefault(i => i.Key == key);
        State.Snoozed[key] = Ics.Local(DateTime.Now).AddMinutes(minutes);
        State.SnoozedWhen[key] = item?.When?.Ticks;
        SaveState();
        Check();
    }

    /// <summary>
    /// A pop-up whose reminder was ticked off, deleted or moved somewhere else (the command line, the iPhone)
    /// goes away, so its Tick off can't act on the reminder's next date.
    /// </summary>
    private void CloseStalePopups() => Popups.CloseWhere(n =>
        n.ItemKey is string key && key != TestKey
        && (Snapshot.Items.FirstOrDefault(i => i.Key == key) is not Item item
            || (n.WhenTicks is long ticks && item.When?.Ticks != ticks)));

    private const string TestKey = "test|sample";

    private async Task DoneFromPopupAsync(Note note)
    {
        var item = Snapshot.Items.FirstOrDefault(i => i.Key == note.ItemKey);
        if (note.ItemKey == TestKey) return;
        if (item is null) { Notify("Already gone", $"\"{note.Title}\" was already ticked off or deleted."); return; }
        if (note.WhenTicks is long ticks && item.When?.Ticks != ticks)
        {
            Notify("Nothing ticked off", $"\"{item.Title}\" has moved to {Fmt.When(item, Ics.Local(DateTime.Now))} since that pop-up appeared.");
            return;
        }
        try
        {
            var result = await SetDoneAsync(item, true);
            DoneFromPopup?.Invoke(item, result);
        }
        catch (Exception e) { Notify("Couldn't tick that off", e is UserError ? e.Message : "Try again from the Reminders window."); }
    }

    /// <summary>Something was ticked off from a pop-up (the window shows Undo for it).</summary>
    public event Action<Item, DoneResult>? DoneFromPopup;

    /// <summary>
    /// This app's own change writes changed.signal at the end; skip that one echo. Set after the change
    /// finishes, so a slow network can't make it outlast the window.
    /// </summary>
    private void IgnoreOwnSignal() => _ignoreSignalsUntil = DateTime.Now.AddSeconds(2);

    /// <summary>A change finished: runs any refresh that was held back while it was in flight.</summary>
    private void EndMutation()
    {
        IgnoreOwnSignal();
        if (_gate.End()) _ = RefreshAsync();
    }
    private void IgnoreSignalsWhileBusy() => _ignoreSignalsUntil = DateTime.Now.AddMinutes(1);

    public async Task<DoneResult> SetDoneAsync(Item item, bool done)
    {
        _gate.Begin();
        IgnoreSignalsWhileBusy();
        var previous = Snapshot.Items.FirstOrDefault(i => i.Key == item.Key);
        Snapshot = Snapshot with
        {
            Items = done ? Snapshot.Items.Where(i => i.Key != item.Key).ToList()
                         : ReminderService.Sorted(Snapshot.Items.Where(i => i.Key != item.Key).Append(item)),
        };
        Changed?.Invoke();
        if (done) { Popups.CloseFor(item.Key); State.Snoozed.Remove(item.Key); State.SnoozedWhen.Remove(item.Key); }
        DoneResult result;
        try { result = await Service.SetDoneAsync(item, done); }
        catch
        {
            // Undo just this one change, keeping anything a refresh brought in meanwhile.
            var others = Snapshot.Items.Where(i => i.Key != item.Key);
            Snapshot = Snapshot with
            {
                Items = previous is not null ? ReminderService.Sorted(others.Append(previous)) : others.ToList(),
            };
            Changed?.Invoke();
            throw;
        }
        finally { EndMutation(); }
        // A repeating reminder comes straight back on its next date.
        Replace(done ? item : null, done ? result.Next : item);
        return result;
    }

    /// <summary>Looks for anything to pop up, and updates the tray icon.</summary>
    public void Check()
    {
        if (_disposed) return;
        var now = Ics.Local(DateTime.Now);
        if (!_synced) { UpdateTray(now); return; } // no pop-ups from the saved list before the first check
        var notes = Notifier.Check(Snapshot.Items, now, Ctx.Settings.Notify, State);
        if (notes.Count > 0)
        {
            SaveState();
            foreach (var n in notes) Popups.Show(n);
            Sounds.Play(Ctx.Settings.Notify.Sound);
        }
        UpdateTray(now);
    }

    private void UpdateTray(DateTime now)
    {
        int overdue = Snapshot.Items.Count(i => i.CanComplete && i.IsOverdue(now));
        int today = Snapshot.Items.Count(i => i.When?.Date == now.Date && !(i.CanComplete && i.IsOverdue(now)));
        string tip = "Reminders";
        if (today > 0) tip += $" · {today} today";
        if (overdue > 0) tip += $" · {overdue} overdue";
        _tray.SetState(overdue > 0, tip);
    }

    /// <summary>A plain Windows notification from the tray icon (for messages about the app itself).</summary>
    public void Notify(string title, string body) => _tray.Notify(title, body, null);

    /// <summary>A sample pop-up with the buttons and the chosen sound. Its buttons don't change anything.</summary>
    public void TestNotification(string? sound = null)
    {
        Popups.Show(new Note("Test from Reminders", "This is what a reminder looks like. Tick off and Snooze work on real ones.", TestKey, true));
        Sounds.Play(sound ?? Ctx.Settings.Notify.Sound);
    }

    private void SaveState()
    {
        try { Ctx.Store.SaveState(State); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.PowerModeChanged -= OnPower;
        _refreshTimer.Stop();
        _tickTimer.Stop();
        _signalDebounce.Stop();
        _watcher?.Dispose();
        Popups.CloseAll();
        SaveState();
    }
}
