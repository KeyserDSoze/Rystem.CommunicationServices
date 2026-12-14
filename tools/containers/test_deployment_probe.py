import http.server
from pathlib import Path
import ssl
import subprocess
import sys
import tempfile
import threading
import unittest

SCRIPT = Path(__file__).with_name("verify-deployment.py")

class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass
    def do_GET(self):
        if self.server.mode == "redirect":
            self.send_response(302)
            self.send_header("Location", "https://localhost:1/")
            body = b""
        elif self.server.mode == "backend":
            if self.path == "/api/health":
                self.send_response(200)
                body = b"Healthy"
            elif self.path == "/api/ready":
                self.send_response(200)
                body = b'{"ready":true}'
                self.send_header("Cache-Control", "no-store")
            else:
                self.send_response(404)
                body = b""
        elif self.server.mode in ("admin", "admin-unsafe"):
            if self.path == "/":
                self.send_response(200)
                self.send_header("Content-Type","text/html")
                self.send_header("X-Content-Type-Options","nosniff")
                self.send_header("X-Frame-Options","DENY")
                self.send_header("Referrer-Policy","no-referrer")
                body = b'<link href="/pwa/manifest.webmanifest"><script src="/pwa/register.js"></script>'
            elif self.path == "/pwa/manifest.webmanifest":
                self.send_response(200)
                self.send_header("Content-Type","application/manifest+json")
                body = b'{"id":"/","scope":"/","start_url":"/","display":"standalone"}'
            elif self.path == "/sw.js":
                self.send_response(200)
                self.send_header("Content-Type","application/javascript")
                body = b'// synthetic worker'
            elif self.path in ("/api/admin/auth/me","/api/admin/profile","/api/admin/organizations/current"):
                self.send_response(200 if self.server.mode=="admin-unsafe" else 401)
                body = b""
            elif "%" in self.path or "?" in self.path:
                self.send_response(400)
                body = b""
            else:
                self.send_response(404)
                body = b""
            self.send_header("Cache-Control","no-store")
        else:
            if self.path.startswith("/api/email/messages/"):
                self.send_response(401)
                self.send_header("Cache-Control", "no-store")
                self.send_header("WWW-Authenticate", "Bearer")
            else:
                self.send_response(404)
            body = b""
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

class DeploymentProbeTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        self.cert, key = root / "cert.pem", root / "key.pem"
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048",
                        "-nodes", "-days", "1", "-subj", "/CN=localhost",
                        "-addext", "subjectAltName=DNS:localhost",
                        "-addext", "basicConstraints=critical,CA:TRUE",
                        "-keyout", str(key), "-out", str(self.cert)],
                       check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(self.cert, key)
        self.servers = []
        for mode in ("backend", "edge", "admin"):
            server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
            server.mode = mode
            server.socket = context.wrap_socket(server.socket, server_side=True)
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            self.addCleanup(server.server_close)
            self.addCleanup(thread.join)
            self.addCleanup(server.shutdown)
            self.servers.append(server)
        self.backend, self.edge, self.admin = ["https://localhost:" + str(s.server_port) for s in self.servers]

    def invoke(self, *extra, success=True, backend=None, ca=True):
        args = [sys.executable, str(SCRIPT), "--backend", backend or self.backend]
        if ca:
            args += ["--backend-ca", str(self.cert)]
        result = subprocess.run(args + list(extra), capture_output=True, timeout=15)
        self.assertEqual(result.returncode, 0 if success else 1)
        if success:
            self.assertEqual(result.stderr, b"")
            self.assertIn(b'"databaseReadiness":true', result.stdout)
        else:
            self.assertEqual(result.stdout, b"")
            self.assertEqual(result.stderr, b"TLS deployment acceptance failed; review private configuration.\n")
        return result

    def test_verified_backend_and_edge(self):
        self.invoke()
        result = self.invoke("--edge", self.edge, "--edge-ca", str(self.cert))
        self.assertIn(b'"bearerRequired":true', result.stdout)

    def test_invalid_cert_origin_and_redirect(self):
        self.invoke(success=False, ca=False)
        self.invoke(success=False, backend=self.backend.replace("localhost", "127.0.0.1"))
        self.invoke(success=False, backend=self.backend + "/api/health")
        self.invoke(success=False, backend=self.backend.replace("https:", "http:"))
        self.servers[0].mode = "redirect"
        self.invoke(success=False)

    def test_private_admin_boundary(self):
        result = self.invoke("--admin", self.admin, "--admin-ca", str(self.cert))
        self.assertIn(b'"adminAuthenticationRequired":true', result.stdout)
        self.servers[2].mode = "admin-unsafe"
        self.invoke("--admin", self.admin, "--admin-ca", str(self.cert), success=False)
        self.invoke("--admin", self.backend, "--admin-ca", str(self.cert), success=False)
