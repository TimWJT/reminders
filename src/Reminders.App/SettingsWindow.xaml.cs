using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Reminders.Core;
using Reminders.Core.Sources;

namespace Reminders.App;

/// <summary>
/// Accounts connect straight away (and are saved when they work). Everything else is saved with
/// "Save settings".
/// </summary>
internal partial class SettingsWindow : Window
{
    private readonly Engine _engine;
    private SourceContext C => _engine.Ctx;
    /// <summary>Cancelled when the window closes, so a sign-in in progress stops (and its port closes) with it.</summary>
    private readonly CancellationTokenSource _closing = new();

    public SettingsWindow(Engine engine)
    {
        _engine = engine;
        InitializeComponent();
        SourceInitialized += (_, _) => App.DarkTitleBar(this);
        Closed += (_, _) => _closing.Cancel();
        Load();
    }

    private bool IsClosed => _closing.IsCancellationRequested;

    private static Brush R(string key) => (Brush)Application.Current.Resources[key];

    private void Load()
    {
        var s = C.Settings;
        AppleId.Text = s.ICloudAppleId ?? "";
        ApplePassword.Password = C.Secrets.ICloudPassword ?? "";
        ShowICloudEvents.IsChecked = s.ShowICloudEvents;
        GoogleClientId.Text = s.GoogleClientId ?? "";
        GoogleSecret.Password = C.Secrets.GoogleClientSecret ?? "";
        ShowGoogleTasks.IsChecked = s.ShowGoogleTasks;
        ShowGoogleCalendar.IsChecked = s.ShowGoogleCalendar;
        CanvasFeed.Text = C.Secrets.CanvasFeedUrl ?? "";

        var n = s.Notify;
        NotifyOnTime.IsChecked = n.OnTime;
        AllDayTime.Text = Clock(n.AllDayAt);
        NotifyMorning.IsChecked = n.MorningSummary;
        MorningTime.Text = Clock(n.MorningAt);
        NotifyOverdue.IsChecked = n.Overdue;
        OverdueHours.Text = n.OverdueEveryHours.ToString();
        NotifyDeadlines.IsChecked = n.Deadlines;
        DeadlineHours.Text = n.DeadlineHoursBefore.ToString();
        NotifyEvents.IsChecked = n.Events;
        EventMinutes.Text = n.EventMinutesBefore.ToString();
        SnoozeMinutes.Text = n.SnoozeMinutes.ToString();
        FillSounds(n.Sound);

        StartWithWindows.IsChecked = s.StartWithWindows;
        RefreshMinutes.Text = s.RefreshMinutes.ToString();
        EventDays.Text = s.EventDaysAhead.ToString();
        FolderText.Text = $"Settings are kept in {C.Store.Home}. Your logins are stored there encrypted, so only your Windows account can read them.";

        FillCalendars(_engine.Snapshot.Lists.Where(l => l.Source == SourceIds.ICloud).ToList());
        FillGoogleLists(_engine.Snapshot.Lists.Where(l => l.Source == SourceIds.GoogleTasks).ToList());
        UpdateStatus();
    }

    private static string Clock(TimeSpan t) => $"{t.Hours:00}:{t.Minutes:00}";

    private void FillSounds(string current)
    {
        SoundBox.Items.Clear();
        foreach (var (label, value) in Sounds.Choices(current))
        {
            SoundBox.Items.Add(new ComboBoxItem { Content = label, Tag = value });
            if (string.Equals(value, current, StringComparison.OrdinalIgnoreCase)) SoundBox.SelectedIndex = SoundBox.Items.Count - 1;
        }
        if (SoundBox.SelectedIndex < 0) SoundBox.SelectedIndex = 1;
    }

    private string SelectedSound => (SoundBox.SelectedItem as ComboBoxItem)?.Tag as string ?? Sounds.Default;

    private void OnPlaySound(object sender, RoutedEventArgs e) => Sounds.Play(SelectedSound);

    private void OnChooseSound(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Sound files (*.wav)|*.wav", Title = "Choose a notification sound" };
        try { dialog.InitialDirectory = Sounds.MediaFolder; } catch (Exception) { }
        if (dialog.ShowDialog(this) != true) return;
        FillSounds(dialog.FileName);
        Sounds.Play(dialog.FileName);
    }

    private void FillCalendars(List<ItemList> calendars)
    {
        ICloudCalendar.Items.Clear();
        ICloudCalendar.Items.Add(new ComboBoxItem { Content = "Automatic (one called \"Reminders\", else the first)", Tag = null });
        foreach (var cal in calendars.Where(c => c.Writable)) ICloudCalendar.Items.Add(new ComboBoxItem { Content = cal.Name, Tag = cal.Id });
        KeepSaved(ICloudCalendar, C.Settings.ICloudCalendarUrl, "The calendar you chose before (not loaded right now)");
        Select(ICloudCalendar, C.Settings.ICloudCalendarUrl);
    }

    private void FillGoogleLists(List<ItemList> lists)
    {
        GoogleList.Items.Clear();
        GoogleList.Items.Add(new ComboBoxItem { Content = "My default list", Tag = null });
        foreach (var l in lists) GoogleList.Items.Add(new ComboBoxItem { Content = l.Name, Tag = l.Id });
        KeepSaved(GoogleList, C.Settings.GoogleTasksListId, "The list you chose before (not loaded right now)");
        Select(GoogleList, C.Settings.GoogleTasksListId);
    }

    /// <summary>
    /// When the lists couldn't be loaded (offline, or the first check hasn't finished), the saved choice
    /// still gets an entry, so pressing Save doesn't quietly switch it back to automatic.
    /// </summary>
    private static void KeepSaved(ComboBox box, string? id, string label)
    {
        if (string.IsNullOrEmpty(id)) return;
        if (box.Items.Cast<ComboBoxItem>().Any(i => i.Tag as string == id)) return;
        box.Items.Add(new ComboBoxItem { Content = label, Tag = id });
    }

    private static void Select(ComboBox box, string? id)
    {
        box.SelectedIndex = 0;
        for (int i = 0; i < box.Items.Count; i++)
            if (((ComboBoxItem)box.Items[i]).Tag as string == id && id is not null) box.SelectedIndex = i;
    }

    private void UpdateStatus()
    {
        bool icloud = _engine.Service.Source(SourceIds.ICloud).IsEnabled(C);
        Status(ICloudStatus, icloud ? $"Connected as {C.Settings.ICloudAppleId}." : "Not connected.", icloud);
        DisconnectICloud.IsEnabled = icloud;

        bool google = Google.Connected(C);
        Status(GoogleStatus, google ? "Connected." : Google.Configured(C) ? "Key saved, but not signed in yet. Press Connect Google." : "Not connected.", google);
        DisconnectGoogle.IsEnabled = google;

        bool canvas = !string.IsNullOrWhiteSpace(C.Secrets.CanvasFeedUrl);
        Status(CanvasStatus, canvas ? "Canvas feed saved." : "Not set up.", canvas);
        RemoveCanvas.IsEnabled = canvas;
    }

    private static void Status(TextBlock block, string text, bool? good)
    {
        block.Text = text;
        block.Foreground = good switch { true => R("Good"), false => R("Sub"), null => R("Bad") };
    }

    private static void Busy(Button b, bool busy, string idle, string working)
    {
        b.IsEnabled = !busy;
        b.Content = busy ? working : idle;
    }

    // ---------- iCloud ----------

    private async void OnConnectICloud(object sender, RoutedEventArgs e)
    {
        string id = AppleId.Text.Trim(), pw = ApplePassword.Password.Trim();
        if (id.Length == 0 || pw.Length == 0) { Status(ICloudStatus, "Enter your Apple ID and an app-specific password.", null); return; }
        var probe = new SourceContext
        {
            Store = C.Store,
            Settings = new Settings { ICloudAppleId = id },
            Secrets = new Secrets { ICloudPassword = pw },
            Http = C.Http,
            Now = C.Now,
        };
        ICloudSource.ForgetHome();
        Busy(ConnectICloud, true, "Connect iCloud", "Connecting…");
        try
        {
            var cals = await new ICloudSource().CalendarsAsync(probe, _closing.Token);
            C.Settings.ICloudAppleId = id;
            C.Secrets.ICloudPassword = pw;
            C.SaveSettings();
            C.SaveSecrets();
            FillCalendars(cals);
            UpdateStatus();
            Status(ICloudStatus, $"Connected as {id}. Found {cals.Count} calendar{(cals.Count == 1 ? "" : "s")}.", true);
            _ = _engine.RefreshAsync();
        }
        catch (Exception err)
        {
            if (IsClosed) return;
            Status(ICloudStatus, err is UserError ? err.Message : "Connecting to iCloud didn't work: " + err.Message, null);
        }
        finally { if (!IsClosed) Busy(ConnectICloud, false, "Connect iCloud", ""); }
    }

    private void OnDisconnectICloud(object sender, RoutedEventArgs e)
    {
        C.Secrets.ICloudPassword = null;
        C.SaveSecrets();
        ApplePassword.Password = "";
        ICloudSource.ForgetHome();
        UpdateStatus();
        _ = _engine.RefreshAsync();
    }

    // ---------- Google ----------

    private async void OnConnectGoogle(object sender, RoutedEventArgs e)
    {
        string id = GoogleClientId.Text.Trim(), secret = GoogleSecret.Password.Trim();
        if (id.Length == 0 || secret.Length == 0) { Status(GoogleStatus, "Paste both the client ID and the client secret first.", null); return; }
        if (id != C.Settings.GoogleClientId) Google.Disconnect(C);
        C.Settings.GoogleClientId = id;
        C.Secrets.GoogleClientSecret = secret;
        C.SaveSettings();
        C.SaveSecrets();
        Busy(ConnectGoogle, true, "Connect Google", "Waiting for Google…");
        Status(GoogleStatus, "Your browser has opened Google's sign-in page. Sign in there, then come back here.", false);
        try
        {
            await Google.SignInAsync(C, url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), _closing.Token);
            _ = _engine.RefreshAsync(); // signed in and saved, even if this window is closed now
            if (IsClosed) return;
            List<ItemList> lists = new();
            try { lists = await new GoogleTasksSource().ListsAsync(C, _closing.Token); }
            catch (UserError err) { Status(GoogleStatus, "Signed in, but Google Tasks said: " + err.Message, null); }
            if (IsClosed) return;
            FillGoogleLists(lists);
            UpdateStatus();
            if (lists.Count > 0) Status(GoogleStatus, $"Connected. Found {lists.Count} task list{(lists.Count == 1 ? "" : "s")}.", true);
            Activate();
        }
        catch (Exception) when (IsClosed) { }
        catch (UserError err) { Status(GoogleStatus, err.Message, null); }
        catch (Exception err) { Status(GoogleStatus, "Google sign-in didn't work: " + err.Message, null); }
        finally { if (!IsClosed) Busy(ConnectGoogle, false, "Connect Google", ""); }
    }

    private void OnDisconnectGoogle(object sender, RoutedEventArgs e)
    {
        Google.Disconnect(C);
        UpdateStatus();
        _ = _engine.RefreshAsync();
    }

    // ---------- Canvas ----------

    private async void OnCheckCanvas(object sender, RoutedEventArgs e)
    {
        string text = CanvasFeed.Text.Trim();
        try { CanvasSource.FeedUri(text); }
        catch (UserError err) { Status(CanvasStatus, err.Message, null); return; }
        var probe = new SourceContext
        {
            Store = C.Store,
            Settings = C.Settings,
            Secrets = new Secrets { CanvasFeedUrl = text },
            Http = C.Http,
            Now = C.Now,
        };
        Busy(CheckCanvas, true, "Check and save Canvas feed", "Checking…");
        try
        {
            var result = await new CanvasSource().FetchAsync(probe, _closing.Token);
            C.Secrets.CanvasFeedUrl = text;
            C.SaveSecrets();
            UpdateStatus();
            Status(CanvasStatus, $"Saved. Found {result.Items.Count} due date{(result.Items.Count == 1 ? "" : "s")} coming up or just past.", true);
            _ = _engine.RefreshAsync();
        }
        catch (Exception err)
        {
            if (IsClosed) return;
            Status(CanvasStatus, err is UserError ? err.Message : "Checking the Canvas feed didn't work: " + err.Message, null);
        }
        finally { if (!IsClosed) Busy(CheckCanvas, false, "Check and save Canvas feed", ""); }
    }

    private void OnRemoveCanvas(object sender, RoutedEventArgs e)
    {
        C.Secrets.CanvasFeedUrl = null;
        C.SaveSecrets();
        CanvasFeed.Text = "";
        UpdateStatus();
        _ = _engine.RefreshAsync();
    }

    // ---------- save ----------

    private static bool Number(TextBox box, int min, int max, out int value) =>
        int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

    private static bool ClockText(TextBox box, out string value)
    {
        value = box.Text.Trim();
        var t = Fmt.ParseClock(value, TimeSpan.MinValue);
        if (t == TimeSpan.MinValue) return false;
        value = Clock(t);
        return true;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var problems = new List<string>();
        if (!ClockText(AllDayTime, out var allDay)) problems.Add("the day-only alert time (use 24-hour time like 09:00)");
        if (!ClockText(MorningTime, out var morning)) problems.Add("the morning summary time (like 08:00)");
        if (!Number(OverdueHours, 1, 24, out int overdue)) problems.Add("overdue hours (1 to 24)");
        if (!Number(DeadlineHours, 1, 168, out int deadline)) problems.Add("deadline hours (1 to 168)");
        if (!Number(EventMinutes, 0, 240, out int eventMins)) problems.Add("event minutes (0 to 240)");
        if (!Number(RefreshMinutes, 1, 120, out int refresh)) problems.Add("check minutes (1 to 120)");
        if (!Number(EventDays, 1, 90, out int days)) problems.Add("event days (1 to 90)");
        if (!Number(SnoozeMinutes, 1, 720, out int snooze)) problems.Add("snooze minutes (1 to 720)");
        if (problems.Count > 0)
        {
            SaveStatus.Text = "Check " + string.Join(", ", problems) + ".";
            SaveStatus.Foreground = R("Bad");
            return;
        }

        var s = C.Settings;
        s.ShowICloudEvents = ShowICloudEvents.IsChecked == true;
        s.ICloudCalendarUrl = (ICloudCalendar.SelectedItem as ComboBoxItem)?.Tag as string;
        s.ShowGoogleTasks = ShowGoogleTasks.IsChecked == true;
        s.ShowGoogleCalendar = ShowGoogleCalendar.IsChecked == true;
        s.GoogleTasksListId = (GoogleList.SelectedItem as ComboBoxItem)?.Tag as string;
        s.Notify.OnTime = NotifyOnTime.IsChecked == true;
        s.Notify.AllDayTime = allDay;
        s.Notify.MorningSummary = NotifyMorning.IsChecked == true;
        s.Notify.MorningTime = morning;
        s.Notify.Overdue = NotifyOverdue.IsChecked == true;
        s.Notify.OverdueEveryHours = overdue;
        s.Notify.Deadlines = NotifyDeadlines.IsChecked == true;
        s.Notify.DeadlineHoursBefore = deadline;
        s.Notify.Events = NotifyEvents.IsChecked == true;
        s.Notify.EventMinutesBefore = eventMins;
        s.Notify.SnoozeMinutes = snooze;
        s.Notify.Sound = SelectedSound;
        s.StartWithWindows = StartWithWindows.IsChecked == true;
        s.RefreshMinutes = refresh;
        s.EventDaysAhead = days;
        _engine.ApplySettings();
        Close();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnTestNotification(object sender, RoutedEventArgs e) => _engine.TestNotification(SelectedSound);

    private void OnOpenLink(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url }) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", "\"" + C.Store.Home + "\"") { UseShellExecute = true });
}
