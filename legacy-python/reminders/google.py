"""Google Tasks over the REST API, with the OAuth loopback + PKCE flow."""
import base64
import hashlib
import json
import secrets
import time
import urllib.parse

from . import AppError, config, net

AUTH_URL = "https://accounts.google.com/o/oauth2/v2/auth"
TOKEN_URL = "https://oauth2.googleapis.com/token"
API = "https://tasks.googleapis.com/tasks/v1"
SCOPE = "https://www.googleapis.com/auth/tasks"


def configured(cfg):
    g = cfg.get("google") or {}
    return bool(g.get("client_id") and g.get("client_secret"))


def connected(cfg):
    return bool((cfg.get("google") or {}).get("refresh_token"))


def start_auth(cfg, redirect_uri):
    if not configured(cfg):
        raise AppError("Save your Google client ID and secret first.")
    verifier = secrets.token_urlsafe(64)
    digest = hashlib.sha256(verifier.encode()).digest()
    challenge = base64.urlsafe_b64encode(digest).rstrip(b"=").decode()
    state = secrets.token_urlsafe(16)
    query = {
        "client_id": cfg["google"]["client_id"],
        "redirect_uri": redirect_uri,
        "response_type": "code",
        "scope": SCOPE,
        "access_type": "offline",
        "prompt": "consent",
        "code_challenge": challenge,
        "code_challenge_method": "S256",
        "state": state,
    }
    return AUTH_URL + "?" + urllib.parse.urlencode(query), state, verifier


def _token_request(cfg, fields):
    g = cfg["google"]
    fields = dict(fields, client_id=g["client_id"], client_secret=g["client_secret"])
    status, _, data = net.request(
        "POST", TOKEN_URL,
        {"Content-Type": "application/x-www-form-urlencoded"},
        urllib.parse.urlencode(fields).encode(),
    )
    try:
        payload = json.loads(data)
    except ValueError:
        payload = {}
    if status != 200:
        raise AppError("Google sign-in failed: "
                       + str(payload.get("error_description") or payload.get("error") or status))
    return payload


def finish_auth(cfg, code, verifier, redirect_uri):
    payload = _token_request(cfg, {
        "grant_type": "authorization_code",
        "code": code,
        "code_verifier": verifier,
        "redirect_uri": redirect_uri,
    })
    if not payload.get("refresh_token"):
        raise AppError("Google did not return a refresh token. Try connecting again.")
    g = cfg["google"]
    g["refresh_token"] = payload["refresh_token"]
    g["access_token"] = payload["access_token"]
    g["expires_at"] = time.time() + payload.get("expires_in", 3600) - 60
    config.save(cfg)


def _access_token(cfg):
    g = cfg.get("google") or {}
    if not g.get("refresh_token"):
        raise AppError("Google is not connected.")
    if g.get("access_token") and time.time() < g.get("expires_at", 0):
        return g["access_token"]
    payload = _token_request(cfg, {
        "grant_type": "refresh_token", "refresh_token": g["refresh_token"]})
    g["access_token"] = payload["access_token"]
    g["expires_at"] = time.time() + payload.get("expires_in", 3600) - 60
    config.save(cfg)
    return g["access_token"]


def _api(cfg, method, path, params=None, body=None):
    url = API + path
    if params:
        url += "?" + urllib.parse.urlencode(params)
    headers = {"Authorization": "Bearer " + _access_token(cfg)}
    data = None
    if body is not None:
        headers["Content-Type"] = "application/json"
        data = json.dumps(body).encode()
    status, _, raw = net.request(method, url, headers, data)
    if status >= 400:
        try:
            msg = json.loads(raw)["error"]["message"]
        except (ValueError, KeyError, TypeError):
            msg = f"HTTP {status}"
        raise AppError("Google Tasks: " + msg)
    return json.loads(raw) if raw else {}


def _quote(value):
    return urllib.parse.quote(value, safe="")


def fetch(cfg):
    lists, tasks = [], []
    page = None
    while True:
        params = {"maxResults": 100}
        if page:
            params["pageToken"] = page
        data = _api(cfg, "GET", "/users/@me/lists", params)
        for item in data.get("items", []):
            lists.append({"id": item["id"], "name": item.get("title", "Tasks")})
        page = data.get("nextPageToken")
        if not page:
            break
    for lst in lists:
        page = None
        while True:
            params = {"maxResults": 100, "showCompleted": "false", "showHidden": "false"}
            if page:
                params["pageToken"] = page
            data = _api(cfg, "GET", f"/lists/{_quote(lst['id'])}/tasks", params)
            for item in data.get("items", []):
                if item.get("status") == "completed" or not item.get("title"):
                    continue
                tasks.append({
                    "source": "google",
                    "list_id": lst["id"],
                    "list_name": lst["name"],
                    "id": item["id"],
                    "title": item["title"],
                    "notes": item.get("notes", ""),
                    "due": (item.get("due") or "")[:10] or None,
                    "done": False,
                })
            page = data.get("nextPageToken")
            if not page:
                break
    return lists, tasks


def add(cfg, list_id, title, due, notes):
    body = {"title": title}
    if notes:
        body["notes"] = notes
    if due:
        # The Tasks API keeps only the date and throws any time away.
        body["due"] = due[:10] + "T00:00:00.000Z"
    _api(cfg, "POST", f"/lists/{_quote(list_id)}/tasks", body=body)


def set_done(cfg, list_id, task_id, done):
    body = ({"status": "completed"} if done
            else {"status": "needsAction", "completed": None})
    _api(cfg, "PATCH", f"/lists/{_quote(list_id)}/tasks/{_quote(task_id)}", body=body)
