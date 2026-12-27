"""A customer's application that receives webhooks (003), for the local stack only.

    webhook_receiver.py --cert FILE --key FILE [--verifier FILE] [--port 8443]

Every POST outside /test is checked with the verification script a customer can copy
(tools/webhooks/verify-signature.py) and kept in memory. The tester, under /test: PUT /test/application with
{"secrets": [...], "status": 500, "times": 1}, and GET /test/requests. Standard library only.
"""
import argparse
import importlib.util
import json
import socket
import ssl
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

DEFAULT_VERIFIER = Path(__file__).resolve().parents[1] / "webhooks" / "verify-signature.py"
MAXIMUM_BODY = 65536
KEPT = 200


class Application:
    def __init__(self, verifier, clock=time.time):
        self.verifier, self.clock = verifier, clock
        self.secrets, self.status, self.times = [], 200, 0
        self.kept = []
        self.lock = threading.Lock()

    def configure(self, secrets=None, status=None, times=1):
        with self.lock:
            if secrets is not None:
                self.secrets = list(secrets)
            if status is not None:
                self.status, self.times = int(status), int(times)

    def receive(self, path, headers, body):
        headers = {name.lower(): value for name, value in headers.items()}
        identifier = headers.get("webhook-id")
        with self.lock:
            refused = self.verifier.verify(self.secrets, identifier, headers.get("webhook-timestamp"),
                                           headers.get("webhook-signature"), body, self.clock())
            answered = 401
            if refused is None:
                answered = self.status if self.times > 0 else 200
                self.times = max(0, self.times - 1)
            try:
                document = json.loads(body)
            except ValueError:
                document = None
            self.kept.append({"path": path, "id": identifier, "refused": refused, "answered": answered,
                              "type": document.get("type") if isinstance(document, dict) else None, "body": document})
            del self.kept[:-KEPT]
        return answered

    def requests(self):
        with self.lock:
            return list(self.kept)


def handler(application):
    class Handler(BaseHTTPRequestHandler):
        def answer(self, status, content=None):
            body = b"" if content is None else json.dumps(content).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def read(self):
            length = int(self.headers.get("Content-Length") or 0)
            if not 0 <= length <= MAXIMUM_BODY:
                raise ValueError("too long")
            return self.rfile.read(length)

        def do_GET(self):
            if self.path == "/test/health":
                self.answer(200, {"ready": True})
            elif self.path == "/test/requests":
                self.answer(200, application.requests())
            else:
                self.answer(404)

        def do_PUT(self):
            if self.path != "/test/application":
                return self.answer(404)
            application.configure(**json.loads(self.read()))
            self.answer(200, {})

        def do_POST(self):
            try:
                body = self.read()
            except ValueError:
                return self.answer(413)
            self.answer(application.receive(self.path, self.headers, body))

        def log_message(self, *arguments):
            pass

    return Handler


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--cert", required=True)
    parser.add_argument("--key", required=True)
    parser.add_argument("--verifier", type=Path, default=DEFAULT_VERIFIER)
    parser.add_argument("--port", type=int, default=8443)
    options = parser.parse_args(arguments)
    specification = importlib.util.spec_from_file_location("verify_signature", options.verifier)
    verifier = importlib.util.module_from_spec(specification)
    specification.loader.exec_module(verifier)

    server = ThreadingHTTPServer(("0.0.0.0", options.port), handler(Application(verifier)))
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(options.cert, options.key)
    # The handshake happens in the thread of each connection, so a silent client holds up nobody.
    server.socket = context.wrap_socket(server.socket, server_side=True, do_handshake_on_connect=False)
    server.serve_forever()


if __name__ == "__main__":
    main()
