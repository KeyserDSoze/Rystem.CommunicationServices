#!/usr/bin/env python3
"""Loopback static server for the built portal, with the response headers of the admin edge."""
import http.server
import re
import sys
from pathlib import Path

FRONTEND = Path(__file__).resolve().parents[1]
CONFIG = FRONTEND.parents[1] / "deploy/nginx/admin-nginx.conf"
HEADERS = re.findall(r'^\s*add_header\s+(\S+)\s+"([^"]*)"\s+always;', CONFIG.read_text(encoding="utf-8"), re.MULTILINE)

class Handler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *args, **kwargs):
        super().__init__(*args, directory=str(FRONTEND / "dist"), **kwargs)

    # As the public edge of the mail settings page does.
    def translate_path(self, path):
        return super().translate_path("/index.html" if path.split("?")[0] == "/user" else path)

    def end_headers(self):
        for name, value in HEADERS:
            self.send_header(name, value)
        super().end_headers()

if __name__ == "__main__":
    if not HEADERS:
        sys.exit("No edge headers found in " + str(CONFIG))
    http.server.ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
