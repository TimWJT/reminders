"""Local settings file. Lives in the home folder, never in the repo."""
import json
import os
from pathlib import Path

from . import NAME


def config_path():
    home = os.environ.get("REMINDERS_HOME")
    base = Path(home) if home else Path.home() / f".{NAME}"
    return base / "config.json"


def load():
    try:
        return json.loads(config_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}


def save(cfg):
    path = config_path()
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(cfg, indent=2), encoding="utf-8")
    try:
        os.chmod(tmp, 0o600)
    except OSError:
        pass
    os.replace(tmp, path)
