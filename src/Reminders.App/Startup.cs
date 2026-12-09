using System;
using Microsoft.Win32;
using Reminders.Core;

namespace Reminders.App;

/// <summary>"Start with Windows": one value under HKCU\...\Run, pointing at this exe with --tray.</summary>
internal static class Startup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Reminders";

    public static void Apply(bool enabled, Store store)
    {
        // Trial runs with REMINDERS_HOME set never touch the real startup list.
        if (!store.IsDefaultHome || Environment.ProcessPath is not string exe) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            string command = $"\"{exe}\" --tray";
            if (enabled)
            {
                if (key.GetValue(ValueName) as string != command) key.SetValue(ValueName, command);
            }
            else if (key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException) { }
    }
}
