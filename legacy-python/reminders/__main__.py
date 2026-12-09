import argparse
import threading
import webbrowser

from . import NAME, __version__
from .server import make_server


def main():
    parser = argparse.ArgumentParser(prog=NAME, description=__doc__)
    parser.add_argument("--port", type=int, default=8765)
    parser.add_argument("--no-browser", action="store_true")
    parser.add_argument("--version", action="version", version=__version__)
    args = parser.parse_args()
    try:
        server = make_server(args.port)
    except OSError:
        raise SystemExit(f"Port {args.port} is busy. Try --port 8766.")
    url = f"http://127.0.0.1:{args.port}/"
    print(f"{NAME} running at {url}  (Ctrl+C to stop)")
    if not args.no_browser:
        threading.Timer(0.5, webbrowser.open, args=(url,)).start()
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
