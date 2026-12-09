using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Reminders.Core;

namespace Reminders.App;

/// <summary>Changes a reminder's title, date, repeat, alert and notes, or deletes it.</summary>
internal partial class EditWindow : Window
{
    private readonly Engine _engine;
    private readonly Item _item;

    /// <summary>The user pressed Delete; the main window deletes it (so it can offer Undo).</summary>
    public bool DeleteRequested { get; private set; }
    public Item? Saved { get; private set; }

    public EditWindow(Engine engine, Item item)
    {
        _engine = engine;
        _item = item;
        InitializeComponent();
        SourceInitialized += (_, _) => App.DarkTitleBar(this);

        var source = engine.Service.Source(item.Source);
        WhereText.Text = "Saved in " + (item.ListName.Length > 0 && item.ListName != SourceIds.Label(item.Source)
            ? $"{SourceIds.Label(item.Source)} · {item.ListName}" : SourceIds.Label(item.Source)) + ".";
        TitleBox.Text = item.Title;
        // Written the way you'd type it ("18 nov 2026 7pm"), so it's easy to change a part.
        WhenBox.Text = item.When is DateTime w
            ? (w.ToString("d MMM yyyy", Fmt.Culture) + (item.AllDay ? "" : " " + Fmt.Time(w))).ToLowerInvariant()
            : "";
        NotesBox.Text = item.Notes;
        Choices.FillRepeat(RepeatBox, item.Repeat);
        Choices.FillAlert(AlertBox, item.AlertBefore, prefix: false);
        if (!source.CanRepeat)
        {
            RepeatBox.IsEnabled = false;
            RepeatHelp.Text = $"{SourceIds.Label(item.Source)} can't keep a repeat. Reminders saved to iCloud or This PC can repeat.";
            RepeatHelp.Visibility = Visibility.Visible;
        }
        else if (item.Repeat != Repeat.None)
        {
            RepeatHelp.Text = "Ticking it off moves it to its next date.";
            RepeatHelp.Visibility = Visibility.Visible;
        }
        UpdatePreview();
        Loaded += (_, _) => { TitleBox.Focus(); TitleBox.SelectAll(); };
    }

    private static Brush R(string key) => (Brush)Application.Current.Resources[key];

    private When? Parsed(out string? error)
    {
        error = null;
        string text = WhenBox.Text.Trim();
        if (text.Length == 0) return null;
        if (WhenParser.TryParse(text, Ics.Local(DateTime.Now), out var when, out var err)) return when;
        error = err;
        return null;
    }

    private void UpdatePreview()
    {
        var when = Parsed(out var error);
        if (error is not null) { WhenPreview.Text = error; WhenPreview.Foreground = R("Bad"); }
        else if (when is When w) { WhenPreview.Text = "When: " + w.Describe(Ics.Local(DateTime.Now)); WhenPreview.Foreground = R("Sub"); }
        else { WhenPreview.Text = "No date: it just stays on the list."; WhenPreview.Foreground = R("Sub"); }
    }

    private void OnWhenChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) UpdatePreview();
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var when = Parsed(out var error);
        if (error is not null) { ShowError(error); WhenBox.Focus(); return; }
        var edit = new ReminderEdit(TitleBox.Text, when, NotesBox.Text, Choices.SelectedRepeat(RepeatBox), Choices.SelectedAlert(AlertBox));
        SaveButton.IsEnabled = false;
        SaveButton.Content = "Saving…";
        try
        {
            Saved = await _engine.UpdateAsync(_item, edit);
            DialogResult = true;
        }
        catch (UserError err) { ShowError(err.Message); }
        catch (Exception) { ShowError("Couldn't save that. Try again."); }
        finally
        {
            if (IsVisible) { SaveButton.IsEnabled = true; SaveButton.Content = "Save changes"; }
        }
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        DeleteRequested = true;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}

/// <summary>The Repeat and Alert drop-downs, shared by the add form and the edit window.</summary>
internal static class Choices
{
    public static void FillRepeat(ComboBox box, Repeat selected)
    {
        box.Items.Clear();
        foreach (var (label, value) in Repeats.Options)
        {
            box.Items.Add(new ComboBoxItem { Content = label, Tag = value });
            if (value == selected) box.SelectedIndex = box.Items.Count - 1;
        }
    }

    public static void FillAlert(ComboBox box, int? selected, bool prefix)
    {
        box.Items.Clear();
        bool found = false;
        foreach (var (label, value) in Alerts.Options)
        {
            box.Items.Add(new ComboBoxItem { Content = Text(label, value, prefix), Tag = value });
            if (value == selected) { box.SelectedIndex = box.Items.Count - 1; found = true; }
        }
        if (!found) // an odd one set from the command line, like 45m
        {
            box.Items.Add(new ComboBoxItem { Content = Text(Alerts.Label(selected), selected, prefix), Tag = selected });
            box.SelectedIndex = box.Items.Count - 1;
        }
    }

    private static string Text(string label, int? value, bool prefix) =>
        !prefix || value == Alerts.None ? label : "Alert " + label.ToLowerInvariant();

    public static Repeat SelectedRepeat(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag is Repeat r ? r : Reminders.Core.Repeat.None;
    public static int? SelectedAlert(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as int?;
}
