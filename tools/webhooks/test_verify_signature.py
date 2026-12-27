"""The verifier a receiver can copy agrees with the published test vector (specification 003)."""
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import unittest

SCRIPT = Path(__file__).with_name("verify-signature.py")
_spec = importlib.util.spec_from_file_location("verify_signature", SCRIPT)
verifier = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(verifier)

SPECIFICATION = Path(__file__).resolve().parents[2] / "specs" / "003-events-webhooks" / "spec.md"
ID = "evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10"
AT = 1798113600
BODY = (b'{"specVersion":"1","id":"evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10","type":"webhook.test",'
        b'"occurredAt":"2026-12-24T12:00:00Z","tenantId":"22222222-2222-4222-8222-222222222222","data":{}}')
SECRET_A = "whsec_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8="
SECRET_B = "whsec_ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8="
SIGNATURE_A = "v1,xIFw1pZoMA7Dt+TURk2V064AIa0BS15kTwmjHzHBFM8="
SIGNATURE_B = "v1,rvNap0amUtosRufGpLcCS38KdlhnAZNzGuCFfnIieQM="


def check(secrets=(SECRET_A,), identifier=ID, timestamp=str(AT), signature=SIGNATURE_A, body=BODY, now=AT):
    return verifier.verify(secrets, identifier, timestamp, signature, body, now)


class TestVector(unittest.TestCase):
    def test_the_vector_is_the_one_of_the_specification(self):
        text = SPECIFICATION.read_text(encoding="utf-8")
        for part in (ID, str(AT), BODY.decode(), SECRET_A, SECRET_B, SIGNATURE_A, SIGNATURE_B):
            self.assertIn(part, text)

    def test_each_secret_gives_its_signature(self):
        self.assertEqual(SIGNATURE_A, verifier.sign(SECRET_A, ID, str(AT), BODY))
        self.assertEqual(SIGNATURE_B, verifier.sign(SECRET_B, ID, str(AT), BODY))
        self.assertIsNone(check())

    def test_during_a_rotation_either_secret_accepts_and_other_versions_are_ignored(self):
        header = "v2,something " + SIGNATURE_B + " " + SIGNATURE_A
        self.assertIsNone(check(signature=header))
        self.assertIsNone(check(secrets=(SECRET_B,), signature=header))

    def test_anything_changed_is_refused(self):
        for changes in (dict(body=BODY.replace(b"{}", b'{"a":1}')), dict(identifier=ID[:-1] + "1"),
                        dict(timestamp=str(AT + 1)), dict(secrets=(SECRET_B,)), dict(signature="v2," + SIGNATURE_A[3:]),
                        dict(signature=""), dict(timestamp="soon"), dict(now=AT + 301), dict(now=AT - 301)):
            with self.subTest(changes=changes):
                self.assertIsNotNone(check(**changes))
        self.assertIsNone(check(now=AT + 300))

    def test_the_body_names_the_same_event_as_the_header(self):
        body = BODY.replace(ID.encode(), ID[:-1].encode() + b"1")
        self.assertIn("id", check(body=body, signature=verifier.sign(SECRET_A, ID, str(AT), body)))
        for body in (b"not json", json.dumps([ID]).encode()):
            self.assertIsNotNone(check(body=body, signature=verifier.sign(SECRET_A, ID, str(AT), body)))


class CommandLine(unittest.TestCase):
    def run_script(self, *arguments, body=BODY):
        return subprocess.run([sys.executable, "-B", str(SCRIPT), *arguments], input=body, capture_output=True,
                              env={"RYSTEM_WEBHOOK_SECRET": SECRET_A})

    def test_it_checks_the_published_vector(self):
        result = self.run_script("--test-vector", body=b"")
        self.assertEqual(0, result.returncode, result.stderr)

    def test_it_checks_a_received_request_without_the_secret_on_the_command_line(self):
        headers = ["--id", ID, "--timestamp", str(AT), "--signature", SIGNATURE_A, "--now", str(AT)]
        self.assertEqual(0, self.run_script(*headers).returncode)
        refused = self.run_script(*headers, body=BODY + b" ")
        self.assertEqual(1, refused.returncode)
        self.assertNotIn(SECRET_A.encode(), refused.stdout + refused.stderr)


if __name__ == "__main__":
    unittest.main()
