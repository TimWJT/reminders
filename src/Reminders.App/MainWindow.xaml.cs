using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Reminders.Core;
using Reminders.Core.Sources;

namespace Reminders.App;

public sealed class HeaderRow
{
    public string Text { get; init; } = "";
    public string Count { get; init; } = "";
    public Brush Brush { get; init; } = Brushes.Gray;
}

public sealed class ItemRow
{
    public required Item Item { get; init; }
    public string Title => Item.Title;
    public string Sub { get; init; } = "";
    public Brush SubBrush { get; init; } = Brushes.Gray;
    public string Notes => Item.Notes.Replace("\r", " ").Replace("\n", " ").Trim();
    public string? FullNotes => Item.Notes.Length > 80 ? Item.Notes : null;
    public bool HasNotes => Notes.Length > 0;
    public bool HasUrl => !string.IsNullOrEmpty(Item.Url);
    public string UrlTip => "Open in " + SourceIds.Label(Item.Source);
    public bool CanComplete => Item.CanComplete;
    public bool CanEdit => Item.CanEdit;
    public bool IsEvent => !Item.CanComplete;
    public string SourceLabel => SourceIds.Label(Item.Source);
    public Brush ChipBg { get; init; } = Brushes.LightGray;
    public Brush ChipFg { get; init; } = Brushes.Black;
}

/// <summary>Where the "Save to" box points: null source = automatic.</summary>
internal sealed record Target(ISource? Source, string? ListId);

internal partial class MainWindow : Window
{
    private readonly Engine _engine;
    private string _filter = "all", _view = "list";
    private DateTime _periodStart = WeekStart(DateTime.Today);
    private bool _quitting, _toldAboutTray;
    /// <summary>What the Undo button does right now (put back a ticked-off or deleted reminder).</summary>
    private Func<Task>? _undo;
    private readonly DispatcherTimer _undoTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMinutes(1) };
    private string _targetsKey = "";

    public MainWindow(Engine engine)
    {
        _engine = engine;
        InitializeComponent();
        SourceInitialized += (_, _) => App.DarkTitleBar(this);
        App.ThemeChanged += Render;
        _engine.Changed += Render;
        _engine.DoneFromPopup += (item, result) => OfferUndoTick(item, result);
        _undoTimer.Tick += (_, _) => HideUndo();
        _clock.Tick += (_, _) => { if (IsVisible) Render(); };
        IsVisibleChanged += (_, _) => { if (IsVisible) Render(); };
        _clock.Start();
        Choices.FillRepeat(RepeatBox, Repeat.None);
        Choices.FillAlert(AlertBox, null, prefix: true);
        OnWhenChanged(this, null!);
        Render();
    }

    // ---------- window ----------

    public void ShowFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void ShowForAdding()
    {
        ShowFromTray();
        TitleBox.Focus();
        TitleBox.SelectAll();
    }

    public void OpenSettings()
    {
        var w = new SettingsWindow(_engine) { Owner = this };
        w.ShowDialog();
        _targetsKey = "";
        Render();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_quitting) return;
        // Closing the window keeps Reminders running in the tray so notifications still arrive.
        e.Cancel = true;
        Hide();
        if (!_toldAboutTray)
        {
            _toldAboutTray = true;
            _engine.Notify("Reminders is still running", "It's by the clock and will keep sending notifications. Right-click the bell to quit.");
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Hide();
        base.OnKeyDown(e);
    }

    public void Quit()
    {
        _quitting = true;
        Close();
    }

    // ---------- shared ----------

    private static Brush R(string key) => (Brush)Application.Current.Resources[key];

    private static (Brush Bg, Brush Fg) Chip(string source) => source switch
    {
        SourceIds.ICloud => (R("ICloudBg"), R("ICloudFg")),
        SourceIds.GoogleTasks => (R("GTasksBg"), R("GTasksFg")),
        SourceIds.GoogleCalendar => (R("GCalBg"), R("GCalFg")),
        SourceIds.Canvas => (R("CanvasBg"), R("CanvasFg")),
        _ => (R("LocalBg"), R("LocalFg")),
    };

    private bool Matches(Item i) => _filter switch
    {
        "reminders" => i.Kind is ItemKind.Reminder or ItemKind.Task,
        "calendar" => i.Kind == ItemKind.Event,
        "canvas" => i.Source == SourceIds.Canvas,
        _ => true,
    };

    private void Render()
    {
        if (!IsVisible) return;
        var snap = _engine.Snapshot;
        var today = DateTime.Today;

        ListView.Visibility = _view == "list" ? Visibility.Visible : Visibility.Collapsed;
        CalendarView.Visibility = _view == "list" ? Visibility.Collapsed : Visibility.Visible;
        PeriodBar.Visibility = _view == "list" ? Visibility.Collapsed : Visibility.Visible;
        if (_view == "list") RenderList();
        else RenderCalendar();

        SyncText.Text = _engine.Refreshing ? "Checking…"
            : snap.Time == DateTime.MinValue ? "Not checked yet"
            : "Updated " + (snap.Time.Date == today ? Fmt.Time(snap.Time) : snap.Time.ToString("d MMM", Fmt.Culture));
        RefreshButton.IsEnabled = !_engine.Refreshing;

        if (snap.Errors.Count > 0)
        {
            BannerText.Text = string.Join("\n", snap.Errors.Select(kv => $"Couldn't read {SourceIds.Label(kv.Key)}: {kv.Value}"));
            Banner.Visibility = Visibility.Visible;
        }
        else Banner.Visibility = Visibility.Collapsed;

        RebuildTargets();
    }

    /// <summary>"Repeats weekly · alert 15 min before" for a row or a tooltip.</summary>
    private static IEnumerable<string> Extras(Item i)
    {
        if (i.Repeat != Repeat.None) yield return "Repeats " + Repeats.Short(i.Repeat);
        if (i.AlertBefore is not null) yield return i.AlertBefore == Alerts.None ? "No alert" : "Alert " + Alerts.Label(i.AlertBefore).ToLowerInvariant();
    }

    // ---------- list ----------

    private void RenderList()
    {
        var now = Ics.Local(DateTime.Now);
        var today = now.Date;
        var items = _engine.Snapshot.Items.Where(Matches).ToList();

        var groups = new List<(string Name, bool Bad, List<Item> Items)>
        {
            ("Overdue", true, new()), ("Today", false, new()), ("Tomorrow", false, new()),
            ("Next 7 days", false, new()), ("Later", false, new()), ("No date", false, new()),
        };
        foreach (var i in items)
        {
            int g = i.When is not DateTime w ? 5
                : i.CanComplete && i.IsOverdue(now) ? 0
                : w.Date <= today ? 1
                : w.Date == today.AddDays(1) ? 2
                : w.Date <= today.AddDays(7) ? 3 : 4;
            groups[g].Items.Add(i);
        }

        var rows = new List<object>();
        foreach (var (name, bad, list) in groups)
        {
            if (list.Count == 0) continue;
            rows.Add(new HeaderRow { Text = name, Count = list.Count.ToString(), Brush = bad ? R("Bad") : R("Text") });
            foreach (var i in list)
            {
                bool overdue = name == "Overdue";
                bool sameDay = name is "Today" or "Tomorrow";
                string when = i.When is not DateTime w ? ""
                    : sameDay ? (i.AllDay ? (i.Kind == ItemKind.Event ? "All day" : "Any time today") : Fmt.Time(w))
                    : Fmt.When(i, now);
                if (sameDay && name == "Tomorrow" && i.AllDay && i.Kind != ItemKind.Event) when = "Any time tomorrow";
                var parts = new List<string>();
                if (overdue) parts.Add("Overdue");
                if (when.Length > 0) parts.Add(when);
                if (i.ListName.Length > 0 && i.ListName != SourceIds.Label(i.Source)) parts.Add(i.ListName);
                parts.AddRange(Extras(i));
                var (bg, fg) = Chip(i.Source);
                rows.Add(new ItemRow
                {
                    Item = i, Sub = string.Join(" · ", parts), SubBrush = overdue ? R("Bad") : R("Sub"), ChipBg = bg, ChipFg = fg,
                });
            }
        }
        Rows.ItemsSource = rows;

        bool anyConnected = _engine.Service.Sources.Any(s => s.Id != SourceIds.Local && s.IsEnabled(_engine.Ctx));
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = !anyConnected
            ? "Nothing here yet. Add a reminder above, or open Settings to connect iCloud (for iPhone and iPad alerts), Google and Canvas."
            : _filter == "all" ? "Nothing coming up. Enjoy it." : "Nothing in this view.";
    }

    // ---------- week and month ----------

    private static DateTime WeekStart(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    /// <summary>What lands in [from, to): each entry is what to show (a repeat on its date) and the real item behind it.</summary>
    private List<(Item Show, Item Real)> InRange(DateTime from, DateTime to)
    {
        var list = new List<(Item, Item)>();
        Dictionary<string, int> anchors;
        try { anchors = _engine.Ctx.Store.LoadAnchors(); }
        catch (UserError) { anchors = new(); }
        foreach (var i in _engine.Snapshot.Items.Where(Matches))
        {
            if (i.When is not DateTime w) continue;
            // A reminder on the 31st shows on the 31st (or the month's last day), not drifting to the 28th.
            foreach (var at in Repeats.Occurrences(w, i.Repeat, from, to, ReminderService.AnchorFor(i, anchors)))
            {
                var show = i;
                if (at != w) { show = i.Copy(); show.When = at; }
                list.Add((show, i));
            }
        }
        return list.OrderBy(p => p.Item1.When!.Value.Date).ThenBy(p => p.Item1.AllDay ? 0 : 1).ThenBy(p => p.Item1.When)
                   .ThenBy(p => p.Item1.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private void RenderCalendar()
    {
        var today = DateTime.Today;
        DateTime from, to;
        if (_view == "week")
        {
            from = WeekStart(_periodStart);
            to = from.AddDays(7);
            var last = to.AddDays(-1);
            PeriodText.Text = from.Month == last.Month
                ? $"{from.Day}–{last.ToString("d MMM", Fmt.Culture)}"
                : $"{from.ToString("d MMM", Fmt.Culture)} – {last.ToString("d MMM", Fmt.Culture)}";
            if (from.Year != today.Year) PeriodText.Text += " " + from.Year;
            TodayButton.Content = "This week";
            CalendarHost.Content = BuildWeek(from);
        }
        else
        {
            var first = new DateTime(_periodStart.Year, _periodStart.Month, 1);
            from = WeekStart(first);
            to = from.AddDays(42);
            PeriodText.Text = first.ToString("MMMM yyyy", Fmt.Culture);
            TodayButton.Content = "This month";
            CalendarHost.Content = BuildMonth(first, from);
        }

        var notes = new List<string>();
        if (_engine.Snapshot.Items.Any(i => i.When is null && Matches(i))) notes.Add("Reminders with no date are in List.");
        int ahead = Math.Clamp(_engine.Ctx.Settings.EventDaysAhead, 1, 90);
        if (to > today.AddDays(ahead + 1) && _filter is "all" or "calendar")
            notes.Add($"Calendar events are loaded {ahead} days ahead (change it in Settings).");
        notes.Add("Click a reminder to change it.");
        CalendarNote.Text = string.Join(" ", notes);
    }

    private UIElement Entry((Item Show, Item Real) pair, bool compact)
    {
        var (show, real) = pair;
        var now = Ics.Local(DateTime.Now);
        var (bg, fg) = Chip(show.Source);
        bool overdue = show.CanComplete && show == real && show.IsOverdue(now);
        string time = show.AllDay ? "" : Fmt.Time(show.When!.Value);

        var text = new TextBlock { FontSize = compact ? 12 : 12.5, TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis };
        if (time.Length > 0) text.Inlines.Add(new System.Windows.Documents.Run(time + " ") { Foreground = overdue ? R("Bad") : R("Sub") });
        text.Inlines.Add(new System.Windows.Documents.Run(show.Title) { Foreground = overdue ? R("Bad") : R("Text") });

        var tip = new List<string> { show.Title, Fmt.When(show, now) + " · " + SourceIds.Label(show.Source) };
        tip.AddRange(Extras(show));
        if (show.Notes.Length > 0) tip.Add(show.Notes.Length > 200 ? show.Notes[..200] + "…" : show.Notes);
        bool editable = real.CanEdit;
        bool openable = !editable && Uri.TryCreate(real.Url, UriKind.Absolute, out _);
        if (editable) tip.Add("Click to change or delete it.");
        else if (openable) tip.Add("Click to open it in " + SourceIds.Label(real.Source) + ".");

        var border = new Border
        {
            Child = text, Background = compact ? Brushes.Transparent : R("Hover"), BorderBrush = fg,
            BorderThickness = new Thickness(3, 0, 0, 0), CornerRadius = new CornerRadius(compact ? 2 : 6),
            Padding = compact ? new Thickness(5, 1, 2, 1) : new Thickness(7, 5, 6, 5), Margin = new Thickness(0, 0, 0, compact ? 2 : 5),
            ToolTip = string.Join("\n", tip), Cursor = editable || openable ? Cursors.Hand : null,
        };
        border.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (editable) OpenEdit(real);
            else if (openable) OpenUrl(real.Url!);
        };
        return border;
    }

    private UIElement BuildWeek(DateTime from)
    {
        var today = DateTime.Today;
        var entries = InRange(from, from.AddDays(7));
        var grid = new Grid();
        for (int d = 0; d < 7; d++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var day = from.AddDays(d);
            bool isToday = day == today;

            var stack = new StackPanel();
            var head = new StackPanel { Margin = new Thickness(2, 0, 0, 8) };
            head.Children.Add(new TextBlock { Text = day.ToString("ddd", Fmt.Culture), FontSize = 12.5, Foreground = isToday ? R("Accent") : R("Sub") });
            head.Children.Add(new TextBlock
            {
                Text = day.Day.ToString(), FontSize = 20, FontWeight = isToday ? FontWeights.Bold : FontWeights.SemiBold,
                Foreground = isToday ? R("Accent") : R("Text"),
            });
            stack.Children.Add(head);
            foreach (var e in entries.Where(e => e.Show.When!.Value.Date == day)) stack.Children.Add(Entry(e, compact: false));

            var column = new Border
            {
                Background = R("Card"), BorderBrush = isToday ? R("Accent") : R("Border"), BorderThickness = new Thickness(isToday ? 2 : 1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(7, 8, 7, 8), Margin = new Thickness(d == 0 ? 0 : 3, 0, d == 6 ? 0 : 3, 0),
                Child = stack, MinHeight = 260, Cursor = Cursors.Hand, ToolTip = "Click an empty spot to add a reminder on this day",
            };
            column.MouseLeftButtonUp += (_, _) => StartAddingOn(day);
            Grid.SetColumn(column, d);
            grid.Children.Add(column);
        }
        return new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    }

    private UIElement BuildMonth(DateTime month, DateTime from)
    {
        var today = DateTime.Today;
        var entries = InRange(from, from.AddDays(42));
        var grid = new Grid();
        for (int c = 0; c < 7; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // Rows grow to fit up to three entries; the month scrolls if the window is short.
        for (int r = 0; r < 6; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int c = 0; c < 7; c++)
        {
            var name = new TextBlock { Text = from.AddDays(c).ToString("ddd", Fmt.Culture), FontSize = 12.5, Foreground = R("Sub"), Margin = new Thickness(4, 0, 0, 6) };
            Grid.SetColumn(name, c);
            grid.Children.Add(name);
        }
        for (int i = 0; i < 42; i++)
        {
            var day = from.AddDays(i);
            bool inMonth = day.Month == month.Month, isToday = day == today;
            var onDay = entries.Where(e => e.Show.When!.Value.Date == day).ToList();

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = day.Day.ToString(), FontSize = 13, Margin = new Thickness(2, 0, 0, 3),
                FontWeight = isToday ? FontWeights.Bold : FontWeights.Normal,
                Foreground = isToday ? R("Accent") : inMonth ? R("Text") : R("Sub"),
            });
            foreach (var e in onDay.Take(3)) stack.Children.Add(Entry(e, compact: true));
            if (onDay.Count > 3)
                stack.Children.Add(new TextBlock { Text = $"+{onDay.Count - 3} more", FontSize = 12, Foreground = R("Sub"), Margin = new Thickness(5, 1, 0, 0) });

            var cell = new Border
            {
                Background = inMonth ? R("Card") : R("Bg"), BorderBrush = isToday ? R("Accent") : R("Border"),
                BorderThickness = new Thickness(isToday ? 2 : 1), CornerRadius = new CornerRadius(8), Padding = new Thickness(5, 4, 5, 4),
                Margin = new Thickness(2), Child = stack, Cursor = Cursors.Hand, ToolTip = "Open this week", MinHeight = 96,
                Opacity = inMonth ? 1 : 0.75,
            };
            cell.MouseLeftButtonUp += (_, _) => { _periodStart = WeekStart(day); SetView("week"); };
            Grid.SetRow(cell, 1 + i / 7);
            Grid.SetColumn(cell, i % 7);
            grid.Children.Add(cell);
        }
        return new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    }

    internal void SetView(string view)
    {
        _view = view;
        foreach (var rb in ViewTabs.Children.OfType<RadioButton>()) rb.IsChecked = (string)rb.Tag == view;
        Render();
    }

    private void OnView(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || tag == _view) return;
        _view = tag;
        // Week and month open on the present.
        _periodStart = tag == "week" ? WeekStart(DateTime.Today) : new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        if (IsInitialized && Rows is not null) Render();
    }

    private void OnPrevPeriod(object sender, RoutedEventArgs e) => MovePeriod(-1);
    private void OnNextPeriod(object sender, RoutedEventArgs e) => MovePeriod(1);

    private void MovePeriod(int step)
    {
        _periodStart = _view == "week" ? _periodStart.AddDays(7 * step)
            : new DateTime(_periodStart.Year, _periodStart.Month, 1).AddMonths(step);
        Render();
    }

    private void OnTodayPeriod(object sender, RoutedEventArgs e)
    {
        _periodStart = _view == "week" ? WeekStart(DateTime.Today) : new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
        Render();
    }

    /// <summary>Clicking an empty spot on a day fills in that day in the add form.</summary>
    private void StartAddingOn(DateTime day)
    {
        WhenBox.Text = day.ToString("d MMM yyyy", Fmt.Culture).ToLowerInvariant();
        TitleBox.Focus();
        TitleBox.SelectAll();
    }

    // ---------- add ----------

    private void RebuildTargets()
    {
        var lists = _engine.Snapshot.Lists.Where(l => l.Writable && l.Source is SourceIds.ICloud or SourceIds.GoogleTasks).ToList();
        string key = string.Join("|", lists.Select(l => l.Source + l.Id + l.Name)) + _engine.Service.Source(SourceIds.ICloud).IsEnabled(_engine.Ctx)
                     + _engine.Service.Source(SourceIds.GoogleTasks).IsEnabled(_engine.Ctx);
        if (key == _targetsKey) { UpdateAutoLabel(); return; }
        _targetsKey = key;

        var previous = (TargetBox.SelectedItem as ComboBoxItem)?.Tag as Target;
        TargetBox.Items.Clear();
        TargetBox.Items.Add(new ComboBoxItem { Content = "Auto", Tag = new Target(null, null) });
        var icloud = _engine.Service.Source(SourceIds.ICloud);
        var gtasks = _engine.Service.Source(SourceIds.GoogleTasks);
        foreach (var l in lists.Where(l => l.Source == SourceIds.ICloud && icloud.IsEnabled(_engine.Ctx)))
            TargetBox.Items.Add(new ComboBoxItem { Content = "iCloud · " + l.Name, Tag = new Target(icloud, l.Id) });
        foreach (var l in lists.Where(l => l.Source == SourceIds.GoogleTasks && gtasks.IsEnabled(_engine.Ctx)))
            TargetBox.Items.Add(new ComboBoxItem { Content = "Google Tasks · " + l.Name, Tag = new Target(gtasks, l.Id) });
        TargetBox.Items.Add(new ComboBoxItem { Content = "This PC only", Tag = new Target(_engine.Service.Source(SourceIds.Local), null) });

        TargetBox.SelectedIndex = 0;
        if (previous is not null)
            for (int i = 0; i < TargetBox.Items.Count; i++)
                if (((ComboBoxItem)TargetBox.Items[i]).Tag is Target t && t.Source?.Id == previous.Source?.Id && t.ListId == previous.ListId)
                    TargetBox.SelectedIndex = i;
        UpdateAutoLabel();
    }

    private When? ParsedWhen(out string? error)
    {
        error = null;
        string text = WhenBox.Text.Trim();
        if (text.Length == 0) return null;
        if (WhenParser.TryParse(text, Ics.Local(DateTime.Now), out var when, out var err)) return when;
        error = err;
        return null;
    }

    /// <summary>The automatic choice, in words: where a reminder with this date would go.</summary>
    private string AutoTarget(When? when, bool repeating)
    {
        var ctx = _engine.Ctx;
        var icloud = _engine.Service.Source(SourceIds.ICloud);
        var gtasks = _engine.Service.Source(SourceIds.GoogleTasks);
        if (icloud.IsEnabled(ctx) && when is not null)
        {
            var cals = _engine.Snapshot.Lists.Where(l => l.Source == SourceIds.ICloud && l.Writable).ToList();
            return cals.Count > 0 ? "iCloud · " + ICloudSource.PickDefault(ctx, cals).Name : "iCloud";
        }
        if (gtasks.IsEnabled(ctx) && (when is null || when.Value.AllDay) && !repeating) return "Google Tasks";
        return "This PC";
    }

    private void UpdateAutoLabel()
    {
        if (TargetBox.Items.Count == 0 || RepeatBox is null) return;
        var when = ParsedWhen(out _);
        ((ComboBoxItem)TargetBox.Items[0]).Content = "Auto → " + AutoTarget(when, Choices.SelectedRepeat(RepeatBox) != Repeat.None);
    }

    private void OnFieldChanged(object sender, TextChangedEventArgs e)
    {
        TitleHint.Visibility = TitleBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        NotesHint.Visibility = NotesBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnWhenChanged(object sender, TextChangedEventArgs e)
    {
        WhenHint.Visibility = WhenBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var when = ParsedWhen(out var error);
        if (error is not null)
        {
            WhenPreview.Text = error;
            WhenPreview.Foreground = R("Bad");
        }
        else if (when is When w)
        {
            WhenPreview.Text = "When: " + w.Describe(Ics.Local(DateTime.Now)) + (w.AllDay ? $" (alert at {Fmt.Time(DateTime.Today + _engine.Ctx.Settings.Notify.AllDayAt)})" : "");
            WhenPreview.Foreground = R("Text");
        }
        else
        {
            WhenPreview.Text = "No date: it just goes on the list.";
            WhenPreview.Foreground = R("Sub");
        }
        UpdateAutoLabel();
    }

    private void OnTargetChanged(object sender, SelectionChangedEventArgs e) { }

    private void OnRepeatChanged(object sender, SelectionChangedEventArgs e) => UpdateAutoLabel();

    private void OnFieldKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; OnAdd(sender, e); }
    }

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        string title = TitleBox.Text.Trim();
        if (title.Length == 0) { ShowMessage("Type what to be reminded about first."); TitleBox.Focus(); return; }
        var when = ParsedWhen(out var error);
        if (error is not null) { ShowMessage(error); WhenBox.Focus(); return; }
        var target = (TargetBox.SelectedItem as ComboBoxItem)?.Tag as Target ?? new Target(null, null);
        var repeat = Choices.SelectedRepeat(RepeatBox);
        var alert = Choices.SelectedAlert(AlertBox);

        AddButton.IsEnabled = false;
        AddButton.Content = "Adding…";
        try
        {
            var result = await _engine.AddAsync(target.Source, target.ListId, title, when, NotesBox.Text, repeat, alert);
            TitleBox.Clear();
            WhenBox.Clear();
            NotesBox.Clear();
            Choices.FillRepeat(RepeatBox, Repeat.None);
            Choices.FillAlert(AlertBox, null, prefix: true);
            TitleBox.Focus();
            ShowMessage(result.Message);
        }
        catch (UserError err) { ShowMessage(err.Message); }
        catch (Exception) { ShowMessage("Something went wrong adding that. Try again."); }
        finally
        {
            AddButton.IsEnabled = true;
            AddButton.Content = "Add reminder";
        }
    }

    // ---------- tick, edit, open, undo ----------

    private async void OnTick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: ItemRow row } box) return;
        box.IsEnabled = false;
        try
        {
            var result = await _engine.SetDoneAsync(row.Item, true);
            OfferUndoTick(row.Item, result);
        }
        catch (UserError err) { box.IsChecked = false; box.IsEnabled = true; ShowMessage(err.Message); }
        catch (Exception) { box.IsChecked = false; box.IsEnabled = true; ShowMessage("Couldn't tick that off. Try again."); }
    }

    private void OfferUndoTick(Item item, DoneResult result)
    {
        // For a repeating one, "item" still has the date it had, so undo moves it back there.
        ShowMessage(result.Message, async () => { await _engine.SetDoneAsync(item, false); });
    }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ItemRow row }) OpenEdit(row.Item);
    }

    private async void OpenEdit(Item item)
    {
        var w = new EditWindow(_engine, item) { Owner = this };
        if (w.ShowDialog() != true) return;
        if (w.Saved is Item saved) { ShowMessage($"Saved \"{saved.Title}\"."); return; }
        if (!w.DeleteRequested) return;
        try
        {
            await _engine.DeleteAsync(item);
            ShowMessage($"Deleted \"{item.Title}\".", async () => { await _engine.RestoreAsync(item); });
        }
        catch (UserError err) { ShowMessage(err.Message); }
        catch (Exception) { ShowMessage("Couldn't delete that. Try again."); }
    }

    private async void OnUndo(object sender, RoutedEventArgs e)
    {
        if (_undo is not Func<Task> undo) return;
        HideUndo();
        try { await undo(); ShowMessage("Undone."); }
        catch (UserError err) { ShowMessage(err.Message); }
        catch (Exception) { ShowMessage("Couldn't undo that. Try again."); }
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ItemRow row } && row.Item.Url is string url) OpenUrl(url);
    }

    private static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) return;
        try { Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true }); } catch (Exception) { }
    }

    private void ShowMessage(string text, Func<Task>? undo = null)
    {
        _undo = undo;
        UndoText.Text = text;
        UndoText.ToolTip = text;
        UndoButton.Visibility = undo is not null ? Visibility.Visible : Visibility.Collapsed;
        UndoBar.Visibility = Visibility.Visible;
        _undoTimer.Stop();
        _undoTimer.Start();
    }

    private void HideUndo()
    {
        _undoTimer.Stop();
        UndoBar.Visibility = Visibility.Collapsed;
        _undo = null;
    }

    // ---------- toolbar ----------

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag }) _filter = tag;
        if (IsInitialized && Rows is not null) Render();
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => _ = _engine.RefreshAsync();

    private void OnSettings(object sender, RoutedEventArgs e) => OpenSettings();
}
