using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace Reminders.App;

/// <summary>The bell by the clock. A red dot means something is overdue.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private Icon? _current;
    private bool? _alert;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? AddRequested;
    public event Action? RefreshRequested;
    public event Action? SettingsRequested;
    public event Action? QuitRequested;

    public TrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Reminders", null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add("Add a reminder…", null, (_, _) => AddRequested?.Invoke());
        menu.Items.Add("Refresh now", null, (_, _) => RefreshRequested?.Invoke());
        menu.Items.Add("Settings…", null, (_, _) => SettingsRequested?.Invoke());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit Reminders", null, (_, _) => QuitRequested?.Invoke());

        _icon = new Forms.NotifyIcon { Text = "Reminders", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) OpenRequested?.Invoke(); };
        _icon.BalloonTipClicked += (_, _) => OpenRequested?.Invoke();
        SetState(false, "Reminders");
    }

    public void SetState(bool alert, string tooltip)
    {
        if (_disposed) return;
        _icon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        if (_alert == alert) return;
        _alert = alert;
        var old = _current;
        _current = Draw(32, alert);
        _icon.Icon = _current;
        old?.Dispose();
    }

    /// <summary>Shows a Windows notification (it also lands in the notification centre).</summary>
    public void Notify(string title, string text, string? key)
    {
        if (_disposed) return;
        _icon.BalloonTipTitle = title.Length > 63 ? title[..62] + "…" : title;
        _icon.BalloonTipText = text.Length > 250 ? text[..249] + "…" : (text.Length == 0 ? " " : text);
        _icon.BalloonTipIcon = Forms.ToolTipIcon.None;
        _icon.ShowBalloonTip(10_000);
    }

    internal static Icon Draw(int size, bool alert)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            float s = size / 64f;
            using var path = new GraphicsPath();
            path.AddArc(15 * s, 8 * s, 34 * s, 34 * s, 180, 180);
            path.AddLine(49 * s, 25 * s, 50 * s, 42 * s);
            path.AddLine(50 * s, 42 * s, 57 * s, 50 * s);
            path.AddLine(57 * s, 50 * s, 7 * s, 50 * s);
            path.AddLine(7 * s, 50 * s, 14 * s, 42 * s);
            path.AddLine(14 * s, 42 * s, 15 * s, 25 * s);
            path.CloseFigure();
            using var shadow = new Pen(Color.FromArgb(150, 0, 0, 0), 5 * s) { LineJoin = LineJoin.Round };
            g.DrawPath(shadow, path);
            g.FillPath(Brushes.White, path);
            g.FillEllipse(Brushes.White, 25 * s, 50 * s, 14 * s, 12 * s);
            if (alert)
            {
                using var red = new SolidBrush(Color.FromArgb(239, 68, 68));
                using var ring = new Pen(Color.FromArgb(30, 30, 30), 3 * s);
                g.FillEllipse(red, 38 * s, 2 * s, 24 * s, 24 * s);
                g.DrawEllipse(ring, 38 * s, 2 * s, 24 * s, 24 * s);
            }
        }
        IntPtr h = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(h);
            return (Icon)temp.Clone();
        }
        finally { DestroyIcon(h); }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _icon.Visible = false;
        var menu = _icon.ContextMenuStrip;
        _icon.Dispose();
        menu?.Dispose();
        _current?.Dispose();
    }
}
