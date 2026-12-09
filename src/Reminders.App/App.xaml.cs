using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Reminders.App;

public partial class App : Application
{
    private const string InstanceName = "Reminders.TimWJT.SingleInstance";
    private Mutex? _mutex;
    private EventWaitHandle? _showSignal;
    private UserPreferenceChangedEventHandler? _themeHandler;
    private Engine? _engine;
    private TrayIcon? _tray;

    public static bool IsDark { get; private set; }
    public static event Action? ThemeChanged;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Only one copy runs per settings folder. Starting it again just brings the window forward.
        // A trial copy (REMINDERS_HOME set) gets its own name, so it can run next to the real one.
        var store = new Reminders.Core.Store();
        string name = store.IsDefaultHome ? InstanceName : InstanceName + "." + store.HomeHash;
        _mutex = new Mutex(true, name, out bool first);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Show");
        if (!first)
        {
            _showSignal.Set();
            Shutdown();
            return;
        }

        base.OnStartup(e);
        CatchCrashes(store);
        ApplyTheme();
        _themeHandler = (_, args) =>
        {
            if (args.Category == UserPreferenceCategory.General) Dispatcher.BeginInvoke(ApplyTheme);
        };
        SystemEvents.UserPreferenceChanged += _themeHandler;

        _tray = new TrayIcon();
        _engine = new Engine(_tray);
        bool startHidden = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        var window = new MainWindow(_engine);
        MainWindow = window;

        _tray.OpenRequested += window.ShowFromTray;
        _tray.AddRequested += window.ShowForAdding;
        _tray.SettingsRequested += () => { window.ShowFromTray(); window.OpenSettings(); };
        _tray.RefreshRequested += () => _ = _engine.RefreshAsync();
        _tray.QuitRequested += Quit;
        _engine.Popups.Open = window.ShowFromTray;
        SessionEnding += (_, _) => Quit();

        // First run, or started by hand: show the window. At Windows startup it waits in the tray.
        if (!startHidden || !_engine.Ctx.Store.HasSettings) window.Show();
        _engine.Start();

        var listener = new Thread(() =>
        {
            try
            {
                while (_showSignal.WaitOne())
                    Dispatcher.BeginInvoke(window.ShowFromTray);
            }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true, Name = "show-signal" };
        listener.Start();
    }

    /// <summary>
    /// A bug in one button shouldn't close the tray app (and stop every reminder): the error is written to
    /// crash.log in the settings folder, a short note pops up, and the app keeps running.
    /// </summary>
    private void CatchCrashes(Reminders.Core.Store store)
    {
        DateTime lastShown = DateTime.MinValue;
        void Log(Exception ex)
        {
            try
            {
                string path = store.PathOf("crash.log");
                if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 512 * 1024) System.IO.File.Delete(path);
                System.IO.File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}" + Environment.NewLine + Environment.NewLine);
            }
            catch (Exception) { }
        }
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            var ex = args.Exception;
            if (ex is not Reminders.Core.UserError) Log(ex);
            if (DateTime.Now - lastShown < TimeSpan.FromSeconds(10)) return; // don't stack the same note
            lastShown = DateTime.Now;
            _tray?.Notify(ex is Reminders.Core.UserError ? "Reminders" : "Something went wrong",
                ex is Reminders.Core.UserError ? ex.Message : $"Reminders is still running. Details are in {store.PathOf("crash.log")}.", null);
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) => { Log(args.Exception); args.SetObserved(); };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => { if (args.ExceptionObject is Exception ex) Log(ex); };
    }

    public void Quit()
    {
        (MainWindow as MainWindow)?.Quit();
        foreach (Window w in Windows) if (w is not Reminders.App.MainWindow) w.Close();
        _engine?.Dispose();
        _tray?.Dispose();
        _tray = null;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_themeHandler is not null) SystemEvents.UserPreferenceChanged -= _themeHandler;
        _tray?.Dispose();
        _showSignal?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Follows Windows' light/dark app setting.</summary>
    public void ApplyTheme()
    {
        bool dark = false;
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false))
        {
            if (key?.GetValue("AppsUseLightTheme") is int light) dark = light == 0;
        }
        void Set(string name, string lightHex, string darkHex) =>
            Resources[name] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkHex : lightHex));

        Set("Bg", "#F4F5F7", "#15171B");
        Set("Card", "#FFFFFF", "#1E2127");
        Set("FieldBg", "#FFFFFF", "#262A31");
        Set("Hover", "#F0F2F5", "#2C3038");
        Set("Border", "#D9DDE3", "#363B44");
        Set("Text", "#1A1D23", "#E9EBEE");
        Set("Sub", "#5D6673", "#A1A8B3");
        Set("Accent", "#2563EB", "#4F8CFF");
        Set("AccentText", "#FFFFFF", "#0B1220");
        Set("WarnBg", "#FEF3C7", "#3A2A08");
        Set("WarnFg", "#92400E", "#FCD34D");
        Set("Bad", "#B91C1C", "#F87171");
        Set("Good", "#166534", "#6EE7A0");
        Set("ICloudBg", "#E0ECFF", "#1B2B4D");
        Set("ICloudFg", "#1D4ED8", "#9DBBFF");
        Set("GTasksBg", "#DCF5E3", "#14301E");
        Set("GTasksFg", "#166534", "#6EE7A0");
        Set("GCalBg", "#D5F3F3", "#11312F");
        Set("GCalFg", "#0F6B6B", "#6ADCD6");
        Set("CanvasBg", "#FDE4DC", "#3A1E15");
        Set("CanvasFg", "#B4370F", "#FFA07F");
        Set("LocalBg", "#ECEEF1", "#2A2E35");
        Set("LocalFg", "#4B5563", "#C3C9D2");

        IsDark = dark;
        foreach (Window w in Windows) DarkTitleBar(w);
        ThemeChanged?.Invoke();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Makes the window's title bar dark when Windows is dark.</summary>
    public static void DarkTitleBar(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        int on = IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));
    }
}
