import http.server
import json
import ssl

class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass
    def do_GET(self):
        self.respond()
    def do_POST(self):
        self.rfile.read(int(self.headers.get("Content-Length", "0")))
        self.respond()
    def do_DELETE(self):
        self.respond()
    def respond(self):
        body = json.dumps({
            "path": self.path, "method": self.command,
            "peer": self.headers.get("X-Forwarded-For"),
            "host": self.headers.get("Host"),
            "forwarded": self.headers.get("Forwarded"),
            "proto": self.headers.get("X-Forwarded-Proto"),
            "cookie": self.headers.get("Cookie"),
            "csrf": self.headers.get("X-CSRF-TOKEN"),
            "authorization": self.headers.get("Authorization"),
            "origin": self.headers.get("Origin"),
            "idempotency": self.headers.get("Idempotency-Key"),
            "apiKey": self.headers.get("X-API-Key"),
            "signature": self.headers.get("X-Agic-Signature"),
            "eventId": self.headers.get("X-Agic-Event-Id"),
            "senderId": self.headers.get("Rystem-Sender-Id"),
            "from": self.headers.get("Rystem-From"),
            "fileName": self.headers.get("Rystem-File-Name"),
            "digest": self.headers.get("Rystem-Content-SHA256"),
            "length": int(self.headers.get("Content-Length", "0"))
        }).encode()
        # A refusal of the application, with or without saying when to try again.
        self.send_response(int(self.headers.get("X-Mock-Status") or 200))
        if self.headers.get("X-Mock-Retry-After"):
            self.send_header("Retry-After", self.headers.get("X-Mock-Retry-After"))
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Set-Cookie", "synthetic=ignored")
        # Conflicting copies of edge-owned headers: the edge must hide them.
        for name in ("Strict-Transport-Security", "Content-Security-Policy", "Permissions-Policy",
                     "Cross-Origin-Opener-Policy", "Cross-Origin-Resource-Policy", "X-Content-Type-Options",
                     "X-Frame-Options", "Referrer-Policy", "Cache-Control"):
            self.send_header(name, "synthetic-upstream")
        self.end_headers()
        self.wfile.write(body)

server = http.server.ThreadingHTTPServer(("0.0.0.0", 8443), Handler)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain("/tls/upstream.crt", "/tls/upstream.key")
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()
