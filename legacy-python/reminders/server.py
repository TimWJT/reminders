"""Local web server: serves the page and a small JSON API on 127.0.0.1."""
import datetime
import json
import re
import threading
from concurrent.futures import ThreadPoolExecutor
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

from . import AppError, config, google, icloud

SOURCES = {"google": google, "icloud": icloud}
STATIC = Path(__file__).parent / "static"
MAX_BODY = 64 * 1024
DATE_RE = re.compile(r"\d{4}-\d{2}-\d{2}(T([01]\d|2[0-3]):[0-5]\d)?")

_pending = {}  # OAuth state -> PKCE verifier
_pending_lock = threading.Lock()


def sort_key(task):
    return (task["due"] is None, task["due"] or "", task["title"].lower())


def gather(cfg):
    """Fetch every connected source in parallel. Returns (lists, tasks, errors)."""
    active = {n: m for n, m in SOURCES.items() if m.connected(cfg)}
    lists, tasks, errors = [], [], {}
    if not active:
        return lists, tasks, errors
    with ThreadPoolExecutor(max_workers=len(active)) as pool:
        futures = {n: pool.submit(m.fetch, cfg) for n, m in active.items()}
    for name, fut in futures.items():
        try:
            src_lists, src_tasks = fut.result()
        except AppError as err:
            errors[name] = str(err)
            continue
        except Exception:
            errors[name] = "Something went wrong talking to this service."
            continue
        lists += [dict(item, source=name) for item in src_lists]
        tasks += src_tasks
    tasks.sort(key=sort_key)
    return lists, tasks, errors


def state(cfg):
    ic = cfg.get("icloud") or {}
    g = cfg.get("google") or {}
    return {
        "google": {"configured": google.configured(cfg), "connected": google.connected(cfg),
                   "client_id": g.get("client_id", "")},
        "icloud": {"connected": icloud.connected(cfg), "apple_id": ic.get("apple_id", "")},
    }


class Handler(BaseHTTPRequestHandler):
    server_version = "reminders"

    def log_message(self, *args):
        pass

    # --- helpers ---
    def _port(self):
        return self.server.server_address[1]

    def _host_ok(self):
        return self.headers.get("Host", "") in (
            f"127.0.0.1:{self._port()}", f"localhost:{self._port()}")

    def _send(self, status, body, ctype="application/json", extra=None):
        if isinstance(body, (dict, list)):
            body = json.dumps(body).encode()
        elif isinstance(body, str):
            body = body.encode()
        self.send_response(status)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        for k, v in (extra or {}).items():
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    def _redirect(self, url):
        self._send(302, b"", "text/plain", {"Location": url})

    def _json_body(self):
        if self.headers.get("X-Reminders") != "1":
            raise AppError("Missing request header.")
        length = int(self.headers.get("Content-Length") or 0)
        if length > MAX_BODY:
            raise AppError("Request too large.")
        try:
            data = json.loads(self.rfile.read(length) or b"{}")
        except ValueError:
            raise AppError("Invalid JSON.")
        if not isinstance(data, dict):
            raise AppError("Invalid JSON.")
        return data

    def _guard(self, fn):
        if not self._host_ok():
            return self._send(403, {"error": "Bad host."})
        try:
            fn()
        except AppError as err:
            self._send(400, {"error": str(err)})
        except Exception:
            self._send(500, {"error": "Unexpected error."})

    # --- routes ---
    def do_GET(self):
        self._guard(self._get)

    def do_POST(self):
        self._guard(self._post)

    def _get(self):
        url = urlparse(self.path)
        if url.path == "/":
            html = (STATIC / "index.html").read_bytes()
            return self._send(200, html, "text/html; charset=utf-8",
                              {"Content-Security-Policy":
                               "default-src 'self'; style-src 'self' 'unsafe-inline'; "
                               "script-src 'self' 'unsafe-inline'; frame-ancestors 'none'"})
        if url.path == "/api/state":
            return self._send(200, state(config.load()))
        if url.path == "/api/tasks":
            lists, tasks, errors = gather(config.load())
            return self._send(200, {"lists": lists, "tasks": tasks, "errors": errors})
        if url.path == "/auth/google":
            cfg = config.load()
            link, st, verifier = google.start_auth(cfg, self._redirect_uri())
            with _pending_lock:
                _pending[st] = verifier
            return self._redirect(link)
        if url.path == "/auth/google/callback":
            q = parse_qs(url.query)
            with _pending_lock:
                verifier = _pending.pop((q.get("state") or [""])[0], None)
            if verifier is None or not q.get("code"):
                raise AppError("Google sign-in was cancelled or expired.")
            google.finish_auth(config.load(), q["code"][0], verifier, self._redirect_uri())
            return self._redirect("/")
        self._send(404, {"error": "Not found."})

    def _redirect_uri(self):
        return f"http://127.0.0.1:{self._port()}/auth/google/callback"

    def _post(self):
        path = urlparse(self.path).path
        body = self._json_body()
        cfg = config.load()
        if path == "/api/tasks":
            source = self._source(body)
            title = str(body.get("title", "")).strip()
            if not title:
                raise AppError("Enter a title.")
            due = str(body.get("due") or "")
            if due and not DATE_RE.fullmatch(due):
                raise AppError("Date must look like 2026-12-31 or 2026-12-31T17:00.")
            if due:
                try:
                    datetime.date.fromisoformat(due[:10])
                except ValueError:
                    raise AppError("That date does not exist.")
            SOURCES[source].add(cfg, str(body.get("list_id", "")), title, due,
                                str(body.get("notes", "")).strip())
            return self._send(200, {"ok": True})
        if path == "/api/tasks/done":
            source = self._source(body)
            SOURCES[source].set_done(cfg, str(body.get("list_id", "")),
                                     str(body.get("id", "")), bool(body.get("done", True)))
            return self._send(200, {"ok": True})
        if path == "/api/settings/google":
            cid, secret = str(body.get("client_id", "")).strip(), str(body.get("client_secret", "")).strip()
            if not cid or not secret:
                raise AppError("Enter both the client ID and the client secret.")
            g = cfg.get("google") or {}
            if g.get("client_id") != cid:
                g = {}
            g.update(client_id=cid, client_secret=secret)
            cfg["google"] = g
            config.save(cfg)
            return self._send(200, state(cfg))
        if path == "/api/settings/icloud":
            apple_id = str(body.get("apple_id", "")).strip()
            password = str(body.get("app_password", "")).strip()
            if not apple_id or not password:
                raise AppError("Enter your Apple ID and an app-specific password.")
            cfg["icloud"] = {"apple_id": apple_id, "app_password": password}
            icloud._home_cache.clear()
            try:
                icloud.fetch(cfg)  # check the login works before saving it
            except AppError:
                raise
            config.save(cfg)
            return self._send(200, state(cfg))
        if path == "/api/disconnect":
            source = self._source(body)
            cfg.pop(source, None)
            config.save(cfg)
            return self._send(200, state(cfg))
        self._send(404, {"error": "Not found."})

    @staticmethod
    def _source(body):
        source = body.get("source")
        if source not in SOURCES:
            raise AppError("Unknown service.")
        return source


def make_server(port):
    return ThreadingHTTPServer(("127.0.0.1", port), Handler)
