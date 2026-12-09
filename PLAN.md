# Combined reminders app: plan

## v2: Windows tray app in C# (decided with Tim 2026-11-16)
Replaces the Python local web app below. Keep the Python code as the reference for the iCloud and Google logic until the C# version passes the same tests.

### What Tim wants
- Starts with Windows, lives in the tray, pops up Windows notifications.
- Pulls from several sources into one list: **iCloud Calendar, Google Tasks, Google Calendar, Canvas**.
- Very easy to log things, mostly **by asking an AI** on the Windows PC.
- Works alongside his **iPhone and iPad**. Free only: no paid Apple account, and he has no Mac.
- He never reads the code; Claude picks the tech and explains choices in plain words.

### Decisions
- **C# / .NET 8** (SDK 8.0.425 installed), like Battery Check. One `.exe`, built-in tray, toasts and startup.
- **No iPhone/iPad app.** Not possible without a Mac and US$99/yr. The phone and iPad get alerts from **iCloud Calendar** events made by the app (same approach as v0.1). Default place for new reminders is iCloud Calendar, because Google Tasks drops the time.
- **AI logging through a command line**: `remind add "Call John" --at "fri 3pm" [--to ...] [--notes ...]`, plus `remind list`, `remind done <id>` and `remind undo`. A separate small `remind.exe` next to `Reminders.exe`, so Claude can run it. Output in plain text and `--json`.
- **Built 2026-11-16** (see HANDOFF.md). It also keeps a "This PC" list, used when no account is connected.
- **Canvas** through its calendar feed URL (Canvas → Calendar → Calendar Feed): read-only, no token needed.
- **Google Calendar** read-only (show events). Google Tasks read and write.
- **Notifications** (Tim will tune them): each reminder at its time, morning summary, overdue nags, upcoming-deadline heads-up. Each one can be switched on or off and its timing set in Settings.
- **Secrets** stored with Windows DPAPI (encrypted for his Windows account), not in a plain file.
- Ask Tim before installing anything else, before git init/remote, and before pushing.

### Open questions
- Licence and public GitHub release (was planned for v0.1; check again).
- Name of the exe/tray app (keep `reminders`?).

---

## v0.1 (Python local web app, superseded)

Status (2026-11-15): v0.1 built, optional time of day added, Apple side switched to iCloud Calendar events, and 15 mock-server tests pass (`python -m unittest discover -s tests -t .`). Not tried against real iCloud or Google accounts yet. Name: `reminders` (package folder, `NAME` in `reminders/__init__.py`, `REMINDERS_HOME`, `X-Reminders` header, pyproject). No licence chosen, no git repo yet.

## Blocker found 2026-11-15
Apple moved upgraded Reminders lists off iCloud CalDAV in iOS 13 (2019). DAVx5, Tasks.org and BusyCal all say third-party CalDAV clients can no longer see them. Tim chose (2026-11-15): use iCloud Calendar events with an alert instead. `icloud.py` now does this, so everything below that says Apple Reminders or VTODO means calendar events (VEVENT). Details in `HANDOFF.md`.

## What it is
A small public GitHub app that shows Apple Reminders (iCloud) and Google Tasks in one list, and lets you add and tick off tasks from a PC. Writes go back to the real Apple or Google list, so their phone apps still send the alerts.

## Decisions already made
- Tim wants it built, generic name, public release on GitHub.
- Python, standard library only (no installs; Tim's rule is to ask before installing anything).
- Local web app: `python -m <name>` starts a server on 127.0.0.1 only and opens a browser page.
- No credentials in the repo. Config lives in `~/.<name>/config.json`, outside the repo.
- Do not create the GitHub repo or push until Tim says so.

## How each side connects
- **iCloud:** CalDAV at `https://caldav.icloud.com`, Basic auth with Apple ID and an app-specific password (made at account.apple.com). Find the calendar home, list collections that support VTODO, REPORT to read tasks, PUT a `.ics` to add, GET then PUT with `If-Match` to mark done. Only send credentials to hosts ending `.icloud.com`.
- **Google:** Google Tasks REST API (old Google Reminders has no API; Google moved them to Tasks). OAuth loopback flow with PKCE. Each user makes their own Google Cloud OAuth desktop client (client ID and secret) and pastes it in, so the repo ships no keys.

## Planned layout
- `net.py` shared HTTP helper, `config.py`, `google.py`, `icloud.py`, `server.py`, `__main__.py`, `static/index.html`
- Task shape: `source, list_id, list_name, id, title, notes, due (YYYY-MM-DD, or with a time; the page sends local `YYYY-MM-DDTHH:MM`, iCloud returns UTC ending in `Z`), done`
- Endpoints: `GET /api/state`, `GET /api/tasks`, `POST /api/tasks`, `POST /api/tasks/done`, `POST /api/settings/google`, `POST /api/settings/icloud`, `POST /api/disconnect`, `GET /auth/google` and its callback
- Safety for the local server: check the Host header (stops DNS rebinding), require a custom `X-<name>` header on POST (stops cross-site posts), never return secrets to the page.
- UI: one page, vanilla JS, light and dark, add form (title, date, which list), filter All / Google / iCloud, groups Overdue / Today / Upcoming / No date, settings dialog with setup help.
- Tests: ICS parse and build, Google against a mock server, CalDAV against a mock server, API endpoints with fake sources.

## Steps
1. Pick the name with Tim; check it is free on GitHub and PyPI.
2. Rename the folder, fill in README and `pyproject.toml`, choose the licence (MIT suggested; Tim's call).
3. Build iCloud, Google, server, UI.
4. Run tests with mock servers. Real-account testing needs Tim's own app-specific password and Google client; he enters them in the page himself.
5. Ask Tim before `git init` remote, creating the GitHub repo, or pushing.

## Known limits to put in the README
- Only Google Tasks, not old Google Reminders (move them over in Google).
- Tokens and the app password sit in a plain local file.
- Tasks only (due date, notes); no recurring or subtasks in v1.
