"""Tiny HTTP helper around urllib that returns (status, headers, body)."""
import urllib.error
import urllib.request

from . import AppError


def request(method, url, headers=None, body=None, timeout=20):
    req = urllib.request.Request(url, data=body, method=method, headers=headers or {})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.status, resp.headers, resp.read()
    except urllib.error.HTTPError as err:
        return err.code, err.headers, err.read()
    except urllib.error.URLError as err:
        raise AppError(f"Network error: {err.reason}")
    except TimeoutError:
        raise AppError("The request timed out.")
