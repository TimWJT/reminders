# Audit Report: `reminders` (v2.1.0)

- **Auditor:** Antigravity (Gemini 4 Hydrogen)
- **Date:** Tuesday 17 November 2026
- **Scope:** Full audit of `C:\Users\Tim\Documents\Coding\App Development\reminders` following the v2.0.1 audit fixes (`AuditFixTests.cs`) and v2.1.0 planning/UI feature additions (`Planning.cs`, `EditWindow`, `Popups.cs`, Week/Month views, CLI `edit`/`delete`/`--repeat`/`--alert`):
  - Docs & solution: `README.md`, `PLAN.md`, `HANDOFF.md`, `AUDIT-REPORT.md`, `Reminders.sln`, `.gitignore`, `tools/make-icon.ps1`
  - Core library (`src/Reminders.Core/*`): `Reminders.Core.csproj`, `Models.cs`, `Store.cs`, `Http.cs`, `Ics.cs`, `Planning.cs`, `WhenParser.cs`, `Notifier.cs`, `ReminderService.cs`, `Sources/Source.cs`, `Sources/ICloudSource.cs`, `Sources/Google.cs`, `Sources/CanvasSource.cs`
  - Desktop tray app (`src/Reminders.App/*`): `Reminders.App.csproj`, `app.manifest`, `App.xaml`, `App.xaml.cs`, `Engine.cs`, `MainWindow.xaml`, `MainWindow.xaml.cs`, `EditWindow.xaml`, `EditWindow.xaml.cs`, `SettingsWindow.xaml`, `SettingsWindow.xaml.cs`, `Popups.cs`, `Startup.cs`, `TrayIcon.cs`
  - CLI (`src/Reminders.Cli/*`): `Reminders.Cli.csproj`, `Program.cs`
  - Tests (`tests/Reminders.Tests/*`): `Reminders.Tests.csproj`, `Fakes.cs`, `IcsTests.cs`, `WhenParserTests.cs`, `SourceTests.cs`, `ServiceTests.cs`, `PlanningTests.cs`, `AuditFixTests.cs`, `ScreenshotTests.cs`
- **Method:** Direct static inspection of all v2.1.0 source, XAML, project, and test files, plus end-to-end runtime probes against `publish/remind.exe` (`2.1.0`) using an isolated scratch `REMINDERS_HOME` directory and attempted `dotnet test` execution in the sandbox. No application source files were modified.

---

## Summary

### Progress Since v2.0.0 (`AUDIT-REPORT.md`)
All high- and medium-severity findings from the 16 Nov 2026 audit (`[H1]`–`[H3]`, `[M1]`–`[M7]`, plus `[L1]`–`[L4]`, `[N3]`, `[N4]`) have been addressed and covered by `AuditFixTests.cs`:
- Cross-process file safety was fixed with a per-home named `Mutex` (`Store.Locked`), unique `.tmp` filenames, `.broken-*` backups for corrupt JSON, and `strict: true` reads on mutable lists.
- `SettingsWindow` now preserves saved `ICloudCalendarUrl` / `GoogleTasksListId` when offline (`KeepSaved`), cancels in-flight OAuth/CalDAV/Canvas checks on window close (`_closing`), and guards `async void` handlers.
- `WhenParser` (`next <weekday>`, dotted `a.m.`/`p.m.`, `"29 feb"` rollover), `Notifier` (`Sent` retention vs `DeadlineHoursBefore`, morning summary double-counting), `GoogleCalendarSource` (pagination, `401` retry, per-calendar fault isolation), `ICloudSource` (`current-user-privilege-set`, `STATUS:CANCELLED`, ongoing multi-day events), and `App.xaml.cs` (`REMINDERS_HOME`-scoped single-instance mutex) are fixed.

### v2.1.0 Assessment & Key New Risks
The v2.1.0 release adds substantial capability—repeating reminders, per-reminder alerts, edit/delete with undo, custom corner pop-ups (`Popups.cs`), custom notification sounds, and Week/Month calendar views—with clean overall architecture and strong safety boundaries (e.g., `Ics.UidPrefix` ownership checks, `If-Match` ETags, DPAPI secrets, HTTPS/redirect allowlists).

The most important remaining issues in v2.1.0 are:
1. **In-flight `Engine.RefreshAsync()` overwrites concurrent `SetDoneAsync`, `UpdateAsync`, and `DeleteAsync` mutations** (`Engine.cs`), causing ticked-off, edited, or deleted items to snap back to stale state for up to 5 minutes.
2. **Monthly/yearly repeat day-of-month drift (`Repeats.Next`)** permanently shifts reminders on the 29th/30th/31st (e.g., Jan 31 → Nov 28, **reproduced via `publish\remind.exe`**), and `Repeats.Occurrences` stops after 1,000 steps.
3. **Simultaneous pop-up overflow drops notifications permanently** (`Engine.Check` marks all notes as sent in `State.Sent` even though only `TakeLast(Popups.MaxOpen)` = 4 are shown), and snoozes on repeating items can still fire after CLI tick-off.
4. **Live `SourceContext` mutation during `SettingsWindow` account checks** can persist unverified `ICloudAppleId` or trigger background syncs with unverified credentials if `Save settings` or a refresh timer fires mid-connect.
5. **Cross-timezone DST shift on repeating iCloud reminders** (`DTSTART` written in UTC instead of local `TZID`), plus `LoadSecrets()` missing retry/`UnauthorizedAccessException` handling and `Engine.SaveState()` only catching `IOException`.

---

## Finding Counts

| Severity | Count |
|---|---:|
| Critical | 0 |
| High | 1 |
| Medium | 6 |
| Low | 7 |
| Note | 3 |

---

## Runtime & Build Check Results (Sandbox)

| Check | Outcome | Notes |
|---|---|---|
| `dotnet test "App Development\reminders\Reminders.sln" --no-restore` | Exit `1` | Sandbox blocks MSBuild/VSTest (`VSTest target(s) -- FAILED`, 0 errors printed). |
| `dotnet test "App Development\reminders\Reminders.sln" --no-build --verbosity normal` | Exit `1` | Same sandbox VSTest failure (`0 Warning(s)`, `0 Error(s)`). |
| `publish\remind.exe version` | Exit `0` | Printed `remind 2.1.0`. |
| `publish\remind.exe status` (scratch `REMINDERS_HOME`) | Exit `0` | Reported unconfigured sources and scratch settings folder. |
| `publish\remind.exe when "next mon 9:30am"` | Exit `0` | Printed `Mon 23 Nov, 9:30am  =  2026-11-23 09:30` (previous `[M1]` confirmed fixed). |
| `publish\remind.exe when "at 5 p.m."` | Exit `0` | Printed `Today, 5pm  =  2026-11-17 17:00` (previous `[M1]` confirmed fixed). |
| `publish\remind.exe when "29 feb"` | Exit `0` | Printed `Tue 29 Feb 2028 (all day)  =  2028-02-29` (previous `[N4]` confirmed fixed). |
| `publish\remind.exe add "Test bins" --at "2026-01-31 09:00" --repeat monthly --alert 30m` then `done` | Exit `0` | Printed `Ticked off "Test bins". Next: Sat 28 Nov, 9am (This PC).` (**reproduced `[M1]`**). |

*Because the sandbox blocks VSTest execution, the xUnit suite (`Reminders.Tests`) could not be run in this environment; findings below come from direct inspection of all source/XAML/test files and `publish\remind.exe` probes.*

---

## Findings

### High

#### [H1] In-flight `Engine.RefreshAsync()` overwrites concurrent `SetDoneAsync`, `UpdateAsync`, and `DeleteAsync` changes
- **Category:** Concurrency / Data Consistency
- **Confidence:** High
- **Location:** `src/Reminders.App/Engine.cs:96-130, 140-155, 169-188, 228-252`
- **Evidence:**
  - `AddAsync` calls `_ = RefreshAsync();` after finishing (`line 153`), which sets `_again = true` if a refresh is currently running so `RefreshAsync` loops and fetches post-add server state.
  - In contrast, `UpdateAsync` (`169-178`), `DeleteAsync` (`180-188`), and `SetDoneAsync` (`228-252`) do not wait for an active `RefreshAsync()`, do not trigger `_ = RefreshAsync()`, and do not set `_again = true` (and `IgnoreOwnSignal()` intentionally suppresses the resulting `changed.signal` echo).
  - Meanwhile, `RefreshAsync` (`107-120`) awaits `Service.RefreshAsync()` over the network without locking and unconditionally replaces `Snapshot` and `State.Cache` with the fetched `snap` when it completes.
- **Impact:** If a periodic 5-minute refresh (or `changed.signal` refresh) is already in flight when the user ticks off, edits, or deletes a reminder in the GUI or from a pop-up, `RefreshAsync()` overwrites `Snapshot` and `State.Cache` with the pre-mutation server snapshot. Deleted or completed items reappear in `MainWindow` (and can trigger notifications) for up to `RefreshMinutes` (5 minutes by default).
- **Remediation:** Track a mutation generation counter (or set `_again = true` whenever a mutation occurs while `_refreshing` is true, or serialize mutations and refreshes cleanly), and skip committing a stale `snap` when a mutation happened during that fetch pass.
- **Verify:** Unit-test `Engine` (or `ReminderService` harness) with a slow/delayed `FakeHttp` refresh during which `SetDoneAsync` / `DeleteAsync` / `UpdateAsync` completes, asserting the mutated state is not reverted.

---

### Medium

#### [M1] `Repeats.Next` permanently drifts monthly (29th/30th/31st) and leap-day yearly dates; `Occurrences` stops at 1,000 steps
- **Category:** Correctness / Date Math
- **Confidence:** High (reproduced with `publish\remind.exe`)
- **Location:** `src/Reminders.Core/Planning.cs:45-77`, `src/Reminders.Core/ReminderService.cs:210`, `src/Reminders.App/MainWindow.xaml.cs:250`
- **Evidence:**
  - `Repeats.Next` computes `Repeat.Monthly => when.AddMonths(1)` (`line 51`) and `Repeat.Yearly => when.AddYears(1)` (`line 52`).
  - Both `Repeats.Advance` (`62-63`) and `Repeats.Occurrences` (`71-75`) advance step-by-step via `w = Next(w, r)`. Stepping `2026-01-31` forward produces `2026-02-28`, then `2026-03-28`, ..., `2026-11-28` (verified directly with `publish\remind.exe`: `add --at "2026-01-31 09:00" --repeat monthly` -> `done` -> `Next: Sat 28 Nov, 9am`).
  - `Repeats.Occurrences` (`line 71`) also caps iteration at `i < 1000`. A `Repeat.Daily` item whose `When` is >1,000 days old (~2.7 years) or viewed >1,000 days ahead stops before reaching `from` and disappears from Week/Month views.
- **Impact:** Monthly reminders on the 29th, 30th, or 31st permanently lose their target day after passing a shorter month (and for iCloud, `UpdateAsync` writes the drifted `28th` back to CalDAV, shifting the iPhone series too). Long-running daily reminders silently vanish from Week/Month views once `start` is >1,000 days behind the viewed week/month.
- **Remediation:** Step monthly/yearly repeats from an anchor day-of-month (`anchorDay = start.Day`, clamped to `DateTime.DaysInMonth(y, m)` at each step `k`), and fast-forward `Occurrences` mathematically to `from` (or remove the fixed 1,000-step limit in favor of advancing from `from`).
- **Verify:** Test `Repeats.Advance(2026-01-31, ..., Repeat.Monthly, 2026-11-17)` -> `2026-11-30` (and next -> `2026-12-31`), `Repeat.Yearly` on `2024-02-29`, and `Repeats.Occurrences` for a `Daily` reminder starting 4 years before `from`.

#### [M2] Simultaneous pop-up overflow (`> 4` notes) permanently discards earlier notifications and `MorningSummary`
- **Category:** Reliability / Notifications
- **Confidence:** High
- **Location:** `src/Reminders.App/Engine.cs:260-266`, `src/Reminders.Core/Notifier.cs:20-25, 28-42, 66, 71`
- **Evidence:**
  - `Notifier.Check` mutates `st.Sent[...]`, `st.LastSummary`, and `st.LastNag` for **every** `Note` it generates (`Notifier.cs:20-25, 30-31, 98`).
  - `Engine.Check` (`260-264`) saves `State` immediately, then runs `foreach (var n in notes.TakeLast(Popups.MaxOpen)) Popups.Show(n);` where `Popups.MaxOpen == 4` (`Popups.cs:23`).
- **Impact:** When >4 notifications trigger in the same 30-second check (e.g., a morning summary at `08:00` plus 4+ reminders/deadlines at the same time), the earliest notes (including the Morning Summary itself, since it is added first at `Notifier.cs:40`) are marked as sent in `state.json` and **never displayed**.
- **Remediation:** Queue overflow notes in `Engine` (showing the next one as soon as an open pop-up closes) rather than dropping them after `Notifier.Check` has already recorded them as sent.
- **Verify:** Trigger 6 due reminders simultaneously at `08:00` with Morning Summary enabled and confirm all 7 notifications are eventually presented as pop-ups are closed.

#### [M3] `SettingsWindow` mutates live `Engine.Ctx` before verification, allowing background refresh or `Save settings` to use/persist unverified logins
- **Category:** Correctness / State Integrity
- **Confidence:** High
- **Location:** `src/Reminders.App/SettingsWindow.xaml.cs:166-193, 207-236, 247-270, 313-336`
- **Evidence:**
  - `OnConnectICloud` (`171-172`) overwrites `C.Settings.ICloudAppleId` and `C.Secrets.ICloudPassword` on the shared `Engine.Ctx` before awaiting `CalendarsAsync`.
  - `OnCheckCanvas` (`253`) overwrites `C.Secrets.CanvasFeedUrl` on the shared `Engine.Ctx` before awaiting `FetchAsync`.
  - If the user clicks `Save settings` (`OnSave`, `334`) while `OnConnectICloud` is still awaiting network I/O, `OnSave` calls `_engine.ApplySettings()` -> `C.SaveSettings()`, writing the unverified `ICloudAppleId` to `settings.json` while `OnConnectICloud`'s cancellation `catch` only rolls back the in-memory fields (`187-189`). Likewise, a timer-triggered `RefreshAsync()` during a slow check reads the unverified `Ctx.Secrets` / `Ctx.Settings`.
  - In `OnConnectGoogle` (`211-235`), `DisconnectGoogle` remains enabled if Google was previously connected and can run while `SignInAsync` is pending.
- **Impact:** A failed or cancelled iCloud test can leak an unverified `ICloudAppleId` to disk if `Save settings` is clicked mid-request, or cause a concurrent background sync to fail with wrong credentials.
- **Remediation:** Clone/build a temporary `SourceContext` (or disable `Save` / `Disconnect` buttons while a connection check is active) and commit credentials to `Engine.Ctx` and disk only after verification succeeds.
- **Verify:** Simulate a slow `CalendarsAsync`, click `Connect iCloud` with a bad Apple ID, click `Save settings` before it completes, and inspect `settings.json`.

#### [M4] Repeating iCloud reminders write `DTSTART` in UTC instead of local `TZID`, shifting alert times by 1 hour across DST changes
- **Category:** Correctness / Calendar Interop
- **Confidence:** High
- **Location:** `src/Reminders.Core/Ics.cs:162-168, 224-227`, `src/Reminders.Core/Planning.cs:45-54`
- **Evidence:**
  - `Ics.BuildReminder` (`224-226`) converts timed reminders via `ToUtc(when)` and emits `DTSTART:yyyyMMddTHHmmssZ` (UTC) together with `RRULE:...`.
  - Per RFC 5545, a recurring event whose `DTSTART` is UTC recurs at a fixed UTC instant (shifting local wall-clock time by ±1 hour on DST transitions on iPhone/iPad), whereas `Repeats.Next` / `Repeats.Occurrences` in `Reminders` step in local wall-clock time (`when.AddDays(...)`).
- **Impact:** Any timed repeating reminder saved to iCloud (e.g., `"Take pills daily at 8am"`) will alert at 9am (or 7am) on iPhone/iPad after a Daylight Saving Time changeover while continuing to alert at 8am on Windows.
- **Remediation:** Emit local `DTSTART;TZID=<IANA or system ID>` (or floating local `DTSTART:yyyyMMddTHHmmss` when a standard `TZID` is unavailable, or convert Windows `TimeZoneInfo.Local.Id` via `TimeZoneInfo.TryConvertWindowsIdToIanaId`) for timed repeating events so Apple Calendar preserves wall-clock time across DST.
- **Verify:** Build a daily repeating reminder across a DST transition and verify `DTSTART` carries `TZID` (and `ParseEvents` round-trips it cleanly).

#### [M5] `Store.LoadSecrets()` lacks retry/`UnauthorizedAccessException` handling and `Engine.SaveState()` can throw `UnauthorizedAccessException`
- **Category:** Reliability / Crash Risk
- **Confidence:** High
- **Location:** `src/Reminders.Core/Store.cs:118-125, 191-195`, `src/Reminders.App/Engine.cs:290-293`
- **Evidence:**
  - `Store.Read<T>` (`162-172`) retries 5 times on `IOException` and `UnauthorizedAccessException`. In contrast, `Store.LoadSecrets()` (`118-125`) calls `File.ReadAllBytes(PathOf("secrets.dat"))` once with no retry loop and only catches `IOException`, not `UnauthorizedAccessException`.
  - `Store.WriteAtomic` (`191-195`) throws `IOException` or `UnauthorizedAccessException` if `File.Move` still fails after 5 retries, whereas `Engine.SaveState()` (`292`) only catches `IOException`.
  - Additionally, `Google.AccessTokenAsync` (`Google.cs:177-196`) only uses an in-process `SemaphoreSlim`, not `Store.Locked`, so concurrent `Reminders.exe` and `remind.exe` token refreshes overwrite `secrets.dat` unsynchronized (and `remind.exe` refreshing an expired token doesn't update `Reminders.exe` in memory).
- **Impact:** Transient file-locking/AV contention on `secrets.dat` can throw an unhandled `UnauthorizedAccessException` on startup/reload or silently return empty `Secrets` (appearing disconnected); a transient `UnauthorizedAccessException` saving `state.json` inside `Engine.Check`, `Snooze`, or `Dispose` is uncaught.
- **Remediation:** Add the same retry loop (and `UnauthorizedAccessException` handling) to `LoadSecrets()`, guard `SaveSecrets`/`AccessTokenAsync` with `Store.Locked` (or file retry), and catch `UnauthorizedAccessException` in `Engine.SaveState()`.
- **Verify:** Inject transient sharing/`UnauthorizedAccessException` faults on `secrets.dat` and `state.json` during `LoadSecrets` and `SaveState`.

#### [M6] Snoozing a repeating reminder in the tray app and ticking it off via CLI still re-fires the snooze for the next occurrence
- **Category:** Correctness / Cross-Process Sync
- **Confidence:** High
- **Location:** `src/Reminders.Core/Notifier.cs:80-88`, `src/Reminders.App/Engine.cs:199-204`, `src/Reminders.Cli/Program.cs:250-273`
- **Evidence:**
  - `State.Snoozed` maps `item.Key` (`Source|Id`) -> snooze expiry `DateTime` without recording the snoozed occurrence's `When` timestamp (unlike `State.Sent`, which keys by `due|{item.Key}|{when.Ticks}|{item.AlertBefore}`).
  - In the GUI, `Engine.SetDoneAsync` explicitly calls `State.Snoozed.Remove(item.Key)` (`Engine.cs:237`). However, ticking off a repeating item via `remind done` (`Cli/Program.cs`) advances the item's `When` date while keeping the exact same `Source|Id` (`item.Key`).
  - When `Reminders.exe` refreshes after `changed.signal`, `Notifier.Check` (`84-87`) still finds `items.FirstOrDefault(i => i.Key == key)` (now holding the next week's date) and pops up `"Snoozed · <next week>"`.
- **Impact:** Users who snooze a repeating reminder on the desktop and later tick it off via `remind done` receive a spurious snooze pop-up for the already-completed occurrence.
- **Remediation:** Store the snoozed occurrence's `When?.Ticks` alongside the snooze expiry (or in the snooze key) and skip/remove the snooze if `item.When?.Ticks` no longer matches.
- **Verify:** Snooze a repeating `LocalSource` reminder, run `remind done`, advance past snooze time, and assert `Notifier.Check` emits no snoozed popup.

---

### Low

#### [L1] `MainWindow` still re-renders in full while hidden in the tray on `Engine.Changed` and `App.ThemeChanged`
- **Category:** Efficiency
- **Confidence:** High
- **Location:** `src/Reminders.App/MainWindow.xaml.cs:63-68, 149-173`
- **Evidence:** Audit v2.0.1 added `if (IsVisible) Render();` to `_clock.Tick` and `IsVisibleChanged`, but lines `63-64` still subscribe `App.ThemeChanged += Render;` and `_engine.Changed += Render;` directly. While hidden (`--tray`), every 5-minute refresh fires `Changed` twice (start and end of `RefreshAsync`), rebuilding `Rows.ItemsSource` or the entire `BuildWeek`/`BuildMonth` visual tree off-screen.
- **Remediation:** Guard `Render()` with `if (!IsVisible) return;` at the top of `Render()` (since `IsVisibleChanged` already calls `Render()` when shown).

#### [L2] Multi-day ongoing `ItemKind.Event` entries show yesterday's date/time under "Today" in List view and only on day 1 in Week/Month views
- **Category:** UX / Correctness
- **Confidence:** High
- **Location:** `src/Reminders.Core/Sources/ICloudSource.cs:191-199`, `src/Reminders.App/MainWindow.xaml.cs:199, 214-217, 250`
- **Evidence:** `ICloudSource.ReadEvents` preserves ongoing multi-day events (`start < from && end > from`) with `When = start`. `MainWindow.RenderList` groups `w.Date <= today` into `"Today"` (`line 199`) and renders timed events with `Fmt.Time(w)` without indicating the earlier start day. Additionally, `GoogleCalendarSource.FetchAsync` (`Google.cs:374`) relies on `timeMin=from` with `When = start`, and `Item` has no `End` property, so multi-day events only render on their start date in Week/Month views.
- **Remediation:** Optionally track `End` on `Item` (for multi-day span display in Week/Month) or include the start date in `RenderList` when `w.Date < today`.

#### [L3] `ICloudSource.Home()` lacks HTTP `>= 400` status check before XML parsing, and one failing writable calendar aborts all iCloud reminders
- **Category:** Reliability / Diagnostics
- **Confidence:** High
- **Location:** `src/Reminders.Core/Sources/ICloudSource.cs:87-99, 138-144, 158-163`
- **Evidence:** `Home()` passes non-401 HTTP errors (e.g., `500`/`503` HTML pages) straight to `Multistatus(r.Body)` -> `XDocument.Parse`, throwing `"iCloud sent back something unreadable."` instead of reporting the status code (unlike `CalendarsAsync` at `line 110`). In `FetchAsync`, if a user has multiple writable calendars (e.g., a shared family calendar that rejects `REPORT`), `ReadReminders` throws and fails all of `ICloudSource.FetchAsync` instead of isolating per-calendar failures like `GoogleCalendarSource`.
- **Remediation:** Check `if (r.Status >= 400)` in `Home()` and isolate per-calendar `ReadReminders` failures when multiple writable calendars exist.

#### [L4] CLI polish gaps: invalid `--days` silently ignored, `--json` unsupported on action commands, and silent time drop on `edit` for Google Tasks
- **Category:** CLI / UX
- **Confidence:** High
- **Location:** `src/Reminders.Cli/Program.cs:221, 245, 250-329`, `src/Reminders.Core/Sources/Google.cs:318-330`
- **Evidence:**
  - `remind list --days abc` or `--days 0` (`Program.cs:221`) silently falls back to `14` instead of raising a `UserError`.
  - `--json` is implemented for `add`, `list`, and `edit`, while `done`, `undo`, `delete`, `status`, and `when` ignore `--json` and emit plain text.
  - `GoogleTasksSource.UpdateAsync` (`Google.cs:324-328`) silently drops time-of-day when editing a Google Task (`AddToAsync` prints an explanation, whereas `UpdateAsync` / `EditWindow` / `remind edit` do not).
- **Remediation:** Validate `--days` when supplied, support `--json` across remaining commands (or reject `--json` where unsupported), and note dropped times on Google Task edits.

#### [L5] Unbounded growth of `dismissed.json` and `alerts.json`, and `SettingsWindow` doesn't stop `Popups` summary timer on early close
- **Category:** Resource Hygiene
- **Confidence:** High
- **Location:** `src/Reminders.Core/ReminderService.cs:138-148, 218-223`, `src/Reminders.App/Popups.cs:40-45`
- **Evidence:**
  - `dismissed.json` (Canvas items ticked off) and `alerts.json` (per-item alerts for Google Tasks) only grow when items are dismissed/added; items completed externally in Google Tasks or expired Canvas semesters are never pruned.
  - In `Popups.Show`, the 12-second `DispatcherTimer` for summary pop-ups (`line 42`) is not stopped in `w.Closed` if the user closes the pop-up manually via `✕`.
- **Remediation:** Stop the summary auto-close timer in `w.Closed`; optionally prune `alerts.json` keys missing from full Google Tasks refreshes (when Google Tasks synced cleanly without error).

#### [L6] `CanvasSource` still does not expand `RRULE` recurrences on `.ics` feeds
- **Category:** Completeness / Standards Compliance
- **Confidence:** High
- **Location:** `src/Reminders.Core/Sources/CanvasSource.cs:35-46`
- **Evidence:** Carried forward from v2.0.0 (`[L3]` / `HANDOFF.md:93`): `CanvasSource.FetchAsync` ignores `ev.Rrule` and filters solely by `ev.Start`, omitting recurring `.ics` entries once `DTSTART` is >14 days in the past.

#### [L7] Unresolved v2.0.0 packaging & UI polish items (`app.ico` duplicate resource, focus rings, dead `TrayIcon.LastNoteKey`)
- **Category:** Build & Packaging / Accessibility
- **Confidence:** High
- **Location:** `src/Reminders.App/Reminders.App.csproj:29`, `src/Reminders.App/App.xaml:83-134, 248-288`, `src/Reminders.App/TrayIcon.cs:23, 57`
- **Evidence:** Carried forward from v2.0.0 (`[L5]` / `HANDOFF.md:91`):
  - `Reminders.App.csproj:29` still embeds `<Resource Include="..\..\assets\app.ico" Link="app.ico" />` in addition to `<ApplicationIcon>`, with no WPF resource reference.
  - `TickBox`, `Chip`, and `ComboBox` templates in `App.xaml` still lack `IsKeyboardFocused` visual feedback (unlike `ViewTab`, `BigButton`, `Field`, `PasswordBox`).
  - `TrayIcon.LastNoteKey` (`TrayIcon.cs:23, 57`) is still assigned and never read. *(Note: `MainWindow.xaml:38` now includes `ToolTip="{Binding FullNotes}"` and Edit/Delete were added in `EditWindow`, resolving the rest of the original `[L5]`.)*

---

### Notes

#### [N1] Real-account Apple, Google, and Canvas verification remains unexecuted
- **Location:** `README.md:5`, `HANDOFF.md:18, 36-39`
- **Detail:** All 142+ automated tests still run only against `FakeHttp`. Real iCloud CalDAV (`UID` `text-match` fallback, `<c:expand>`, `If-Match` ETag format, `VALARM` triggers including negative offsets like `-PT15M` / `-PT15H` on iOS, and `RRULE` edits), real Google OAuth + Tasks/Calendar, and real Canvas `.ics` feeds remain unproven end-to-end.

#### [N2] Automated test gaps for `Engine.cs`, `Popups.cs`, and WPF windows
- **Location:** `tests/Reminders.Tests/`
- **Detail:** While `Reminders.Core` and `Reminders.Cli` have thorough unit tests (`ServiceTests`, `PlanningTests`, `AuditFixTests`, `IcsTests`, `WhenParserTests`, `SourceTests`), there are no automated behavioral tests for `Engine` (refresh/mutation races, `changed.signal` debouncing, `Check()`/`Snooze()`), `Popups`, or `SettingsWindow`/`EditWindow`/`MainWindow` view-model logic (`ScreenshotTests` only renders sample visuals when `SCREENSHOT_DIR` is set).

#### [N3] Repository & legacy v0.1 housekeeping
- **Location:** `legacy-python/`, `README.md:92-95`, `HANDOFF.md:20, 44-45`
- **Detail:** No git repository or CI workflow is initialized yet, and no `LICENSE` file has been added. `legacy-python/` remains in the tree for reference.
