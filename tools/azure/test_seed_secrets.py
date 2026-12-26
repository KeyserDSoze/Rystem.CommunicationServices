"""Offline tests of the in-VNet secret seeding job; no Azure access."""
import base64
import contextlib
import datetime
import io
import json
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from cryptography import x509
from cryptography.hazmat.primitives.asymmetric import padding
from cryptography.hazmat.primitives.serialization import pkcs12
from cryptography.x509.oid import ExtendedKeyUsageOID, ExtensionOID

import seed_secrets

NOW = datetime.datetime(2027, 1, 1, tzinfo=datetime.timezone.utc)
HOST = "application.internal"
KEYS = ("dkim-wrapping-key", "relay-credential-key", "dns-credential-key")
TLS = ("backend-ca", "backend-pfx-password", "backend-pfx")


class FakeVault:
    def __init__(self):
        self.secrets = {}
        self.writes = []

    def get(self, name):
        return self.secrets.get(name)

    def put(self, name, body):
        self.writes.append(name)
        self.secrets[name] = body


def seed(vault, now=NOW, **options):
    output = io.StringIO()
    with contextlib.redirect_stdout(output):
        seed_secrets.seed(vault, HOST, now, **options)
    return output.getvalue()


class SeedTests(unittest.TestCase):
    def test_first_run_creates_every_runtime_secret(self):
        vault = FakeVault()
        output = seed(vault)
        self.assertEqual(set(KEYS) | set(TLS), set(vault.secrets))
        values = [vault.secrets[name]["value"] for name in KEYS]
        self.assertEqual(3, len(set(values)))
        for value in values:
            self.assertEqual(44, len(value))
            self.assertEqual(32, len(base64.b64decode(value, validate=True)))
        for body in vault.secrets.values():
            self.assertNotIn(body["value"], output)

    def test_the_content_key_exists_only_for_a_mail_server_and_is_never_replaced(self):
        vault = FakeVault()
        seed(vault)
        self.assertNotIn("content-encryption-key", vault.secrets)
        output = seed(vault, content=True)
        value = vault.secrets["content-encryption-key"]["value"]
        self.assertEqual(32, len(base64.b64decode(value, validate=True)))
        self.assertNotIn(value, output)
        seed(vault, content=True)
        seed(vault)
        self.assertEqual(value, vault.secrets["content-encryption-key"]["value"])
        self.assertEqual(1, vault.writes.count("content-encryption-key"))

    def test_backend_certificate_is_what_the_application_accepts(self):
        vault = FakeVault()
        seed(vault)
        value = vault.secrets["backend-pfx"]["value"]
        password = vault.secrets["backend-pfx-password"]["value"]
        self.assertLessEqual(len(value), 21848)
        self.assertLessEqual(len(password), 256)
        key, certificate, extra = pkcs12.load_key_and_certificates(base64.b64decode(value), password.encode())
        authority = x509.load_pem_x509_certificate(vault.secrets["backend-ca"]["value"].encode())
        self.assertGreaterEqual(key.key_size, 2048)
        self.assertFalse(certificate.extensions.get_extension_for_oid(ExtensionOID.BASIC_CONSTRAINTS).value.ca)
        self.assertTrue(authority.extensions.get_extension_for_oid(ExtensionOID.BASIC_CONSTRAINTS).value.ca)
        self.assertIn(ExtendedKeyUsageOID.SERVER_AUTH,
                      certificate.extensions.get_extension_for_oid(ExtensionOID.EXTENDED_KEY_USAGE).value)
        names = certificate.extensions.get_extension_for_oid(ExtensionOID.SUBJECT_ALTERNATIVE_NAME).value
        self.assertEqual([HOST], names.get_values_for_type(x509.DNSName))
        self.assertGreater(certificate.not_valid_after_utc, NOW + datetime.timedelta(days=3000))
        self.assertLessEqual(certificate.not_valid_before_utc, NOW)
        authority.public_key().verify(certificate.signature, certificate.tbs_certificate_bytes,
                                      padding.PKCS1v15(), certificate.signature_hash_algorithm)
        self.assertEqual([], list(extra))

    def test_rerun_changes_nothing(self):
        vault = FakeVault()
        seed(vault)
        vault.writes.clear()
        seed(vault, NOW + datetime.timedelta(days=200))
        self.assertEqual([], vault.writes)

    def test_wrapping_keys_are_never_replaced(self):
        vault = FakeVault()
        seed(vault)
        before = {name: vault.secrets[name]["value"] for name in KEYS}
        del vault.secrets["backend-pfx"]
        seed(vault, NOW + datetime.timedelta(days=20000))
        self.assertEqual(before, {name: vault.secrets[name]["value"] for name in KEYS})

    def test_incomplete_mismatched_or_expiring_tls_is_replaced_together(self):
        def lose(vault):
            del vault.secrets["backend-ca"]

        def mismatch(vault):
            vault.secrets["backend-ca"] = {**vault.secrets["backend-ca"], "tags": {"set": "other"}}

        for name, damage, now in (("missing", lose, NOW), ("mismatched", mismatch, NOW),
                                  ("expiring", lambda vault: None, NOW + datetime.timedelta(days=3400))):
            with self.subTest(name):
                vault = FakeVault()
                seed(vault)
                vault.writes.clear()
                damage(vault)
                seed(vault, now)
                # The certificate is written last, so an interrupted run is detected again.
                self.assertEqual(list(TLS), vault.writes)
                self.assertEqual(1, len({vault.secrets[item]["tags"]["set"] for item in TLS}))


class VaultHandler(BaseHTTPRequestHandler):
    statuses = []
    requests = []

    def log_message(self, *args):
        pass

    def _reply(self, status, body):
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self.requests.append(("GET", self.path, dict(self.headers)))
        if self.path.startswith("/token"):
            self._reply(200, {"access_token": "token-value"})
        else:
            status = self.statuses.pop(0)
            self._reply(status, {"value": "stored"} if status == 200 else {"error": {}})

    def do_PUT(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        self.requests.append(("PUT", self.path, body))
        self._reply(self.statuses.pop(0), body)


class VaultClientTests(unittest.TestCase):
    def setUp(self):
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), VaultHandler)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        VaultHandler.statuses, VaultHandler.requests = [], []
        base = f"http://127.0.0.1:{self.server.server_port}"
        self.pauses = []
        self.vault = seed_secrets.Vault(base + "/", base + "/token", "header-value", "client",
                                        sleep=self.pauses.append)

    def test_uses_the_managed_identity_and_reports_absence(self):
        VaultHandler.statuses = [404, 200, 200]
        self.assertIsNone(self.vault.get("a"))
        self.assertEqual({"value": "stored"}, self.vault.get("a"))
        self.vault.put("a", {"value": "new"})
        token = VaultHandler.requests[0]
        self.assertIn("resource=https%3A%2F%2Fvault.azure.net", token[1])
        self.assertIn("client_id=client", token[1])
        self.assertEqual("header-value", {k.lower(): v for k, v in token[2].items()}["x-identity-header"])
        self.assertIn("/secrets/a?api-version=", VaultHandler.requests[1][1])

    def test_waits_for_the_role_assignment_then_gives_up(self):
        VaultHandler.statuses = [403, 403, 200]
        self.assertEqual({"value": "stored"}, self.vault.get("a"))
        self.assertEqual(2, len(self.pauses))
        VaultHandler.statuses = [403] * 100
        with self.assertRaises(seed_secrets.SeedError):
            self.vault.get("a")

    def test_other_failures_are_not_treated_as_absence(self):
        for status in (401, 409, 500):
            with self.subTest(status):
                VaultHandler.statuses = [status] * 100
                with self.assertRaises(seed_secrets.SeedError):
                    self.vault.get("a")


if __name__ == "__main__":
    unittest.main()
