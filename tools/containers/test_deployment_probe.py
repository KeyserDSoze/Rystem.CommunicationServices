import http.server
import importlib.util
from pathlib import Path
import ssl
import subprocess
import sys
import tempfile
import threading
import unittest

SCRIPT = Path(__file__).with_name("verify-deployment.py")
CSP = ("default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; "
       "font-src 'self'; connect-src 'self'; manifest-src 'self'; worker-src 'self'; base-uri 'none'; "
       "form-action 'none'; frame-ancestors 'none'; object-src 'none'")
EDGE_HEADERS = {"admin": {"Strict-Transport-Security": "max-age=31536000", "Content-Security-Policy": CSP},
                "edge": {"Strict-Transport-Security": "max-age=31536000", "X-Content-Type-Options": "nosniff"}}

class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass
    def end_headers(self):
        # Edge-owned headers. Tests override or repeat them to simulate a bad deployment.
        kind = "admin" if self.server.mode.startswith("admin") else self.server.mode
        headers = dict(EDGE_HEADERS.get(kind, {}))
        headers.update(getattr(self.server, "edge_headers", {}))
        for name, values in headers.items():
            for value in (values if isinstance(values, list) else [values]):
                if value is not None:
                    self.send_header(name, value)
        super().end_headers()
    def do_GET(self):
        if self.server.mode == "redirect":
            self.send_response(302)
            self.send_header("Location", "https://localhost:1/")
            body = b""
        elif self.server.mode in ("proxy","proxy-invalid","proxy-refused","proxy-unsafe"):
            if self.path == "/api/health":
                self.send_response(200)
                body = b"Healthy"
            elif self.path == "/api/ready":
                refused=self.server.mode=="proxy-refused"
                self.send_response(400 if refused else 200)
                self.send_header("Cache-Control","no-store")
                body = (b'{"ready":false}' if refused else
                        b'{"ready":true,"proxyTransportVerified":1}' if self.server.mode=="proxy-invalid"
                        else b'{"ready":true,"proxyTransportVerified":true}')
            elif self.server.mode == "proxy-unsafe" and self.path.startswith("/api/admin/"):
                self.send_response(401)
                body = b""
            else:
                self.send_response(404)
                body = b""
        elif self.server.mode in ("keyring","keyring-invalid","keyring-unsafe"):
            if self.path == "/api/health":
                self.send_response(200)
                body = b"Healthy"
            elif self.path == "/api/ready":
                self.send_response(200)
                self.send_header("Cache-Control","no-store")
                body = (b'{"ready":true,"keyRingStartupVerified":1}' if self.server.mode == "keyring-invalid"
                        else b'{"ready":true,"keyRingStartupVerified":true}')
            elif self.server.mode == "keyring-unsafe" and self.path.startswith("/api/admin/"):
                self.send_response(401)
                body = b""
            else:
                self.send_response(404)
                body = b""
        elif self.server.mode in ("health-only","health-only-unsafe"):
            if self.path == "/api/health":
                self.send_response(200)
                body = b"Healthy"
            elif self.path == "/api/ready":
                self.send_response(503)
                self.send_header("Cache-Control","no-store")
                body = b'{"ready":false}'
            elif self.server.mode == "health-only-unsafe" and self.path.startswith("/api/admin/"):
                self.send_response(401)
                body = b""
            else:
                self.send_response(404)
                body = b""
        elif self.server.mode in ("backend", "email-backend", "email-backend-unsafe", "backend-unsafe"):
            if self.path == "/api/health":
                self.send_response(200)
                body = b"Healthy"
            elif self.path == "/api/ready":
                self.send_response(200)
                body = b'{"ready":true}'
                self.send_header("Cache-Control", "no-store")
            elif self.path.startswith("/api/email/messages/") and self.server.mode in ("email-backend", "email-backend-unsafe", "backend-unsafe"):
                self.send_response(401)
                self.send_header("Cache-Control", "no-store")
                self.send_header("WWW-Authenticate", "Bearer")
                body = b""
            elif self.path.startswith("/api/admin/") and self.server.mode == "email-backend-unsafe":
                self.send_response(401)
                body = b""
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
        if self.path == "/api/ready" and hasattr(self.server, "readiness_override"):
            body = self.server.readiness_override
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
        for mode in ("backend", "edge", "admin", "email-backend"):
            server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
            server.mode = mode
            server.socket = context.wrap_socket(server.socket, server_side=True)
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            self.addCleanup(server.server_close)
            self.addCleanup(thread.join)
            self.addCleanup(server.shutdown)
            self.servers.append(server)
        self.backend, self.edge, self.admin, self.email_backend = ["https://localhost:" + str(s.server_port) for s in self.servers]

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

    def test_admin_origin_requires_hsts_and_restrictive_policy_once(self):
        args = ("--admin", self.admin, "--admin-ca", str(self.cert))
        self.invoke(*args)
        cases = {
            "hsts missing": {"Strict-Transport-Security": None},
            "hsts short": {"Strict-Transport-Security": "max-age=60"},
            "hsts repeated": {"Strict-Transport-Security": ["max-age=31536000", "max-age=31536000"]},
            "policy missing": {"Content-Security-Policy": None},
            "policy repeated": {"Content-Security-Policy": [CSP, CSP]},
            "inline script": {"Content-Security-Policy": CSP.replace("script-src 'self'", "script-src 'self' 'unsafe-inline'")},
            "eval": {"Content-Security-Policy": CSP.replace("script-src 'self'", "script-src 'self' 'unsafe-eval'")},
            "external origin": {"Content-Security-Policy": CSP.replace("connect-src 'self'", "connect-src *")},
            "open default": {"Content-Security-Policy": CSP.replace("default-src 'none'", "default-src 'self' https:")},
            "framing": {"Content-Security-Policy": CSP.replace("frame-ancestors 'none'; ", "")},
            "element override": {"Content-Security-Policy": CSP + "; script-src-elem *"},
        }
        for name, headers in cases.items():
            self.servers[2].edge_headers = headers
            with self.subTest(name=name):
                self.invoke(*args, success=False)

    def test_public_edge_requires_hsts_and_nosniff(self):
        args = ("--edge", self.edge, "--edge-ca", str(self.cert))
        self.invoke(*args)
        for name in ("Strict-Transport-Security", "X-Content-Type-Options"):
            self.servers[1].edge_headers = {name: None}
            with self.subTest(name=name):
                self.invoke(*args, success=False)

    def test_isolated_email_backend_and_route_denial(self):
        args = ("--email-backend", self.email_backend, "--email-backend-ca", str(self.cert))
        result = self.invoke(*args, "--edge", self.edge, "--edge-ca", str(self.cert))
        self.assertIn(b'"splitBackendRoutes":true', result.stdout)
        self.assertIn(b'"emailBackendBearerRequired":true', result.stdout)
        self.servers[3].mode = "email-backend-unsafe"
        self.invoke(*args, success=False)
        self.servers[3].mode = "email-backend"
        self.servers[0].mode = "backend-unsafe"
        self.invoke(*args, success=False)

    def test_duplicate_origins_and_missing_email_backend(self):
        self.invoke("--email-backend", self.backend, success=False)
        self.invoke("--email-backend-ca", str(self.cert), success=False)
        self.invoke("--edge", self.edge, "--email-backend", self.edge, success=False)

    def test_app_service_health_only_checks_and_no_readiness_claim(self):
        spec=importlib.util.spec_from_file_location("deployment_probe",SCRIPT)
        module=importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        context=ssl.create_default_context(cafile=str(self.cert))
        target=module.origin(self.backend)
        self.servers[0].mode="health-only"
        result=module.verify_health_only(target,context)
        self.assertTrue(result["liveness"])
        self.assertFalse(result["databaseReadiness"])
        self.assertFalse(result["privateNetworkVerified"])
        self.servers[0].mode="health-only-unsafe"
        with self.assertRaises(ValueError):
            module.verify_health_only(target,context)
        self.servers[0].mode="backend"
        with self.assertRaises(ValueError):
            module.verify_health_only(target,context)

    def test_app_service_host_and_mixed_mode_refusal(self):
        spec=importlib.util.spec_from_file_location("deployment_probe",SCRIPT)
        module=importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        self.assertEqual(("rystem-health.azurewebsites.net",443),
                         module.app_service_target("rystem-health.azurewebsites.net"))
        self.assertEqual(("rystem-health-abc.westeurope.azurewebsites.net",443),
                         module.app_service_target("rystem-health-abc.westeurope.azurewebsites.net"))
        for host in ("https://rystem-health.azurewebsites.net","rystem-health.scm.azurewebsites.net",
                     "rystem-health.privatelink.azurewebsites.net","rystem-health.azurewebsites.net:443",
                     "rystem-health.azurewebsites.net.example.org","localhost"):
            with self.subTest(host=host),self.assertRaises(ValueError):
                module.app_service_target(host)
        result=subprocess.run([sys.executable,str(SCRIPT),"--app-service-host","rystem-health.azurewebsites.net",
                               "--backend-ca",str(self.cert)],capture_output=True,timeout=10)
        self.assertEqual(1,result.returncode)
        self.assertEqual(b"",result.stdout)

    def test_database_check_requires_ready_and_denies_application_routes(self):
        spec=importlib.util.spec_from_file_location("deployment_probe",SCRIPT)
        module=importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        context=ssl.create_default_context(cafile=str(self.cert))
        target=module.origin(self.backend)
        self.servers[0].mode="backend"
        report=module.verify_acceptance(target,context,"DatabaseCheck")
        self.assertTrue(report["databaseReadiness"])
        self.assertEqual("DatabaseCheck",report["expectedProfile"])
        self.assertFalse(report["privateNetworkVerified"])
        for mode in ("health-only","email-backend-unsafe","backend-unsafe"):
            self.servers[0].mode=mode
            with self.subTest(mode=mode),self.assertRaises(ValueError):
                module.verify_acceptance(target,context,"DatabaseCheck")
        self.invoke("--app-service-profile","DatabaseCheck",success=False)

    def test_keyring_startup_is_not_database_readiness(self):
        spec=importlib.util.spec_from_file_location("deployment_probe",SCRIPT)
        module=importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        context=ssl.create_default_context(cafile=str(self.cert))
        target=module.origin(self.backend)
        self.servers[0].mode="keyring"
        report=module.verify_acceptance(target,context,"KeyRingCheck")
        self.assertTrue(report["keyRingStartupVerified"])
        self.assertFalse(report["databaseReadiness"])
        self.assertFalse(report["privateNetworkVerified"])
        for profile in ("HealthOnly","DatabaseCheck"):
            with self.subTest(profile=profile),self.assertRaises(ValueError):
                module.verify_acceptance(target,context,profile)
        for mode in ("health-only","backend","keyring-invalid","keyring-unsafe"):
            self.servers[0].mode=mode
            with self.subTest(mode=mode),self.assertRaises(ValueError):
                module.verify_acceptance(target,context,"KeyRingCheck")
        self.invoke("--app-service-profile","KeyRingCheck",success=False)

    def test_proxy_transport_is_distinct_from_other_acceptance_modes(self):
        spec=importlib.util.spec_from_file_location("deployment_probe",SCRIPT)
        module=importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        context=ssl.create_default_context(cafile=str(self.cert))
        target=module.origin(self.backend)
        self.servers[0].mode="proxy"
        report=module.verify_acceptance(target,context,"ProxyCheck")
        self.assertTrue(report["proxyTransportVerified"])
        self.assertFalse(report["databaseReadiness"])
        self.assertFalse(report["keyRingStartupVerified"])
        self.assertFalse(report["privateNetworkVerified"])
        for profile in ("HealthOnly","DatabaseCheck","KeyRingCheck"):
            with self.subTest(profile=profile),self.assertRaises(ValueError):
                module.verify_acceptance(target,context,profile)
        for mode in ("health-only","backend","keyring","proxy-invalid","proxy-refused","proxy-unsafe"):
            self.servers[0].mode=mode
            with self.subTest(mode=mode),self.assertRaises(ValueError):
                module.verify_acceptance(target,context,"ProxyCheck")
        self.invoke("--app-service-profile","ProxyCheck",success=False)

    def test_strict_readiness_json_across_profiles(self):
        spec = importlib.util.spec_from_file_location("deployment_probe", SCRIPT)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        context = ssl.create_default_context(cafile=str(self.cert))
        target = module.origin(self.backend)
        server = self.servers[0]
        cases = (
            ("backend", "DatabaseCheck", b'{"ready":true}'),
            ("health-only", "HealthOnly", b'{"ready":false}'),
            ("keyring", "KeyRingCheck", b'{"ready":true,"keyRingStartupVerified":true}'),
            ("proxy", "ProxyCheck", b'{"ready":true,"proxyTransportVerified":true}'),
        )
        for mode, profile, valid in cases:
            server.mode = mode
            def verify():
                module.verify_acceptance(target, context, profile)
                if profile == "DatabaseCheck":
                    module.verify_backend(target, str(self.cert))
            server.readiness_override = valid
            verify()
            invalid = (
                b'{"ready":false,' + valid[1:],  # conflicting duplicate
                valid[:-1] + b',"ready":' + (b'false' if profile == "HealthOnly" else b'true') + b'}',
                valid.replace(b'true', b'1').replace(b'false', b'0'),
                valid[:-1] + b',"unexpected":true}',
                valid.decode("ascii").encode("utf-16"),
                b'\xff',
                b'[' * 1200 + b'0' + b']' * 1200,
                b'{"ready":',
                b'[]',
            )
            for payload in invalid:
                server.readiness_override = payload
                with self.subTest(profile=profile, payload=payload[:80]):
                    with self.assertRaises(ValueError):
                        module.verify_acceptance(target, context, profile)
                    if profile == "DatabaseCheck":
                        with self.assertRaises(ValueError):
                            module.verify_backend(target, str(self.cert))
        del server.readiness_override
