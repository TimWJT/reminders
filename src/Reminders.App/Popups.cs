using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Reminders.Core;

namespace Reminders.App;

/// <summary>
/// Reminders' own pop-ups in the bottom-right corner, stacked upwards. A reminder's pop-up stays until you
/// tick it off, snooze it or close it; summaries close by themselves. Windows' own notifications can't carry
/// buttons without an extra library, so these are ordinary windows that never take the keyboard focus.
/// </summary>
internal sealed class Popups
{
    public const int MaxOpen = 4;
    private readonly List<Window> _open = new();
    private readonly Queue<Note> _pending = new();
    internal IReadOnlyList<Window> OpenWindows => _open;

    public Action<Note>? Done { get; set; }
    public Action<string, int>? Snooze { get; set; }
    public Action? Open { get; set; }
    public Func<int> SnoozeMinutes { get; set; } = () => 10;

    public void Show(Note note)
    {
        if (_open.Count >= MaxOpen)
        {
            _pending.Enqueue(note);
            return;
        }
        ShowNow(note);
    }

    private void ShowNow(Note note)
    {
        var w = Build(note);
        _open.Add(w);
        DispatcherTimer? timer = null;
        if (note.ItemKey is null)
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
            timer.Tick += (_, _) => { timer.Stop(); if (!w.IsMouseOver) w.Close(); else timer.Start(); };
        }
        w.Closed += (_, _) =>
        {
            timer?.Stop();
            _open.Remove(w);
            Layout();
            if (_pending.Count > 0 && _open.Count < MaxOpen)
                ShowNow(_pending.Dequeue());
        };
        w.Show();
        Layout();
        timer?.Start();
    }

    public void CloseFor(string itemKey)
    {
        CloseWhere(n => n.ItemKey == itemKey);
    }

    /// <summary>Closes (and drops from the queue) every reminder pop-up the test says is out of date.</summary>
    public void CloseWhere(Func<Note, bool> stale)
    {
        if (_pending.Any(stale))
        {
            var kept = _pending.Where(n => !stale(n)).ToList();
            _pending.Clear();
            foreach (var n in kept) _pending.Enqueue(n);
        }
        foreach (var w in _open.Where(w => w.Tag is Note n && stale(n)).ToList()) w.Close();
    }

    public void CloseAll()
    {
        _pending.Clear();
        foreach (var w in _open.ToList()) w.Close();
    }

    private void Layout()
    {
        var area = SystemParameters.WorkArea;
        double bottom = area.Bottom - 12;
        for (int i = _open.Count - 1; i >= 0; i--)
        {
            var w = _open[i];
            w.UpdateLayout();
            double h = w.ActualHeight > 0 ? w.ActualHeight : 150;
            w.Left = area.Right - w.Width - 12;
            w.Top = bottom - h;
            bottom -= h + 8;
        }
    }

    private static Brush R(string key) => (Brush)Application.Current.Resources[key];
    private static Style S(string key) => (Style)Application.Current.Resources[key];

    private Window Build(Note note)
    {
        var w = new Window
        {
            Width = 380, SizeToContent = SizeToContent.Height, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false,
            ShowActivated = false, Tag = note, FontFamily = new FontFamily("Segoe UI"), Foreground = R("Text"),
            Title = "Reminder: " + note.Title,
        };
        w.SetResourceReference(Window.ForegroundProperty, "Text");

        var close = new Button
        {
            Content = "✕", Style = S("SmallButton"), Padding = new Thickness(8, 2, 8, 2), FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, ToolTip = "Close this pop-up",
        };
        close.Click += (_, _) => w.Close();

        var title = new TextBlock { Text = note.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 40, 0) };
        var body = new TextBlock { Text = note.Body, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        body.SetResourceReference(TextBlock.ForegroundProperty, "Sub");

        var text = new StackPanel { Cursor = Cursors.Hand, Background = Brushes.Transparent, ToolTip = "Open Reminders" };
        text.Children.Add(title);
        text.Children.Add(body);
        text.MouseLeftButtonUp += (_, _) => { Open?.Invoke(); if (note.ItemKey is null) w.Close(); };

        var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        Button Add(string label, string style, Action click)
        {
            var b = new Button { Content = label, Style = S(style), Padding = new Thickness(12, 6, 12, 6), FontSize = 13, Margin = new Thickness(0, 0, 8, 0) };
            b.Click += (_, _) => click();
            buttons.Children.Add(b);
            return b;
        }
        if (note.ItemKey is string key)
        {
            if (note.CanDone) Add("Tick off", "PrimaryButton", () => { Done?.Invoke(note); w.Close(); });
            int mins = Math.Clamp(SnoozeMinutes(), 1, 24 * 60);
            Add("Snooze " + Minutes(mins), "SmallButton", () => { Snooze?.Invoke(key, mins); w.Close(); });
            if (mins != 60) Add("Snooze 1 hour", "SmallButton", () => { Snooze?.Invoke(key, 60); w.Close(); });
        }
        else
        {
            Add("Open Reminders", "SmallButton", () => { Open?.Invoke(); w.Close(); });
        }

        var grid = new Grid();
        var stack = new StackPanel();
        stack.Children.Add(text);
        stack.Children.Add(buttons);
        grid.Children.Add(stack);
        grid.Children.Add(close);

        var card = new Border
        {
            CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(16, 14, 12, 14),
            Margin = new Thickness(10), Child = grid,
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.35 },
        };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, note.ItemKey is null ? "Border" : "Accent");
        w.Content = card;
        // Keep the 10px shadow margin out of the visible gap at the edges.
        w.Width = 380 + 20;
        return w;
    }

    internal static string Minutes(int m) => m % 60 == 0 ? (m == 60 ? "1 hour" : $"{m / 60} hours") : $"{m} min";
}

/// <summary>The sound a pop-up plays: none, Windows' notification sound, or any .wav file.</summary>
internal static class Sounds
{
    public const string None = "none", Default = "default";
    private static SoundPlayer? _player;
    public static string MediaFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");

    /// <summary>Choices for Settings: (label, setting value).</summary>
    public static List<(string Label, string Value)> Choices(string current)
    {
        var list = new List<(string, string)> { ("No sound", None), ("Windows notification sound", Default) };
        try
        {
            foreach (var f in Directory.GetFiles(MediaFolder, "*.wav").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                list.Add((Path.GetFileNameWithoutExtension(f), f));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (current is not (None or Default) && !list.Any(c => string.Equals(c.Item2, current, StringComparison.OrdinalIgnoreCase)))
            list.Add((Path.GetFileNameWithoutExtension(current) + " (your file)", current));
        return list;
    }

    public static string? Resolve(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting) || setting == None) return null;
        if (setting == Default)
        {
            foreach (var name in new[] { "Windows Notify System Generic.wav", "Windows Notify.wav", "notify.wav" })
            {
                string p = Path.Combine(MediaFolder, name);
                if (File.Exists(p)) return p;
            }
            return null;
        }
        return File.Exists(setting) ? setting : null;
    }

    public static void Play(string? setting)
    {
        if (Resolve(setting) is not string path) return;
        try
        {
            var old = _player;
            _player = new SoundPlayer(path); // kept in a field so it isn't cut off
            old?.Dispose();
            _player.Play();
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException) { }
    }
}
