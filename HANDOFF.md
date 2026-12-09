# Handoff: Reminders (2026-11-17)

Read `PLAN.md` (the v2 section) first, then this.

## State
- **v2 built:** a C# .NET 8 Windows tray app plus a command line, replacing the Python web page (now in `legacy-python/`).
- **Projects:**
  - `src/Reminders.Core`: sources, storage, date parser, notifier.
  - `src/Reminders.App`: `Reminders.exe`, WPF + tray.
  - `src/Reminders.Cli`: `remind.exe`.
  - `tests/Reminders.Tests`: 142 tests against fake servers.
- **Built exes** are in `publish/` (git-ignored). Rebuild with the commands in the README.
- **Checked:**
  - `dotnet test` passes (142).
  - The windows were rendered with sample data and looked right in dark mode.
  - A real run with `REMINDERS_HOME` in a scratch folder worked: the command line added, listed and ticked off, and the tray app started and picked up a command-line change through `changed.signal`.
- **Not done:**
  - Not tried with Tim's real Apple, Google or Canvas accounts.
  - Not started for real yet, so it isn't in Windows startup yet.
  - No git repo, no licence.

## How it fits together
- **Sources:**
  - iCloud (CalDAV): read, add and tick off, plus other events read only.
  - Google Tasks: read, add and tick off.
  - Google Calendar: read only.
  - Canvas: ICS feed, read only; ticks are kept locally in `dismissed.json`.
  - This PC: `local.json`.
- **`ReminderService`** is shared by the app and the command line.
- **"Auto" target:** has a day and iCloud is connected → iCloud. No day, or day only, and Google is connected → Google Tasks. Otherwise → this PC.
- **The command line** writes `changed.signal`. The app watches it, reloads settings and refreshes.
- **Notifications** are `Notifier.Check` (pure, tested), shown as tray balloons, which Windows 11 turns into toasts. The record of what was already sent is in `state.json`.
- **Logins** are in `secrets.dat` (DPAPI, current user).
- **Startup:** the `HKCU\...\Run\Reminders` value points at the running exe with `--tray`. It is only written when `REMINDERS_HOME` is not set.

## Unproven until the real-account test
- That iCloud honours the UID text-match filter. If it errors, the code already falls back to a date window. If it silently returns everything, the UID check in the code still filters.
- That iCloud expands repeating events (`<c:expand>`). If not, repeating events are just left out of the list.
- That the iPhone alerts for both alarm types: `PT0S` for timed reminders and `PT9H` for day-only ones.

## Next steps
1. Tim starts `publish\Reminders.exe` (this puts it in Windows startup) and connects iCloud, Google and Canvas in Settings himself.
2. Test that the iPhone gets an alert for a reminder added with `remind add`.
3. Maybe: put `publish` on PATH, or copy the exes to a fixed folder. Ask first, because it's a system change.
4. Choose a licence (MIT suggested), then `git init`. Ask before creating a GitHub repo or pushing.
5. Later ideas: repeating reminders, Snooze/Done buttons on the pop-ups (would need real Windows toasts), and a global hotkey for quick add.

## Planning features (2026-11-17, v2.1.0)
- **Repeat** (`Repeat` in `Planning.cs`):
  - Kept on the item. For iCloud it's an `RRULE`; for this PC it's in `local.json`.
  - Ticking off goes through `ReminderService.SetDoneAsync`, which moves the item to `Repeats.Advance` (next date, not in the past) and returns `DoneResult.Next`.
  - Undo moves it back using the copy kept in recent-done.
  - Google Tasks can't repeat, so "Auto" skips it for repeating reminders.
- **Alert per reminder** (`Item.AlertBefore`, minutes before; `null` = at the time; `-1` = none):
  - iCloud: written as `X-REMINDERS-ALERT` plus a matching `VALARM` (so the iPhone follows it).
  - This PC: in the item.
  - Google Tasks: kept on this PC in `alerts.json`.
- **Edit and delete:**
  - New calls: `ISource.UpdateAsync` and `ISource.DeleteAsync`, plus `CanEdit`, `CanRepeat` and `StoresAlert`.
  - iCloud always re-reads the event first, refuses anything whose UID isn't `reminders-`, and writes with `If-Match`.
  - All iCloud writes, ticking off included, now rebuild the event with `Ics.BuildReminder`, which keeps the repeat and alert.
- **Pop-ups:** `Popups.cs`, the app's own windows in the bottom-right, used instead of tray balloons.
  - A reminder pop-up has Tick off, Snooze N min (Settings) and Snooze 1 hour, and stays until you act on it.
  - Summaries close after 12 seconds.
  - Snoozes are in `state.json` (`Snoozed`), and `Notifier` brings each one back once.
  - Windows toasts weren't used because they need an extra library for buttons.
- **Sound:** Settings → Sound. Any `.wav` in `C:\Windows\Media`, your own file, or none.
- **Views:** List, Week and Month in `MainWindow`. Repeats are expanded with `Repeats.Occurrences`. Clicking a reminder opens `EditWindow`; clicking a month day opens that week.
- **Command line:** `--repeat`, `--alert`, `edit`, `delete`.
- **Checked:**
  - Screenshots of every new screen.
  - A real run of the built app in a scratch folder showed the pop-up on time.
  - The command line was tried end to end.

## Audit (2026-11-17, v2.0.1)
`AUDIT-REPORT.md` (Gemini, 16 Nov) was checked against the code and fixed. Tests for it are in `AuditFixTests.cs`. Before the fixes, 18 of them failed.
- **Fixed:**
  - H1 (crashes on some errors).
  - H2: Save in Settings no longer resets the chosen calendar or list when offline.
  - H3: one shared lock for both programs. A damaged file is kept as `name.broken-...`, and a locked file gives an error instead of being wiped.
  - M1 to M7.
  - L1: no redraw while hidden.
  - L2: the command line refuses unknown options, `-h` shows help, more options are documented, and unexpected errors don't show a stack trace.
  - L3: time zones, the clock-change hour and alert offsets. Repeating `.ics` events are still not expanded.
  - L4: 20 MB response cap, and undated ticked-off items on this PC are pruned.
  - N3, N4.
- **Wrong in the report:**
  - `App.Quit` can't hit "collection modified", because WPF's `Application.Windows` returns a copy.
  - `Escape` in an open dropdown is handled by the ComboBox first.
- **Left alone:**
  - L5 (cosmetic).
  - Growth of `dismissed.json` (tiny).
  - RRULE expansion for Canvas.
  - N1 and N2 (need Tim).
- 20 `remind add` processes run at once in a scratch folder all saved.

## Rules from Tim
- Ask before installing anything.
- No renames or big decisions without his yes.
- Keep replies short. He never reads the code.
