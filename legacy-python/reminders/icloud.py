"""iCloud Calendar over CalDAV: reminders are calendar events with an alert.

Apple stopped serving Reminders lists over CalDAV in iOS 13, but calendars still
work. This module only shows events it created itself (their UID starts with
UID_PREFIX). Ticking one off puts DONE_MARK in front of its title and removes
its alerts; nothing is deleted.
"""
import base64
import datetime as dt
import re
import uuid
import xml.etree.ElementTree as ET
from urllib.parse import urljoin, urlparse

from . import AppError, net

BASE = "https://caldav.icloud.com/"
ALLOWED_HOST_SUFFIXES = (".icloud.com",)
D = "{DAV:}"
C = "{urn:ietf:params:xml:ns:caldav}"
UID_PREFIX = "reminders-"
DONE_MARK = "✓ "
EVENT_MINUTES = 15
ALL_DAY_ALERT = "PT9H"  # date-only reminders alert at 09:00

_home_cache = {}


def connected(cfg):
    ic = cfg.get("icloud") or {}
    return bool(ic.get("apple_id") and ic.get("app_password"))


# ---------- iCalendar helpers ----------

def unfold(text):
    lines = []
    for raw in text.replace("\r\n", "\n").replace("\r", "\n").split("\n"):
        if raw[:1] in (" ", "\t") and lines:
            lines[-1] += raw[1:]
        else:
            lines.append(raw)
    return lines


def _unescape(value):
    out, i = [], 0
    while i < len(value):
        ch = value[i]
        if ch == "\\" and i + 1 < len(value):
            nxt = value[i + 1]
            out.append("\n" if nxt in "nN" else nxt)
            i += 2
        else:
            out.append(ch)
            i += 1
    return "".join(out)


def _escape(value):
    return (value.replace("\\", "\\\\").replace(";", "\\;")
            .replace(",", "\\,").replace("\r", "").replace("\n", "\\n"))


def _due_to_iso(value):
    value = value.strip()
    m = re.fullmatch(r"(\d{4})(\d{2})(\d{2})(?:T(\d{2})(\d{2})(\d{2})?(Z?))?", value)
    if not m:
        return None
    date = f"{m[1]}-{m[2]}-{m[3]}"
    if m[4]:
        return f"{date}T{m[4]}:{m[5]}:{m[6] or '00'}{m[7]}"
    return date


def parse_event(text):
    """Return a dict for the first VEVENT in an .ics text, or None."""
    props, inside, nested = {}, False, 0
    for line in unfold(text):
        if line == "BEGIN:VEVENT":
            inside = True
        elif line == "END:VEVENT":
            break
        elif inside and line.startswith("BEGIN:"):
            nested += 1  # skip VALARM and other sub-components
        elif inside and line.startswith("END:"):
            nested -= 1
        elif inside and not nested and ":" in line:
            head, value = line.split(":", 1)
            props.setdefault(head.split(";")[0].upper(), value)
    if not inside:
        return None
    title = _unescape(props.get("SUMMARY", ""))
    done = title.startswith(DONE_MARK)
    return {
        "uid": props.get("UID", ""),
        "title": title[len(DONE_MARK):] if done else title,
        "notes": _unescape(props.get("DESCRIPTION", "")),
        "due": _due_to_iso(props["DTSTART"]) if "DTSTART" in props else None,
        "done": done,
    }


def build_event(title, due, notes):
    """A calendar event with an alert. `due` is YYYY-MM-DD or local YYYY-MM-DDTHH:MM."""
    now = dt.datetime.now(dt.timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    lines = [
        "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//reminders//EN", "BEGIN:VEVENT",
        f"UID:{UID_PREFIX}{uuid.uuid4()}", f"DTSTAMP:{now}", f"CREATED:{now}",
        f"SUMMARY:{_escape(title)}",
    ]
    if notes:
        lines.append(f"DESCRIPTION:{_escape(notes)}")
    if "T" in due:
        # Local wall-clock time from the page -> UTC; alert when it starts.
        start = dt.datetime.strptime(due[:16], "%Y-%m-%dT%H:%M").astimezone(dt.timezone.utc)
        end = start + dt.timedelta(minutes=EVENT_MINUTES)
        lines += [f"DTSTART:{start:%Y%m%dT%H%M%SZ}", f"DTEND:{end:%Y%m%dT%H%M%SZ}"]
        trigger = "PT0S"
    else:
        day = dt.date.fromisoformat(due)
        lines += [f"DTSTART;VALUE=DATE:{day:%Y%m%d}",
                  f"DTEND;VALUE=DATE:{day + dt.timedelta(days=1):%Y%m%d}"]
        trigger = ALL_DAY_ALERT  # counted from midnight at the start of the day
    lines += ["BEGIN:VALARM", f"UID:{uuid.uuid4()}", "ACTION:DISPLAY", "DESCRIPTION:Reminder",
              f"TRIGGER:{trigger}", "END:VALARM", "END:VEVENT", "END:VCALENDAR"]
    return "\r\n".join(lines) + "\r\n"


def set_status(text, done):
    """Return the .ics text with the event marked done (tick in the title, alerts removed)."""
    out, inside, in_alarm = [], False, False
    for line in unfold(text):
        if not line:
            continue
        if line == "BEGIN:VEVENT":
            inside = True
        elif line == "END:VEVENT":
            inside = False
        elif inside and done and line == "BEGIN:VALARM":
            in_alarm = True
            continue
        elif in_alarm:
            in_alarm = line != "END:VALARM"
            continue
        elif inside:
            m = re.match(r"(SUMMARY[^:]*):(.*)", line, re.I | re.S)
            if m:
                mark = _escape(DONE_MARK)
                title = m[2][len(mark):] if m[2].startswith(mark) else m[2]
                line = f"{m[1]}:{mark if done else ''}{title}"
        out.append(line)
    return "\r\n".join(out) + "\r\n"


# ---------- CalDAV plumbing ----------

def _check_url(url):
    host = urlparse(url).hostname or ""
    if not any(host == s.lstrip(".") or host.endswith(s) for s in ALLOWED_HOST_SUFFIXES):
        raise AppError("Refusing to send iCloud credentials to an unexpected host.")


def _dav(cfg, method, url, body=None, depth=None, extra=None):
    ic = cfg["icloud"]
    token = base64.b64encode(f"{ic['apple_id']}:{ic['app_password']}".encode()).decode()
    headers = {"Authorization": "Basic " + token,
               "Content-Type": "application/xml; charset=utf-8"}
    if depth is not None:
        headers["Depth"] = str(depth)
    headers.update(extra or {})
    data = body.encode() if isinstance(body, str) else body
    for _ in range(4):
        _check_url(url)
        status, hdrs, raw = net.request(method, url, headers, data)
        if status in (301, 302, 307, 308) and hdrs.get("Location"):
            url = urljoin(url, hdrs["Location"])
            continue
        break
    if status == 401:
        raise AppError("iCloud rejected the Apple ID or app-specific password.")
    return status, hdrs, raw, url


def _multistatus(raw):
    try:
        root = ET.fromstring(raw)
    except ET.ParseError:
        raise AppError("iCloud returned an unreadable response.")
    for resp in root.iter(D + "response"):
        href = (resp.findtext(D + "href") or "").strip()
        props = {}
        for ps in resp.findall(D + "propstat"):
            if " 200 " in (ps.findtext(D + "status") or ""):
                prop = ps.find(D + "prop")
                if prop is not None:
                    props.update({child.tag: child for child in prop})
        yield href, props


def _calendar_home(cfg):
    key = cfg["icloud"]["apple_id"]
    if key in _home_cache:
        return _home_cache[key]
    body = ('<d:propfind xmlns:d="DAV:"><d:prop><d:current-user-principal/>'
            '</d:prop></d:propfind>')
    status, _, raw, url = _dav(cfg, "PROPFIND", BASE, body, depth=0)
    principal = None
    for _, props in _multistatus(raw):
        node = props.get(D + "current-user-principal")
        if node is not None:
            principal = (node.findtext(D + "href") or "").strip()
    if not principal:
        raise AppError("Could not find your iCloud account. Check the app-specific password.")
    principal = urljoin(url, principal)
    body = ('<d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">'
            '<d:prop><c:calendar-home-set/></d:prop></d:propfind>')
    status, _, raw, url = _dav(cfg, "PROPFIND", principal, body, depth=0)
    home = None
    for _, props in _multistatus(raw):
        node = props.get(C + "calendar-home-set")
        if node is not None:
            home = (node.findtext(D + "href") or "").strip()
    if not home:
        raise AppError("Could not find your iCloud calendars.")
    home = urljoin(url, home)
    _home_cache[key] = home
    return home


def _lists(cfg):
    body = ('<d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">'
            '<d:prop><d:displayname/><d:resourcetype/>'
            '<c:supported-calendar-component-set/></d:prop></d:propfind>')
    home = _calendar_home(cfg)
    status, _, raw, url = _dav(cfg, "PROPFIND", home, body, depth=1)
    if status >= 400:
        _home_cache.pop(cfg["icloud"]["apple_id"], None)
        raise AppError(f"iCloud error {status} while listing calendars.")
    found = []
    for href, props in _multistatus(raw):
        comps = props.get(C + "supported-calendar-component-set")
        if comps is None:
            continue
        if not any(c.get("name") == "VEVENT" for c in comps.findall(C + "comp")):
            continue
        name = props[D + "displayname"].text if D + "displayname" in props else None
        found.append({"id": urljoin(url, href), "name": name or "Calendar"})
    return found


# ---------- public API used by the server ----------

def fetch(cfg):
    lists = _lists(cfg)
    tasks = []
    query = ('<c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">'
             '<d:prop><d:getetag/><c:calendar-data/></d:prop>'
             '<c:filter><c:comp-filter name="VCALENDAR">'
             '<c:comp-filter name="VEVENT"><c:prop-filter name="UID">'
             f'<c:text-match collation="i;octet">{UID_PREFIX}</c:text-match>'
             '</c:prop-filter></c:comp-filter></c:comp-filter></c:filter></c:calendar-query>')
    for lst in lists:
        status, _, raw, url = _dav(cfg, "REPORT", lst["id"], query, depth=1)
        if status >= 400:
            raise AppError(f"iCloud error {status} while reading '{lst['name']}'.")
        for href, props in _multistatus(raw):
            data = props.get(C + "calendar-data")
            if data is None or not data.text:
                continue
            todo = parse_event(data.text)
            if not todo or todo["done"] or not todo["title"]:
                continue
            if not todo["uid"].startswith(UID_PREFIX):
                continue  # not made by this app; leave the user's own events alone
            tasks.append({
                "source": "icloud",
                "list_id": lst["id"],
                "list_name": lst["name"],
                "id": urljoin(url, href),
                "title": todo["title"],
                "notes": todo["notes"],
                "due": todo["due"],
                "done": False,
            })
    return lists, tasks


def add(cfg, list_id, title, due, notes):
    _check_url(list_id)
    if not due:
        raise AppError("Pick a date. A calendar alert needs a day.")
    url = list_id.rstrip("/") + "/" + UID_PREFIX + str(uuid.uuid4()) + ".ics"
    status, _, _, _ = _dav(
        cfg, "PUT", url, build_event(title, due, notes).encode("utf-8"),
        extra={"Content-Type": "text/calendar; charset=utf-8", "If-None-Match": "*"})
    if status >= 400:
        raise AppError(f"iCloud error {status} while adding the task.")


def set_done(cfg, list_id, task_id, done):
    _check_url(task_id)
    status, hdrs, raw, url = _dav(cfg, "GET", task_id)
    if status >= 400:
        raise AppError(f"iCloud error {status} while reading the task.")
    text = raw.decode("utf-8", "replace")
    event = parse_event(text)
    if not event or not event["uid"].startswith(UID_PREFIX):
        raise AppError("That calendar event was not made by this app, so it was left alone.")
    updated = set_status(text, done)
    extra = {"Content-Type": "text/calendar; charset=utf-8"}
    if hdrs.get("ETag"):
        extra["If-Match"] = hdrs["ETag"]
    status, _, _, _ = _dav(cfg, "PUT", url, updated.encode("utf-8"), extra=extra)
    if status >= 400:
        raise AppError(f"iCloud error {status} while updating the task.")
