# Check of the other AI's review changes (2026-12-07)

The other AI left no report. It changed 16 files on 7 Dec between 00:21 and 00:23, mostly fixing items from `AUDIT-REPORT-v2.1.0.md`. This folder has no git repo, so there was no older copy to compare against. A Claude subagent reviewed the changed files directly against that audit and ran the tests. It changed nothing.

## Verdict
**Keep the changes.** Overall they're an improvement. **Fix the three items under "Fix before release" first.** One of them can erase your saved logins.

**Tests:** `dotnet test tests/Reminders.Tests` with a scratch `REMINDERS_HOME` gave **157 passed, 0 failed**.

## Audit fixes
| Item | Verdict | Notes |
|---|---|---|
| H1: a refresh overwrites tick-offs and edits (`Engine.cs` ~108-114) | Risky, partly fixed | The version counter goes up when a change *starts*, not when it finishes. A refresh during a tick-off that's still waiting on the network can still save stale data, and `Replace(null, result.Next)` (~268) never removes the item. So a ticked item can come back and pop up again. |
| M1: monthly repeats drift (`Planning.cs` ~57-108) | Problem, partly fixed | Catching up over several months is fixed. But the original day is never saved, so Jan 31 → Feb 28 → Mar 28 when you tick off every month (the normal case). The new test only covers one multi-month jump. |
| M2: more than 4 pop-ups at once get dropped (`Popups.cs`) | Good | Extra pop-ups now wait in a queue. Queued ones are lost if the app quits (minor). |
| M3: Settings saves logins it hasn't checked (`SettingsWindow.xaml.cs`) | Good | iCloud and Canvas are tested on a separate copy first. Google still writes the key before checking, which is acceptable. |
| M4: iCloud repeats shift with DST (`Ics.cs` ~227-232) | Risky | Writes `DTSTART;TZID=...` without the VTIMEZONE block the calendar standard requires. iCloud may reject or ignore it. Not tested against a real account. |
| M5: file errors (`Store.cs`, `Engine.cs`) | Good | Retries were added and access-denied errors are caught. |
| M6: an old snooze fires after a CLI tick-off (`Notifier.cs`) | Good | Old state files still load. |
| L3: iCloud status check and per-calendar isolation (`ICloudSource.cs`) | Status check good, isolation risky | A failed calendar is skipped with no error, so its reminders quietly disappear from the cache. |
| L1, L4, L5, L7 | Good | |

## Fix before release
1. **Saved logins can be wiped** (`Google.cs` ~200-206, missed by the review). When Google's access token is refreshed, it re-reads the saved logins and writes them back. If that read fails (`secrets.dat` still locked after 5 retries, or Windows can't decrypt it, `Store.cs` ~131/137), it gets an empty set and saves only the token. That erases the iCloud password, the Google refresh token and the Canvas URL. You'd only notice on the next restart, when every account looks disconnected. Fix: make the load throw instead of returning empty when the caller is about to write.
2. **Tick-off race (H1).** Bump the version again after the network call finishes, and use `Replace(item, result.Next)`.
3. **Save the original day for monthly and yearly repeats (M1)**, so the 31st stays the 31st (or the last day of the month).

## Also worth doing
- Show an error when an iCloud calendar is skipped.
- Test the TZID output against a real iCloud account, or add a VTIMEZONE block.
