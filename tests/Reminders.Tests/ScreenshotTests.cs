using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Reminders.App;
using Reminders.Core;
using Xunit;

namespace Reminders.Tests;

/// <summary>
/// Renders the real windows with sample data to PNG. Only runs when SCREENSHOT_DIR is set:
///   $env:SCREENSHOT_DIR="docs"; dotnet test --filter Screenshot
/// Uses a throwaway settings folder, so it never touches real accounts or the startup list.
/// </summary>
public class ScreenshotTests
{
    [Fact]
    public void Screenshot()
    {
        string? dir = Environment.GetEnvironmentVariable("SCREENSHOT_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        string home = Path.Combine(Path.GetTempPath(), "reminders-shot-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("REMINDERS_HOME", home);
        Seed(new Store(home));

        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                var app = new App.App();
                app.InitializeComponent();
                app.ApplyTheme();
                using var tray = new TrayIcon();
                var engine = new Engine(tray);
                var main = new MainWindow(engine) { Left = -4000, Top = 0, ShowInTaskbar = false, Height = 1000 };
                main.Show();
                Shoot(main, app, Path.Combine(dir, "main.png"));
                main.SetView("week");
                Shoot(main, app, Path.Combine(dir, "week.png"));
                main.SetView("month");
                Shoot(main, app, Path.Combine(dir, "month.png"));
                main.SetView("list");
                var editing = engine.Snapshot.Items.First(i => i.Title == "Take bins out");
                var edit = new EditWindow(engine, editing) { Left = -4000, Top = 0, ShowInTaskbar = false };
                edit.Show();
                Shoot(edit, app, Path.Combine(dir, "edit.png"));
                edit.Close();
                engine.Popups.Show(new Note("Call John about the car", "Due now · 3pm · Reminders", editing.Key, true));
                var pop = engine.Popups.OpenWindows[0];
                pop.Left = -4000;
                Shoot(pop, app, Path.Combine(dir, "popup.png"));
                engine.Popups.CloseAll();
                var settings = new SettingsWindow(engine) { Left = -4000, Top = 0, ShowInTaskbar = false, Height = 2300 };
                settings.Show();
                Shoot(settings, app, Path.Combine(dir, "settings.png"));
                settings.Close();
                main.Quit();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        Environment.SetEnvironmentVariable("REMINDERS_HOME", null);
        try { Directory.Delete(home, true); } catch (IOException) { }
        if (error is not null) throw error;
    }

    private static void Shoot(Window w, Application app, string path)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var content = (FrameworkElement)w.Content;
            var dpi = VisualTreeHelper.GetDpi(w);
            var bmp = new RenderTargetBitmap((int)(content.ActualWidth * dpi.DpiScaleX), (int)(content.ActualHeight * dpi.DpiScaleY),
                96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen())
                dc.DrawRectangle((Brush)app.Resources["Bg"], null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
            bmp.Render(bg);
            bmp.Render(content);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(path)) enc.Save(fs);
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Seed(Store store)
    {
        var today = DateTime.Today;
        var items = new List<Item>
        {
            new() { Source = SourceIds.ICloud, ListName = "Reminders", Id = "1", Title = "Pay phone bill", When = today.AddDays(-1).AddHours(17), Kind = ItemKind.Reminder, CanComplete = true },
            new() { Source = SourceIds.ICloud, ListName = "Reminders", Id = "2", Title = "Call John about the car", When = today.AddHours(15), Kind = ItemKind.Reminder, CanComplete = true, Notes = "Ask about the rego and the service" },
            new() { Source = SourceIds.GoogleCalendar, ListName = "Me", Id = "3", Title = "Gym", When = today.AddHours(18), Kind = ItemKind.Event, Url = "https://calendar.google.com" },
            new() { Source = SourceIds.GoogleTasks, ListName = "My Tasks", Id = "4", Title = "Buy printer ink", When = today.AddDays(1), AllDay = true, Kind = ItemKind.Task, CanComplete = true },
            new() { Source = SourceIds.Canvas, ListName = "ENG101", Id = "5", Title = "Essay 2 [ENG101]", When = today.AddDays(2).AddHours(23).AddMinutes(59), Kind = ItemKind.Deadline, CanComplete = true, Url = "https://canvas.example.com" },
            new() { Source = SourceIds.ICloud, ListName = "Home", Id = "6", Title = "Dentist", When = today.AddDays(5).AddHours(9.5), Kind = ItemKind.Event },
            new() { Source = SourceIds.Local, ListName = "This PC", Id = "7", Title = "Back up photos", When = null, Kind = ItemKind.Reminder, CanComplete = true },
            new() { Source = SourceIds.Local, ListName = "This PC", Id = "8", Title = "Take bins out", When = today.AddDays(1).AddHours(19), Kind = ItemKind.Reminder, CanComplete = true, Repeat = Repeat.Weekly, AlertBefore = 30 },
            new() { Source = SourceIds.ICloud, ListName = "Reminders", Id = "9", Title = "Vitamins", When = today.AddDays(-3).AddHours(8), Kind = ItemKind.Reminder, CanComplete = true, Repeat = Repeat.Daily },
        };
        store.SaveState(new AppState { Cache = items, LastSync = DateTime.Now, LastSummary = DateTime.Now, LastNag = DateTime.Now });
        store.SaveSettings(new Settings());
    }
}
