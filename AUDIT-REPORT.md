# Audit Report: `reminders`

- **Auditor:** Antigravity (Gemini 4 Hydrogen)
- **Date:** Monday 16 November 2026
- **Scope:** Full read-only audit of `C:\Users\Tim\Documents\Coding\App Development\reminders` (no git repository initialized yet):
  - Docs & build files: `README.md`, `PLAN.md`, `HANDOFF.md`, `Reminders.sln`, `.gitignore`, `tools/make-icon.ps1`
  - Core library (`src/Reminders.Core/*`): `Reminders.Core.csproj`, `Models.cs`, `Store.cs`, `Http.cs`, `Ics.cs`, `WhenParser.cs`, `Notifier.cs`, `ReminderService.cs`, `Sources/Source.cs`, `Sources/ICloudSource.cs`, `Sources/Google.cs`, `Sources/CanvasSource.cs`
  - Desktop tray app (`src/Reminders.App/*`): `Reminders.App.csproj`, `app.manifest`, `App.xaml`, `App.xaml.cs`, `Engine.cs`, `MainWindow.xaml`, `MainWindow.xaml.cs`, `SettingsWindow.xaml`, `SettingsWindow.xaml.cs`, `Startup.cs`, `TrayIcon.cs`
  - CLI (`src/Reminders.Cli/*`): `Reminders.Cli.csproj`, `Program.cs`
  - Tests (`tests/Reminders.Tests/*`): `Reminders.Tests.csproj`, `Fakes.cs`, `IcsTests.cs`, `WhenParserTests.cs`, `SourceTests.cs`, `ServiceTests.cs`, `ScreenshotTests.cs`
  - Superseded v0.1 web app (`legacy-python/*`): `pyproject.toml`, `reminders/__init__.py`, `reminders/__main__.py`, `reminders/config.py`, `reminders/net.py`, `reminders/icloud.py`, `reminders/google.py`, `reminders/server.py`, `reminders/static/index.html`, `tests/test_all.py`
- **Method:** Static inspection of all source, configuration, test, and legacy web files, plus runtime probes against `publish/remind.exe` and attempted `dotnet build` / `dotnet test` / `dotnet vstest` / `python` execution inside the sandbox. No application source files were modified.

---

## Summary

`reminders` (v2.0.0) replaces the v0.1 Python local web server (`legacy-python/`) with a .NET 8 WPF + WinForms system-tray app (`Reminders.exe`, `414,245` bytes) and companion CLI (`remind.exe`, `352,787` bytes) backed by a shared core library (`Reminders.Core`).

### Web-to-App Migration Assessment
Moving from the local web app to a native desktop + CLI architecture produced clear security and capability wins:
- **Removed browser/local-server attack surface:** Eliminated the `127.0.0.1` HTTP server, HTML/JS UI, and `POST` CSRF/DNS-rebinding surface.
- **Encrypted secrets at rest:** Replaced plaintext `~/.reminders/config.json` with Windows DPAPI (`CryptProtectData` with `CRYPTPROTECT_UI_FORBIDDEN`) in `%APPDATA%\Reminders\secrets.dat`, separated from non-secret `settings.json`.
- **Fixed redirect credential-leak risk:** `Http.SendAsync` disables `AllowAutoRedirect` and validates `allowed(url)` on every hop before sending iCloud Basic auth or Google Bearer tokens (in `legacy-python/reminders/net.py`, `urllib.request.urlopen` auto-followed redirects before `_dav`'s host check ran).
- **Major feature expansion:** Added Google Calendar (read-only), Canvas `.ics` feeds, "This PC" local fallback (`local.json`), natural-language date parsing (`WhenParser`), desktop notification engine (`Notifier`), Windows Startup registration, `remind.exe` CLI with `--json`, and `changed.signal` IPC.

The most important risks in the current app are crash/data-loss edge cases, date/notification logic bugs, and multi-process concurrency gaps:
1. **Unhandled `Exception` in `async void` UI handlers (`OnUndo`, `OnConnectICloud`, `OnCheckCanvas`) and `App.Quit()` `Windows` enumeration mutation** can crash the tray app.
2. **Saving Settings while offline or un-synced silently wipes `ICloudCalendarUrl` and `GoogleTasksListId`** back to `null`.
3. **Cross-process & same-process file races** between `Reminders.exe` and `remind.exe` on `local.json`, `recent-done.json`, `dismissed.json`, and `secrets.dat`, compounded by `Store.Read<T>` silently returning `new T()` on read/parse errors (which can wipe `local.json` on the next write).
4. **Confirmed `WhenParser` bugs:** `"next mon 9:30am"` on a Monday morning resolves to **today** instead of next Monday, and trailing `"a.m."` / `"p.m."` fails due to `.TrimEnd('.')` (both reproduced on `publish\remind.exe`).
5. **Notification & sync gaps:** `Notifier` prunes `Sent` keys after 3 days while allowing Canvas deadline warnings up to 7 days ahead; Google Calendar ignores `nextPageToken` pagination; `ICloudSource` treats all `VEVENT` calendars as writable; and real Apple/Google/Canvas accounts remain untested.

---

## Finding Counts

| Severity | Count |
|---|---:|
| Critical | 0 |
| High | 3 |
| Medium | 7 |
| Low | 5 |
| Note | 4 |

---

## Runtime & Build Check Results (Sandbox)

| Check | Outcome | Notes |
|---|---|---|
| `dotnet test reminders\Reminders.sln --no-restore` | Exit `1` | Sandbox blocks writes to `bin/`/`obj/` (`MSB3191: Access to the path ... is denied`, observed via `dotnet build`). |
| `dotnet test reminders\Reminders.sln --no-build --verbosity normal` | Exit `1` | Build/VSTest target failed under sandbox filesystem restrictions (`0 Error(s)` printed). |
| `dotnet vstest ...\Reminders.Tests.dll` | Timed out / cancelled | Hung connecting to `testhost.exe` (sandbox blocks local VSTest IPC/sockets). |
| `python -m unittest discover ...` | Exit `1` | Sandbox denied access to `python.exe`. |
| `reminders\publish\remind.exe version` | Exit `0` | Printed `remind 2.0.0`. |
| `reminders\publish\remind.exe when "next mon 9:30am"` | Exit `0` | At `2026-11-16 04:01` (Monday), printed `Today, 9:30am  =  2026-11-16 09:30` (reproduced `[M1]`). |
| `reminders\publish\remind.exe when "at 5 p.m."` | Exit `1` | Printed `Error: Couldn't understand "at 5 p.m."...` (reproduced `[M1]`). |
| `reminders\publish\remind.exe when "29 feb"` | Exit `1` | Printed `Error: That date doesn't exist...`. |

*Because the sandbox blocks MSBuild outputs and VSTest `testhost` IPC, the 84 xUnit tests could not be executed in this environment; all code findings below come from direct source inspection and `remind.exe` CLI probes.*

---

## Findings

### High

#### [H1] Unhandled `Exception` in `async void` handlers (`OnUndo`, `OnConnectICloud`, `OnCheckCanvas`) and `App.Quit()` `Windows` collection mutation can crash the tray process
- **Category:** Reliability / Lifecycle
- **Confidence:** High
- **Location:** `src/Reminders.App/MainWindow.xaml.cs:349-356`, `src/Reminders.App/SettingsWindow.xaml.cs:122-148, 199-221`, `src/Reminders.App/App.xaml.cs:73-81`
- **Evidence:**
  - `MainWindow.OnUndo` (`MainWindow.xaml.cs:349-356`) is `async void` and only catches `UserError` (`catch (UserError err)`), unlike `OnAdd` and `OnTick` which also catch `Exception`.
  - `SettingsWindow.OnConnectICloud` (`122-148`) and `SettingsWindow.OnCheckCanvas` (`199-221`) are `async void` and only catch `UserError` (unlike `OnConnectGoogle`, which catches `Exception`).
  - `App.Quit()` (`App.xaml.cs:76`) executes `foreach (Window w in Windows) if (w is not Reminders.App.MainWindow) w.Close();`. Closing a window removes it from `Application.Windows` while the `foreach` enumerator is active.
- **Impact:** Any unexpected exception (`IOException`, `UriFormatException`, `JsonException`, etc.) in `OnUndo`, `OnConnectICloud`, or `OnCheckCanvas` escapes `async void` onto the WPF dispatcher and terminates the app. Quitting from the tray or Windows sign-out (`SessionEnding`) while `SettingsWindow` is open throws `InvalidOperationException` ("Collection was modified") and aborts clean shutdown/tray disposal.
- **Remediation:** Add `catch (Exception)` handlers in `OnUndo`, `OnConnectICloud`, and `OnCheckCanvas` (showing a friendly message and restoring button state in `finally`). In `App.Quit()`, iterate `Windows.OfType<Window>().Where(w => w is not Reminders.App.MainWindow).ToList()`.
- **Verify:** Trigger a non-`UserError` failure during Undo / iCloud connect / Canvas check, and click Tray → Quit Reminders while Settings is open.

#### [H2] Saving Settings while offline or before first sync silently clears saved `ICloudCalendarUrl` and `GoogleTasksListId`
- **Category:** Correctness / Data Loss
- **Confidence:** High
- **Location:** `src/Reminders.App/SettingsWindow.xaml.cs:63-64, 70-91, 265, 268`
- **Evidence:** `SettingsWindow.Load()` populates `ICloudCalendar` and `GoogleList` solely from `_engine.Snapshot.Lists`. If a source failed to sync (offline, transient HTTP error) or Settings is opened before the initial `RefreshAsync` completes, `Snapshot.Lists` has no entries for that source, so `Select(...)` falls back to index `0` (`Tag = null`). Clicking `Save settings` (`OnSave`) then sets `s.ICloudCalendarUrl = (ICloudCalendar.SelectedItem as ComboBoxItem)?.Tag as string;` (`line 265`) and `s.GoogleTasksListId = ...` (`line 268`).
- **Impact:** Changing any unrelated setting (e.g., morning summary time) while offline permanently resets the user's chosen iCloud calendar and Google Tasks list back to automatic/default.
- **Remediation:** Preserve the existing `ICloudCalendarUrl` / `GoogleTasksListId` when the combo box contains no fetched lists for that source (or insert a placeholder entry for the saved ID), and only overwrite when lists were loaded or the user explicitly chose `"Automatic"` / `"My default list"`.
- **Verify:** Set a non-default iCloud calendar, simulate an offline refresh failure, open Settings, click Save, and inspect `settings.json`.

#### [H3] Cross-process and same-process races on `%APPDATA%\Reminders` files plus `Store.Read<T>` silent data wipe
- **Category:** Reliability / Concurrency / Data Integrity
- **Confidence:** High
- **Location:** `src/Reminders.Core/Store.cs:124-142`, `src/Reminders.Core/Sources/CanvasSource.cs:71, 87-106`, `src/Reminders.Core/Sources/Google.cs:184-190`, `src/Reminders.Core/ReminderService.cs:127-141`
- **Evidence:**
  - `Store.WriteAtomic` (`Store.cs:135`) names the temp file `$"{path}.{Environment.ProcessId}.tmp"`. Two threads/tasks inside `Reminders.exe` writing the same file concurrently share the exact same `.tmp` path, and if `File.Move` fails after 5 retries, the `.tmp` file is left behind.
  - `LocalSource` (`CanvasSource.cs:71`) guards `local.json` with an in-process `lock (Gate)` only. `Reminders.exe` and `remind.exe` perform unsynchronized read-modify-write cycles on `local.json`, `recent-done.json`, `dismissed.json`, and `secrets.dat`.
  - When `remind.exe` refreshes an expired Google OAuth token (`Google.AccessTokenAsync`, `Google.cs:184-190`), it writes `secrets.dat` without calling `Store.Signal()`, so `Reminders.exe` keeps stale `Secrets` in memory and can overwrite `secrets.dat` later.
  - `Store.Read<T>` (`Store.cs:127`) catches `IOException`, `JsonException`, and `UnauthorizedAccessException` and silently returns `new T()`. If `local.json` fails to read transiently during `LocalSource.AddAsync` or `SetDoneAsync`, `SaveLocal` writes `[made]` over the existing file, erasing all prior local reminders.
- **Impact:** Concurrent CLI and tray-app operations can lose reminders, undo history, dismissed Canvas items, or refreshed tokens; transient file read/lock failures on `local.json` silently wipe local tasks.
- **Remediation:** Use a unique temp filename (`Guid.NewGuid()`) in `WriteAtomic` with `try/finally` cleanup; serialize read-modify-write operations across processes with a named Windows `Mutex` (scoped per `Store.Home` hash); signal or reload `Secrets` when `secrets.dat` updates; and avoid silently overwriting `local.json` on read error (or keep a `.bak`).
- **Verify:** Run parallel `remind add` calls against `LocalSource` while `Reminders.exe` is running, and test `Read<T>` behavior on a locked/corrupt `local.json`.

---

### Medium

#### [M1] `WhenParser` resolves `"next <weekday> <time>"` to today instead of next week, and `.TrimEnd('.')` breaks `"a.m."` / `"p.m."` at end of input
- **Category:** Correctness
- **Confidence:** High (reproduced with `publish/remind.exe`)
- **Location:** `src/Reminders.Core/WhenParser.cs:61, 136-140, 168-172, 247`
- **Evidence:**
  - `TryWeekday` (`168-172`) strips `"next "` without indicating to the caller that `"next"` was present. On `138-139`, `todayOk = time is TimeSpan tt && today + tt > now`, so on Monday at `04:01`, `WhenParser.Parse("next mon 9:30am", now)` returns **Monday 16 Nov 09:30 (Today)** instead of Monday 23 Nov 09:30 (`WhenParserTests.cs:26` only passed because `Now` was `10:00` and `"next mon 8am"` had already passed).
  - Line `61` runs `.TrimEnd('.')` before `Clock()` (`line 85`), turning `"at 5 p.m."` into `"at 5 p.m"` so the `a\.m\.|p\.m\.` branch of `Clock()` (`line 247`) fails to match.
- **Impact:** Reminders scheduled with `"next <today's weekday> <future time>"` fire a week early; inputs ending in `"a.m."` or `"p.m."` are rejected.
- **Remediation:** Have `TryWeekday` output `bool hasNext` and pass `allowToday: !hasNext && todayOk && today.DayOfWeek == dow`. Only trim a trailing `.` when it is not part of `a.m.`/`p.m.` (or accept `a\.m\.?` / `p\.m\.?` in `Clock()`).
- **Verify:** Unit-test `Parse("next mon 9:30am", monday_04_00)` -> `+7 days`, and `Parse("at 5 p.m.", now)` / `Parse("10:00 a.m.", now)`.

#### [M2] `Notifier` prunes `Sent` keys after 3 days while `DeadlineHoursBefore` allows 7 days, and double-counts overdue items due today in Morning Summary
- **Category:** Correctness / Notifications
- **Confidence:** High
- **Location:** `src/Reminders.Core/Notifier.cs:31-32, 62, 84-85`, `src/Reminders.App/SettingsWindow.xaml.cs:252`
- **Evidence:**
  - `SettingsWindow` permits `DeadlineHoursBefore` from `1` to `168` hours (7 days). `Notifier.Check` records `soon|{item.Key}|{when.Ticks}` in `st.Sent`, then removes any `st.Sent` entry older than `TimeSpan.FromDays(3)` (`line 84`).
  - Morning summary (`lines 31-32`) builds `today` with `i.When?.Date == now.Date` without excluding already-overdue completable items (`i.CanComplete && i.IsOverdue(now)`), while `overdue` counts them too (unlike `Engine.cs:184`, which excludes overdue items from `today`).
- **Impact:** Canvas deadline warnings set >72 hours ahead fire twice (or three times at 144–168 hours). Reminders due earlier the same morning (e.g., 7am before an 8am summary) are counted in both `today` and `Overdue` in the morning summary.
- **Remediation:** Retain `Sent` entries at least `Math.Max(3, DeadlineHoursBefore / 24 + 1)` days (or key retention by item due window), and exclude overdue completable items from `today` in the morning summary (or clarify wording).
- **Verify:** Add `NotifierTests` for `DeadlineHoursBefore = 120` over 4 days and a 7am reminder checked at 8am summary time.

#### [M3] `GoogleCalendarSource` ignores `nextPageToken` pagination and fails all calendars on one error; `Google.Api` does not recover from revoked `401` tokens
- **Category:** Correctness / Reliability
- **Confidence:** High
- **Location:** `src/Reminders.Core/Sources/Google.cs:172, 182, 196-215, 286, 310, 323-325`
- **Evidence:**
  - `GoogleCalendarSource.FetchAsync` requests `calendarList` (`line 310`) and each calendar's `events` (`lines 323-325`) once with `maxResults=250` and never loops on `nextPageToken` (unlike `GoogleTasksSource`, which paginates both). `Task.WhenAll` (`line 320`) propagates an error from any single calendar and aborts the entire Google Calendar fetch.
  - `Google.Api` (`196-215`) uses the cached `GoogleAccessToken` until `GoogleExpiresUtc` without clearing it or retrying once via `GoogleRefreshToken` if Google returns HTTP `401`.
  - `StoreAccess` (`line 172`) calls `token["expires_in"]?.GetValue<int>()`, which throws `InvalidOperationException` if `expires_in` is non-integer.
  - `GoogleTasksSource.AddAsync` (`line 286`) hardcodes `ListName = "Google Tasks"` on the returned `Item` instead of the target list name.
- **Impact:** Busy calendars (>250 event instances in up to 90 days) or accounts with >250 calendars silently drop events; one broken subscribed calendar hides all Google Calendar events; a revoked access token breaks Google sync for up to an hour.
- **Remediation:** Paginate `calendarList` and `events` with `nextPageToken`, isolate per-calendar fetch errors, invalidate `GoogleAccessToken` and retry once on HTTP `401`, and parse `expires_in` defensively.
- **Verify:** Test pagination with `nextPageToken` and `401` token refresh retry against `FakeHttp`.

#### [M4] `ICloudSource` treats all `VEVENT` calendars as writable, ignores `STATUS:CANCELLED` on reminders, and drops ongoing multi-day events
- **Category:** Correctness / Compatibility
- **Confidence:** High
- **Location:** `src/Reminders.Core/Sources/ICloudSource.cs:113-119, 151, 157, 178`
- **Evidence:**
  - `CalendarsAsync` (`line 118`) adds every collection supporting `VEVENT` with `Writable = true`, without checking DAV `current-user-privilege-set` or `resourcetype` (`C:calendar`). Subscribed/read-only calendars (e.g., Holidays, Birthdays, read-only shares) appear as writable targets in `MainWindow`/`SettingsWindow` and can be selected by `PickDefault`. Moreover, `ReadReminders` (`line 151`) throws if any single calendar's `REPORT` returns `>= 400`, failing all of `ICloudSource.FetchAsync`.
  - `ReadReminders` (`line 157`) does not check `ev.Cancelled` (unlike `ReadEvents`).
  - `ReadEvents` (`line 178`) skips events where `start < from`, dropping multi-day events that started yesterday and continue today.
- **Impact:** Users can pick a read-only iCloud calendar as a reminder target (failing on add) or have all iCloud sync fail if one special/subscribed calendar rejects `REPORT`; ongoing multi-day events disappear on day 2.
- **Remediation:** Check `resourcetype` (`C:calendar`) and `current-user-privilege-set` (`write` / `write-content`) for `Writable`; isolate `REPORT` errors on non-writable calendars; skip `ev.Cancelled` in `ReadReminders`; and check `end > from` (or keep overlapping events returned by `time-range`) for multi-day events.
- **Verify:** Mock a read-only subscribed calendar and a 3-day event starting yesterday in `ICloudTests`.

#### [M5] `SettingsWindow` async connect/check operations cannot be cancelled on window close, leaving OAuth `TcpListener` open up to 5 minutes
- **Category:** Lifecycle / Resource Hygiene
- **Confidence:** High
- **Location:** `src/Reminders.App/SettingsWindow.xaml.cs:133, 175, 209`, `src/Reminders.Core/Sources/Google.cs:42-105`
- **Evidence:** `OnConnectICloud`, `OnConnectGoogle`, and `OnCheckCanvas` all pass `CancellationToken.None`. `SettingsWindow` has no `Closed` cancellation token.
- **Impact:** Closing `SettingsWindow` during Google sign-in leaves the loopback `TcpListener` bound for up to 5 minutes (`Google.cs:66`), permits opening Settings again and starting a second concurrent listener, and allows the continuation to touch closed window controls (`FillGoogleLists`, `Activate()`).
- **Remediation:** Create a `CancellationTokenSource` owned by `SettingsWindow`, cancel and dispose it in `OnClosed`, pass its token to async calls, and bail out cleanly on `OperationCanceledException`.
- **Verify:** Click "Connect Google", close Settings immediately, and verify the loopback port closes promptly and no exception occurs.

#### [M6] Single-instance mutex ignores `REMINDERS_HOME`, blocking documented trial runs while the tray app is active
- **Category:** Correctness / Usability
- **Confidence:** High
- **Location:** `src/Reminders.App/App.xaml.cs:14, 27-34`, `src/Reminders.Core/Store.cs:81-90`, `README.md:59`
- **Evidence:** `README.md:59` documents setting `REMINDERS_HOME` for a trial run while `Store.IsDefaultHome` skips startup registration. However, `App.xaml.cs:14` hardcodes `InstanceName = "Reminders.TimWJT.SingleInstance"` without incorporating `REMINDERS_HOME`.
- **Impact:** Launching `Reminders.exe` with `REMINDERS_HOME` set while the normal tray app is running signals the existing instance and exits immediately instead of running an isolated trial instance.
- **Remediation:** Derive the mutex/event suffix from a short hash of the resolved `Store.Home` path when `REMINDERS_HOME` is set.
- **Verify:** Launch the normal app, then launch a second copy with `REMINDERS_HOME` set to a temp directory and verify both run independently.

#### [M7] `Engine` runs `Check()` on stale `State.Cache` before first sync, leaves `_signalDebounce` running on `Dispose`, and has `_ignoreSignalsUntil` / rollback races
- **Category:** Concurrency / Reliability
- **Confidence:** High
- **Location:** `src/Reminders.App/Engine.cs:42, 79, 138, 152-165, 211-221`
- **Evidence:**
  - `Start()` calls `Check()` (`line 79`) on `State.Cache` before the initial `RefreshAsync()` (`line 80`) finishes.
  - `AddAsync` sets `_ignoreSignalsUntil = DateTime.Now.AddSeconds(3)` (`line 138`) *before* `await Service.AddAsync(...)` (which runs HTTP requests and calls `Store.Signal()` at the end). If the network call takes >3s, the app's own signal triggers a duplicate reload + refresh; if `remind.exe` signals during those 3s, it is ignored.
  - `SetDoneAsync` (`152-165`) saves `var before = Snapshot` and assigns `Snapshot = before` on exception, which can overwrite newer items fetched by a concurrent `RefreshAsync`.
  - `Dispose()` (`211-221`) stops `_refreshTimer`, `_tickTimer`, and `_noteTimer`, but does not stop `_signalDebounce`.
- **Impact:** Items completed on iPhone/web while the PC was off can trigger stale overdue/due popups on startup; slow network adds trigger redundant refreshes; failed `SetDoneAsync` can revert newer refresh data.
- **Remediation:** Defer the initial `Check()` until the first `RefreshAsync()` completes (or mark cache-only checks appropriately); stop `_signalDebounce` in `Dispose()`; use a signal nonce/token instead of a 3s wall-clock window; and apply targeted item rollback instead of overwriting `Snapshot` with `before`.

---

### Low

#### [L1] `MainWindow` re-renders every minute while hidden in the tray, and `Escape` hides the window unconditionally
- **Category:** Efficiency / UX
- **Confidence:** High
- **Location:** `src/Reminders.App/MainWindow.xaml.cs:58-62, 107-111`
- **Evidence:** `_clock` ticks every minute and calls `Render()`, rebuilding `Rows.ItemsSource` even when `IsVisible == false` (`--tray` background state). `OnKeyDown` calls `Hide()` on `Key.Escape` regardless of whether `TargetBox.IsDropDownOpen` or a text field is active, and bypasses `OnClosing`'s `_toldAboutTray` balloon.
- **Remediation:** Skip `Render()` when `!IsVisible` and re-render on `IsVisibleChanged` / `ShowFromTray()`; ignore `Escape` when `TargetBox.IsDropDownOpen`.

#### [L2] CLI `Args.Parse` turns unknown `--options` or `add -h` into title words, leaves flags undocumented, and leaks stack traces on non-`UserError` exceptions
- **Category:** CLI / UX
- **Confidence:** High
- **Location:** `src/Reminders.Cli/Program.cs:34-46, 57-83, 88, 132, 195-197`
- **Evidence:** Unknown `--options` (e.g., a typo like `--nots "abc"`) are stored in `Flags` and their value (`"abc"`) is concatenated into `Words` as part of the reminder title. `remind add -h` treats `-h` as the title rather than help (`a.Command` is `"add"`). `--no-date`, `--all`, and `--reminders` work in code but are omitted from `Help` and `README.md`. `Program.Main` only catches `UserError`.
- **Remediation:** Reject unknown `--*` options with a clear error, check `-h`/`/?` across `argv`, document `--no-date`/`--all`/`--reminders`, and catch unexpected `Exception` in `Main` cleanly.

#### [L3] `Ics.cs` edge cases: 3-part prefixed TZIDs, invalid DST gap times, `Trigger` zero-hour/minute formatting, and unexpanded `RRULE`
- **Category:** Correctness / Standards Compliance
- **Confidence:** High
- **Location:** `src/Reminders.Core/Ics.cs:133-165`, `src/Reminders.Core/Sources/CanvasSource.cs:35-46`
- **Evidence:**
  - `FindZone` (`133-148`) only tries the full string, last segment, and last 2 `/`-separated segments, failing on 3-segment prefixed TZIDs such as `/mozilla.org/.../America/Argentina/Buenos_Aires`.
  - `ToUtc` (`152-153`) calls `TimeZoneInfo.ConvertTimeToUtc` on `DateTimeKind.Unspecified` without handling `TimeZoneInfo.Local.IsInvalidTime(local)`, which throws `ArgumentException` for local times in a DST spring-forward gap.
  - `Trigger` (`158-165`) emits `"PT"` if `0 < after < 1 minute` and drops `after.Days` if `>= 24h` (guarded today by Settings validation, but fragile in a public method).
  - Neither `CanvasSource` nor the `ICloudSource` date-range fallback expands `RRULE` recurrences, so recurring `.ics` events are omitted once `DTSTART` falls outside the lookback window.

#### [L4] Unbounded HTTP response reads and monotonically growing local JSON files (`dismissed.json`, undated completed `local.json` items)
- **Category:** Efficiency / Resource Hygiene
- **Confidence:** High
- **Location:** `src/Reminders.Core/Sources/ICloudSource.cs:55`, `src/Reminders.Core/Sources/Google.cs:156, 206`, `src/Reminders.Core/Sources/CanvasSource.cs:28, 104`, `src/Reminders.Core/ReminderService.cs:129-131`
- **Evidence:** All HTTP responses are read with `ReadAsStringAsync(ct)` without a size cap. `dismissed.json` grows unboundedly as Canvas items are ticked off. `LocalSource.SetDoneAsync` (`CanvasSource.cs:104`) only prunes `Done` items with `When is DateTime w`, leaving completed undated local items in `local.json` indefinitely.
- **Remediation:** Enforce a reasonable response size cap (e.g., 10–20 MB for `.ics` feeds) and prune old undated completed items (e.g., via `Created` or max count) and stale `dismissed.json` keys.

#### [L5] Packaging & UI polish: unused duplicate `app.ico` WPF resource, missing keyboard focus rings on custom controls, dead `LastNoteKey`, no edit/delete/full-notes view
- **Category:** Build & Packaging / Accessibility / UX
- **Confidence:** High
- **Location:** `src/Reminders.App/Reminders.App.csproj:29`, `src/Reminders.App/App.xaml:83-134, 219-259`, `src/Reminders.App/TrayIcon.cs:23`, `src/Reminders.App/MainWindow.xaml:38`
- **Evidence:**
  - `Reminders.App.csproj:29` embeds `<Resource Include="..\..\assets\app.ico" Link="app.ico" />` in addition to `<ApplicationIcon>`, yet `app.ico` is never referenced via WPF resource URI (`MainWindow` has no `Icon`, and `TrayIcon` draws via GDI+).
  - Custom `TickBox`, `Chip`, and `ComboBox` templates in `App.xaml` define hover/checked triggers without `IsKeyboardFocused` visual feedback (unlike `Field` and `BigButton`).
  - `TrayIcon.LastNoteKey` (`TrayIcon.cs:23, 57`) is written on `Notify` and never read.
  - `MainWindow.xaml:38` clips `Notes` at `MaxHeight="36"` with no tooltip or detail popup, and neither the GUI nor CLI supports editing or deleting reminders.

---

### Notes

#### [N1] Real-account integration and iPhone alert behavior remain unproven
- **Location:** `README.md:5`, `HANDOFF.md:18, 36-39`
- **Detail:** All 84 automated tests run against `FakeHttp`. Real-world Apple CalDAV (`UID` `text-match` filter, `<c:expand>` on recurring events, iOS notification firing for `VALARM` `PT0S` and `PT9H`), real Google OAuth + Tasks/Calendar pagination, and real Canvas `.ics` feeds have not yet been verified.

#### [N2] Legacy web app (`legacy-python/`) cleanup, v0.1 plaintext credential migration, and repo metadata
- **Location:** `legacy-python/`, `.gitignore:9-14`, `PLAN.md:30-69`, `README.md:77-80`
- **Detail:** `legacy-python/` is intentionally retained for reference (`README.md:77`). If v0.1 was ever run on the machine, its plaintext `~/.reminders/config.json` (containing Apple app-specific passwords and Google OAuth tokens) is not imported or cleaned up by v2. Additionally, `LICENSE` is not chosen yet and no git repository or CI workflow exists.

#### [N3] `ReminderService.ResolveTargetAsync` queries iCloud and Google sequentially when resolving a list name
- **Location:** `src/Reminders.Core/ReminderService.cs:87-96`
- **Detail:** When `--to <listName>` is used, `ResolveTargetAsync` awaits `ICloudSource.CalendarsAsync` before `GoogleTasksSource.ListsAsync`. If iCloud is offline, `--to "My Tasks"` fails instead of still checking Google Tasks.

#### [N4] `WhenParser.TryCalendarDate` rejects `"29 feb"` before checking next-year rollover
- **Location:** `src/Reminders.Core/WhenParser.cs:207-218`
- **Detail:** `DaysInMonth(year, month)` is validated before advancing `year + 1` when `date < today`. In December of a year preceding a leap year (e.g., Dec 2027), `"29 feb"` is rejected even though 29 Feb 2028 is two months away.
