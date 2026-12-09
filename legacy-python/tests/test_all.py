import json
import os
import tempfile
import threading
import unittest
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

os.environ["REMINDERS_HOME"] = tempfile.mkdtemp()

from reminders import AppError, config, google, icloud, server  # noqa: E402

ICS = ("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:reminders-abc\r\n"
       "SUMMARY:Buy milk\\, eggs\r\nDESCRIPTION:line one\\nline\r\n two\r\n"
       "DTSTART;VALUE=DATE:20261120\r\nDTEND;VALUE=DATE:20261121\r\n"
       "BEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:Reminder\r\nTRIGGER:PT9H\r\nEND:VALARM\r\n"
       "END:VEVENT\r\nEND:VCALENDAR\r\n")


class IcsTests(unittest.TestCase):
    def test_parse(self):
        t = icloud.parse_event(ICS)
        self.assertEqual(t["title"], "Buy milk, eggs")
        self.assertEqual(t["notes"], "line one\nlinetwo")  # not the alarm's DESCRIPTION
        self.assertEqual(t["due"], "2026-11-20")
        self.assertFalse(t["done"])

    def test_datetime_due(self):
        t = icloud.parse_event(ICS.replace("DTSTART;VALUE=DATE:20261120", "DTSTART:20261120T170000Z"))
        self.assertEqual(t["due"], "2026-11-20T17:00:00Z")

    def test_build_all_day(self):
        ics = icloud.build_event("A; b, c\nd", "2026-12-31", "n")
        self.assertIn("DTSTART;VALUE=DATE:20261231", ics)
        self.assertIn("DTEND;VALUE=DATE:20270101", ics)
        self.assertIn("TRIGGER:PT9H", ics)
        t = icloud.parse_event(ics)
        self.assertEqual(t["title"], "A; b, c\nd")
        self.assertEqual(t["due"], "2026-12-31")
        self.assertTrue(t["uid"].startswith("reminders-"))

    def test_build_with_time(self):
        import datetime as dt
        ics = icloud.build_event("Call", "2026-12-01T17:30", "")
        utc = dt.datetime(2026, 12, 1, 17, 30).astimezone(dt.timezone.utc)
        end = utc + dt.timedelta(minutes=15)
        self.assertIn(f"DTSTART:{utc:%Y%m%dT%H%M%SZ}", ics)
        self.assertIn(f"DTEND:{end:%Y%m%dT%H%M%SZ}", ics)
        self.assertIn("TRIGGER:PT0S", ics)
        t = icloud.parse_event(ics)
        self.assertEqual(t["due"], utc.strftime("%Y-%m-%dT%H:%M:%SZ"))
        self.assertEqual(t["notes"], "")

    def test_set_status(self):
        done = icloud.set_status(ICS, True)
        t = icloud.parse_event(done)
        self.assertTrue(t["done"])
        self.assertEqual(t["title"], "Buy milk, eggs")
        self.assertIn("SUMMARY:✓ Buy milk", done)
        self.assertNotIn("VALARM", done)
        self.assertIn("DESCRIPTION:line one", done)
        self.assertEqual(icloud.set_status(done, True), done)  # no double tick
        self.assertFalse(icloud.parse_event(icloud.set_status(done, False))["done"])


def serve(handler):
    srv = ThreadingHTTPServer(("127.0.0.1", 0), handler)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    return srv


class MockGoogle(BaseHTTPRequestHandler):
    log = []

    def log_message(self, *a):
        pass

    def _reply(self, obj, status=200):
        raw = json.dumps(obj).encode()
        self.send_response(status)
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def _body(self):
        n = int(self.headers.get("Content-Length") or 0)
        return self.rfile.read(n)

    def do_POST(self):
        body = self._body()
        if self.path == "/token":
            return self._reply({"access_token": "AT", "expires_in": 3600, "refresh_token": "RT"})
        MockGoogle.log.append(("POST", self.path, json.loads(body)))
        self._reply({})

    def do_PATCH(self):
        MockGoogle.log.append(("PATCH", self.path, json.loads(self._body())))
        self._reply({})

    def do_GET(self):
        if self.headers.get("Authorization") != "Bearer AT":
            return self._reply({"error": {"message": "bad token"}}, 401)
        if self.path.startswith("/users/@me/lists"):
            return self._reply({"items": [{"id": "L1", "title": "My Tasks"}]})
        if self.path.startswith("/lists/L1/tasks"):
            return self._reply({"items": [
                {"id": "t1", "title": "Write essay", "due": "2026-11-18T00:00:00.000Z"},
                {"id": "t2", "title": "Old", "status": "completed"}]})
        self._reply({}, 404)


class GoogleTests(unittest.TestCase):
    def setUp(self):
        self.srv = serve(MockGoogle)
        base = f"http://127.0.0.1:{self.srv.server_address[1]}"
        google.API, google.TOKEN_URL = base, base + "/token"
        self.cfg = {"google": {"client_id": "c", "client_secret": "s"}}
        MockGoogle.log.clear()

    def tearDown(self):
        self.srv.shutdown()

    def test_flow(self):
        link, state, verifier = google.start_auth(self.cfg, "http://127.0.0.1:1/cb")
        self.assertIn("code_challenge_method=S256", link)
        google.finish_auth(self.cfg, "code", verifier, "http://127.0.0.1:1/cb")
        self.assertTrue(google.connected(self.cfg))
        lists, tasks = google.fetch(self.cfg)
        self.assertEqual([t["title"] for t in tasks], ["Write essay"])
        self.assertEqual(tasks[0]["due"], "2026-11-18")
        google.add(self.cfg, "L1", "New", "2026-12-01T17:30", "")
        google.set_done(self.cfg, "L1", "t1", True)
        self.assertEqual(MockGoogle.log[0][2]["due"], "2026-12-01T00:00:00.000Z")
        self.assertEqual(MockGoogle.log[1][2], {"status": "completed"})


PRINCIPAL = '<d:multistatus xmlns:d="DAV:"><d:response><d:href>/</d:href><d:propstat><d:prop><d:current-user-principal><d:href>/123/principal/</d:href></d:current-user-principal></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>'
HOME = '<d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:response><d:href>/123/principal/</d:href><d:propstat><d:prop><c:calendar-home-set><d:href>/123/calendars/</d:href></c:calendar-home-set></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>'
LISTS = '<d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:response><d:href>/123/calendars/</d:href><d:propstat><d:prop><d:displayname>root</d:displayname></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response><d:response><d:href>/123/calendars/work/</d:href><d:propstat><d:prop><d:displayname>Work</d:displayname><c:supported-calendar-component-set><c:comp name="VTODO"/></c:supported-calendar-component-set></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response><d:response><d:href>/123/calendars/cal/</d:href><d:propstat><d:prop><d:displayname>Events</d:displayname><c:supported-calendar-component-set><c:comp name="VEVENT"/></c:supported-calendar-component-set></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>'


def report():
    done = ICS.replace("Buy milk", "✓ Done thing")
    own = ICS.replace("UID:reminders-abc", "UID:someone-else").replace("Buy milk", "Dentist")
    item = lambda h, ics: (f'<d:response><d:href>{h}</d:href><d:propstat><d:prop><c:calendar-data>'
                           f'{ics}</c:calendar-data></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>')
    return ('<d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">'
            + item("/123/calendars/cal/a.ics", ICS) + item("/123/calendars/cal/b.ics", done)
            + item("/123/calendars/cal/c.ics", own) + "</d:multistatus>")


class MockDav(BaseHTTPRequestHandler):
    puts = []

    def log_message(self, *a):
        pass

    def _reply(self, status, body=b"", headers=None):
        if isinstance(body, str):
            body = body.encode()
        self.send_response(status)
        for k, v in (headers or {}).items():
            self.send_header(k, v)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def _read(self):
        return self.rfile.read(int(self.headers.get("Content-Length") or 0))

    def _auth(self):
        if not self.headers.get("Authorization", "").startswith("Basic "):
            self._reply(401)
            return False
        return True

    def do_PROPFIND(self):
        self._read()
        if not self._auth():
            return
        if self.path == "/":
            return self._reply(207, PRINCIPAL)
        if self.path == "/123/principal/":
            return self._reply(207, HOME)
        self._reply(207, LISTS)

    def do_REPORT(self):
        self._read()
        if self._auth():
            self._reply(207, report())

    def do_GET(self):
        if self._auth():
            ics = ICS.replace("reminders-abc", "someone-else") if self.path.endswith("c.ics") else ICS
            self._reply(200, ics, {"ETag": '"e1"'})

    def do_PUT(self):
        MockDav.puts.append((self.path, self._read().decode(), self.headers.get("If-Match")))
        self._reply(201)


class IcloudTests(unittest.TestCase):
    def setUp(self):
        self.srv = serve(MockDav)
        icloud.BASE = f"http://127.0.0.1:{self.srv.server_address[1]}/"
        icloud.ALLOWED_HOST_SUFFIXES = ("127.0.0.1",)
        icloud._home_cache.clear()
        MockDav.puts.clear()
        self.cfg = {"icloud": {"apple_id": "a@b.c", "app_password": "pw"}}

    def tearDown(self):
        self.srv.shutdown()

    def test_fetch_add_done(self):
        lists, tasks = icloud.fetch(self.cfg)
        self.assertEqual([l["name"] for l in lists], ["Events"])
        self.assertEqual([t["title"] for t in tasks], ["Buy milk, eggs"])  # not done, not foreign
        icloud.add(self.cfg, lists[0]["id"], "New", "2026-12-01", "")
        self.assertTrue(MockDav.puts[0][0].startswith("/123/calendars/cal/reminders-"))
        self.assertIn("BEGIN:VEVENT", MockDav.puts[0][1])
        icloud.set_done(self.cfg, lists[0]["id"], tasks[0]["id"], True)
        path, body, if_match = MockDav.puts[1]
        self.assertIn("SUMMARY:✓ Buy milk", body)
        self.assertEqual(if_match, '"e1"')

    def test_needs_date_and_own_event(self):
        lists, _ = icloud.fetch(self.cfg)
        with self.assertRaises(AppError):
            icloud.add(self.cfg, lists[0]["id"], "No date", "", "")
        with self.assertRaises(AppError):
            icloud.set_done(self.cfg, lists[0]["id"], lists[0]["id"] + "c.ics", True)
        self.assertEqual(MockDav.puts, [])

    def test_blocks_foreign_host(self):
        with self.assertRaises(AppError):
            icloud.add(self.cfg, "https://evil.example/x/", "t", "", "")

    def test_bad_login(self):
        self.cfg["icloud"] = {"apple_id": "", "app_password": ""}
        self.assertFalse(icloud.connected(self.cfg))


class FakeSource:
    def __init__(self):
        self.added = []

    def connected(self, cfg):
        return True

    def fetch(self, cfg):
        return ([{"id": "l", "name": "L"}],
                [{"source": "fake", "list_id": "l", "list_name": "L", "id": "1",
                  "title": "b", "notes": "", "due": None, "done": False},
                 {"source": "fake", "list_id": "l", "list_name": "L", "id": "2",
                  "title": "a", "notes": "", "due": "2026-01-01", "done": False}])

    def add(self, cfg, list_id, title, due, notes):
        self.added.append((list_id, title, due))

    def set_done(self, *a):
        pass


class ApiTests(unittest.TestCase):
    def setUp(self):
        self.fake = FakeSource()
        server.SOURCES = {"fake": self.fake}
        self.srv = server.make_server(0)
        threading.Thread(target=self.srv.serve_forever, daemon=True).start()
        self.port = self.srv.server_address[1]

    def tearDown(self):
        self.srv.shutdown()

    def call(self, path, body=None, headers=None, host=None):
        h = {"Host": host or f"127.0.0.1:{self.port}"}
        h.update(headers or {})
        data = None
        if body is not None:
            data = json.dumps(body).encode()
            h.setdefault("Content-Type", "application/json")
        req = urllib.request.Request(f"http://127.0.0.1:{self.port}{path}", data=data, headers=h)
        try:
            with urllib.request.urlopen(req) as r:
                return r.status, r.read()
        except urllib.error.HTTPError as e:
            return e.code, e.read()

    def test_tasks_sorted_and_page(self):
        status, raw = self.call("/api/tasks")
        titles = [t["title"] for t in json.loads(raw)["tasks"]]
        self.assertEqual(titles, ["a", "b"])
        self.assertEqual(self.call("/")[0], 200)

    def test_rejects_bad_host(self):
        self.assertEqual(self.call("/api/tasks", host="evil.com")[0], 403)

    def test_post_needs_header(self):
        body = {"source": "fake", "list_id": "l", "title": "x"}
        self.assertEqual(self.call("/api/tasks", body)[0], 400)
        self.assertEqual(self.call("/api/tasks", body, {"X-Reminders": "1"})[0], 200)
        self.assertEqual(self.fake.added, [("l", "x", "")])

    def test_validation(self):
        h = {"X-Reminders": "1"}
        self.assertEqual(self.call("/api/tasks", {"source": "fake", "title": " "}, h)[0], 400)
        self.assertEqual(self.call("/api/tasks", {"source": "fake", "title": "x", "due": "tomorrow"}, h)[0], 400)
        self.assertEqual(self.call("/api/tasks", {"source": "nope", "title": "x"}, h)[0], 400)
        for bad in ("2026-12-01T25:00", "2026-02-30", "2026-12-01T17:30:00"):
            self.assertEqual(self.call("/api/tasks", {"source": "fake", "title": "x", "due": bad}, h)[0], 400)
        self.assertEqual(self.call("/api/tasks", {"source": "fake", "list_id": "l", "title": "x",
                                                  "due": "2026-12-01T17:30"}, h)[0], 200)
        self.assertEqual(self.fake.added[-1], ("l", "x", "2026-12-01T17:30"))

    def test_state_hides_secrets(self):
        config.save({"google": {"client_id": "id", "client_secret": "SECRET", "refresh_token": "RT"}})
        raw = self.call("/api/state")[1].decode()
        self.assertNotIn("SECRET", raw)
        self.assertNotIn("RT", raw)


if __name__ == "__main__":
    unittest.main()
