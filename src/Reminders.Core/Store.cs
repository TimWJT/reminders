using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reminders.Core;

public sealed class Settings
{
    public string? ICloudAppleId { get; set; }
    /// <summary>The iCloud calendar new reminders go into. Empty = one called "Reminders", else the first.</summary>
    public string? ICloudCalendarUrl { get; set; }
    public bool ShowICloudEvents { get; set; } = true;

    public string? GoogleClientId { get; set; }
    public bool ShowGoogleTasks { get; set; } = true;
    public bool ShowGoogleCalendar { get; set; } = true;
    public string? GoogleTasksListId { get; set; }

    public bool StartWithWindows { get; set; } = true;
    public int RefreshMinutes { get; set; } = 5;
    public int EventDaysAhead { get; set; } = 14;

    public NotifySettings Notify { get; set; } = new();
}

public sealed class NotifySettings
{
    public bool OnTime { get; set; } = true;
    public string AllDayTime { get; set; } = "09:00";
    public bool MorningSummary { get; set; } = true;
    public string MorningTime { get; set; } = "08:00";
    public bool Overdue { get; set; } = true;
    public int OverdueEveryHours { get; set; } = 3;
    public bool Deadlines { get; set; } = true;
    public int DeadlineHoursBefore { get; set; } = 24;
    public bool Events { get; set; } = true;
    public int EventMinutesBefore { get; set; } = 10;
    /// <summary>"none", "default" (the Windows notification sound), or a .wav file's full path.</summary>
    public string Sound { get; set; } = "default";
    /// <summary>Snooze lengths offered on a pop-up, in minutes.</summary>
    public int SnoozeMinutes { get; set; } = 10;

    public TimeSpan AllDayAt => Fmt.ParseClock(AllDayTime, TimeSpan.FromHours(9));
    public TimeSpan MorningAt => Fmt.ParseClock(MorningTime, TimeSpan.FromHours(8));
}

/// <summary>Logins. Saved encrypted for the current Windows account (DPAPI), never in plain text.</summary>
public sealed class Secrets
{
    public string? ICloudPassword { get; set; }
    public string? GoogleClientSecret { get; set; }
    public string? GoogleRefreshToken { get; set; }
    public string? GoogleAccessToken { get; set; }
    public DateTime GoogleExpiresUtc { get; set; }
    public string? CanvasFeedUrl { get; set; }

    /// <summary>
    /// secrets.dat exists but stayed locked when this was read, so this object is empty only because the
    /// read failed. Saving it would erase every login, so <see cref="Store.SaveSecrets"/> refuses it.
    /// </summary>
    [JsonIgnore] public bool Unreadable { get; init; }
}

/// <summary>What the tray app remembers between runs: what it already popped up, and the last list it saw.</summary>
public sealed class AppState
{
    public Dictionary<string, DateTime> Sent { get; set; } = new();
    public DateTime? LastSummary { get; set; }
    public DateTime? LastNag { get; set; }
    public DateTime? LastSync { get; set; }
    public List<Item> Cache { get; set; } = new();
    /// <summary>Snoozed pop-ups: item key → when to pop up again.</summary>
    public Dictionary<string, DateTime> Snoozed { get; set; } = new();
    /// <summary>The item's When.Ticks when it was snoozed, so completing a repeating item elsewhere cancels the stale snooze.</summary>
    public Dictionary<string, long?> SnoozedWhen { get; set; } = new();
}

/// <summary>
/// The app's folder (%APPDATA%\Reminders, or REMINDERS_HOME). Both the tray app and the
/// command line read and write here, so every write is atomic.
/// </summary>
public sealed class Store
{
    public const string SignalFile = "changed.signal";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Home { get; }
    /// <summary>False when REMINDERS_HOME points somewhere else (tests, trial runs). Startup registration is skipped then.</summary>
    public bool IsDefaultHome { get; }

    public Store(string? home = null)
    {
        home ??= Environment.GetEnvironmentVariable("REMINDERS_HOME");
        IsDefaultHome = string.IsNullOrWhiteSpace(home);
        Home = IsDefaultHome
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Reminders")
            : Path.GetFullPath(home!);
        Directory.CreateDirectory(Home);
    }

    public string PathOf(string name) => Path.Combine(Home, name);
    public bool HasSettings => File.Exists(PathOf("settings.json"));

    public Settings LoadSettings() => Read<Settings>("settings.json");
    public void SaveSettings(Settings s) => Write("settings.json", s);
    public AppState LoadState() => Read<AppState>("state.json");
    public void SaveState(AppState s) => Write("state.json", s);
    public List<Item> LoadLocal() => Read<List<Item>>("local.json", strict: true);
    public void SaveLocal(List<Item> items) => Write("local.json", items);
    /// <summary>The last few things ticked off, so "undo" can find them after they leave the list.</summary>
    public List<Item> LoadRecentDone() => Read<List<Item>>("recent-done.json", strict: true);
    public void SaveRecentDone(List<Item> items) => Write("recent-done.json", items);
    public HashSet<string> LoadDismissed() => Read<HashSet<string>>("dismissed.json", strict: true);
    public void SaveDismissed(HashSet<string> keys) => Write("dismissed.json", keys);
    /// <summary>Per-item alerts for services that can't keep one (Google Tasks), by item key.</summary>
    public Dictionary<string, int> LoadAlerts() => Read<Dictionary<string, int>>("alerts.json", strict: true);
    public void SaveAlerts(Dictionary<string, int> alerts) => Write("alerts.json", alerts);
    /// <summary>Anchor day-of-month for monthly/yearly repeating reminders (e.g. 31st), by item key.</summary>
    public Dictionary<string, int> LoadAnchors() => Read<Dictionary<string, int>>("anchors.json", strict: true);
    public void SaveAnchors(Dictionary<string, int> anchors) => Write("anchors.json", anchors);

    public Secrets LoadSecrets(bool strict = false)
    {
        string path = PathOf("secrets.dat");
        for (int attempt = 0; ; attempt++)
        {
            byte[] raw;
            try { raw = File.ReadAllBytes(path); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new Secrets(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt < 5) { Thread.Sleep(50); continue; }
                if (strict) throw new UserError($"Couldn't read secrets.dat in {Home}. Close anything that has it open and try again.");
                return new Secrets { Unreadable = true };
            }
            try { return JsonSerializer.Deserialize<Secrets>(Dpapi.Unprotect(raw), Json) ?? new Secrets(); }
            catch (Exception e) when (e is JsonException or UserError)
            {
                try { File.Copy(path, $"{path}.broken-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true); } catch (IOException) { }
                if (strict) throw new UserError("Couldn't read the saved logins. Reconnect your accounts in Settings.");
                return new Secrets();
            }
        }
    }

    public void SaveSecrets(Secrets s)
    {
        if (s.Unreadable)
            throw new UserError($"Couldn't read secrets.dat in {Home} earlier, so nothing was saved (that would have erased your logins). Try again.");
        WriteAtomic(PathOf("secrets.dat"), Dpapi.Protect(JsonSerializer.SerializeToUtf8Bytes(s, Json)));
    }

    /// <summary>Tells a running tray app that something changed (the command line calls this).</summary>
    public void Signal() => WriteAtomic(PathOf(SignalFile), Encoding.UTF8.GetBytes(DateTime.UtcNow.ToString("o")));

    /// <summary>
    /// Runs a read-change-write on the files here while holding a lock shared by the tray app and the
    /// command line, so two copies saving at the same moment can't undo each other's change.
    /// </summary>
    public T Locked<T>(Func<T> work)
    {
        using var mutex = new Mutex(false, @"Local\Reminders.Files." + HomeHash);
        bool got;
        try { got = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { got = true; } // the other copy crashed while holding it
        if (!got) throw new UserError("Reminders is busy saving in another window. Try again.");
        try { return work(); }
        finally { mutex.ReleaseMutex(); }
    }

    public void Locked(Action work) => Locked(() => { work(); return 0; });

    /// <summary>Short and stable per folder, so a trial copy (REMINDERS_HOME) never shares locks with the real one.</summary>
    public string HomeHash => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
        Encoding.UTF8.GetBytes(Home.TrimEnd('\\', '/').ToLowerInvariant())), 0, 8);

    /// <summary>
    /// A missing file means "nothing saved yet". A damaged one is kept aside (name.broken-...) rather than
    /// silently replaced. A file that stays locked is an error when <paramref name="strict"/>, because the
    /// caller is about to write the list back and would otherwise wipe it.
    /// </summary>
    private T Read<T>(string name, bool strict = false) where T : new()
    {
        string path = PathOf(name);
        for (int attempt = 0; ; attempt++)
        {
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new T(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt < 5) { Thread.Sleep(50); continue; }
                if (strict) throw new UserError($"Couldn't read {name} in {Home}. Close anything that has it open and try again.");
                return new T();
            }
            try { return JsonSerializer.Deserialize<T>(text, Json) ?? new T(); }
            catch (JsonException)
            {
                try { File.Copy(path, $"{path}.broken-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true); } catch (IOException) { }
                return new T();
            }
        }
    }

    private void Write<T>(string name, T value) =>
        WriteAtomic(PathOf(name), JsonSerializer.SerializeToUtf8Bytes(value, Json));

    private static void WriteAtomic(string path, byte[] data)
    {
        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tmp, data);
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, path, overwrite: true); return; }
                catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 5) { Thread.Sleep(50); }
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }
}

/// <summary>Windows Data Protection: encrypts with a key tied to the signed-in Windows user.</summary>
internal static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    private const int NoUi = 0x1;

    public static byte[] Protect(byte[] data) => Run(data, protect: true);
    public static byte[] Unprotect(byte[] data) => Run(data, protect: false);

    private static byte[] Run(byte[] data, bool protect)
    {
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Size = data.Length, Data = pin.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref input, "Reminders", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoUi, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoUi, out output);
            if (!ok) throw new UserError("Could not read the saved logins on this Windows account.");
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { pin.Free(); }
    }
}
