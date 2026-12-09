# Reminders

One list for your reminders, Google Tasks, calendars and Canvas due dates, living by the clock on your Windows PC. It starts with Windows, pops up notifications, and puts reminders into iCloud Calendar so your iPhone and iPad alert you too.

> Version 2.1.0. Tested against fake servers only; not yet tried with real Apple, Google or Canvas accounts.

## What it does
- **Starts with Windows** and waits by the clock as a bell (a red dot means something is overdue).
- **One list** from iCloud Calendar, Google Tasks, Google Calendar, Canvas and this PC, grouped into Overdue, Today, Tomorrow, Next 7 days, Later and No date.
- **Add a reminder** by typing what and when: "fri 3pm", "tomorrow", "in 2 hours", "5 dec 9am". It goes to the best place by itself:
  - **With a day:** iCloud Calendar, as an event with an alert, so the iPhone and iPad pop it up.
  - **No day:** Google Tasks.
  - **No account connected:** this PC.
  - You can pick a place yourself as well.
- **Tick things off.** Undo works for a few seconds after.
- **Repeating reminders:** every day, every weekday, every week, every 2 weeks, every month or every year. Ticking one off moves it to its next date. They work in iCloud (the iPhone repeats them too) and on this PC. Google Tasks' API can't keep a repeat.
- **Edit or delete** any reminder or Google task with its **Edit** button, or click it in the week or month view. Deleting can be undone straight after.
- **List, Week and Month views.** The week and month views show repeats on every date they land on. Click an empty day to start adding a reminder on it.
- **Pop-ups in the corner** with **Tick off**, **Snooze** and **Snooze 1 hour** buttons. They stay until you act on them.
- **Each reminder can have its own alert:** at the time, 5 min to 1 day before, or no alert. For iCloud reminders the iPhone alert follows it too.
- **Pick the sound** in Settings: any Windows sound, your own .wav file, or none.
- **Notifications on the PC:**
  - when something is due
  - a morning summary
  - a nudge about overdue things every few hours
  - a warning before Canvas deadlines
  - a heads-up before calendar events

  Each one can be switched off or retimed in Settings.
- **A command line for AI and scripts** (`remind`). See below.

## Why calendar events and not Apple Reminders
Since iOS 13 (2019), Apple no longer lets other apps reach the Reminders app. iCloud Calendar still works, and its alerts pop up on the iPhone in the same way. Reminders only changes calendar events it made itself (their ID starts with `reminders-`). Your own events are shown but never changed.

## Run
Needs Windows 10 or 11 and the free .NET 8 Desktop Runtime.

```
publish\Reminders.exe          the tray app
publish\remind.exe help        the command line
```

The first run opens the window. Open **Settings** to connect accounts; each one has setup steps on the page:
- **iCloud:** your Apple ID plus an app-specific password from account.apple.com.
- **Google:** your own free OAuth "Desktop app" client from Google Cloud Console, with the Tasks and Calendar APIs turned on. Press **Publish app** on the consent screen, or Google signs you out every 7 days.
- **Canvas:** the Calendar Feed link from Canvas → Calendar.

## Command line
```
remind add "Call John" --at "fri 3pm"
remind add "Buy milk"                            # no date
remind add "Essay plan" --at tomorrow --to google --notes "Intro + 3 points"
remind list [--days 30] [--json]
remind done <id or title words>
remind undo <id or title words>
remind add "Bins out" --at "mon 7pm" --repeat weekly --alert 30m
remind edit <id or title words> --at "sat 10am" --title "New title" --notes "..." --repeat none --alert 1h
remind delete <id or title words>
remind when "next mon 9:30am"                    # check how a date is read
remind status
```
- `--repeat`: `daily`, `weekdays`, `weekly`, `fortnightly`, `monthly`, `yearly` or `none`.
- `--alert`: `15m`, `1h`, `1d` (before), `at the time`, or `none`.
- `edit` only changes what you pass.
- Other options: `--no-date` (don't read a date off the end of the title; with `edit`, remove the date), `--all` and `--reminders` for `list`. Unknown options are refused.
- `--to` takes `auto` (the default), `icloud`, `google`, `pc`, or the name of a calendar or task list.
- After `add` or `done`, the tray app refreshes within a couple of seconds.

## Where things are kept
- Settings live in `%APPDATA%\Reminders`.
- Logins (the app password, the Google sign-in, the Canvas link) are encrypted with Windows Data Protection, so only your Windows account can read them. They are only ever sent to Apple, Google or your Canvas site.
- Set `REMINDERS_HOME` to use a different folder, for example for a trial run. The startup setting is then left alone.

## Limits
- Google Tasks keeps the day but not the time.
- An iCloud reminder needs a day, and takes a 15-minute slot in the calendar, marked as free.
- Only Google Tasks is supported. The old Google Reminders have no API.
- Canvas is read only. Ticking off a Canvas item only hides it on this PC.
- A repeat is one of the fixed choices (no "every 3rd Tuesday").
- Ticking off a repeating iCloud reminder moves the whole series on. The iPhone shows it from its new date.
- Week and month views only show calendar events as far ahead as Settings loads them (14 days by default).
- PC notifications only show while the app is running. The iPhone still alerts either way.

## Build and test
```
dotnet test
dotnet publish src/Reminders.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
dotnet publish src/Reminders.Cli -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```
Screenshots of the real windows with sample data: `$env:SCREENSHOT_DIR="docs"; dotnet test --filter Screenshot`.

The first version (a Python local web page) is kept in `legacy-python/` for reference.

## Licence
Copyright (c) 2026 TimWJT. All rights reserved. The source is public to read and review; see [LICENSE](LICENSE).
