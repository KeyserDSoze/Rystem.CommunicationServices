"""Offline tests of the init container that reads the secrets of one workload from Key Vault."""
import contextlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

import pod_secrets

PEM = "-----BEGIN CERTIFICATE-----\nsynthetic\n-----END CERTIFICATE-----\n"
# Anything a person may type as the initial password.
PASSWORD = "it's \"quoted\" $(rm -rf /) and `back` ticks \\ twenty"


class Vault:
    def __init__(self, secrets):
        self.secrets = secrets
        self.reads = []

    def get(self, name):
        self.reads.append(name)
        value = self.secrets.get(name)
        return value.pop(0) if isinstance(value, list) else value


def body(value, group=None):
    return {"value": value, **({"tags": {"set": group}} if group else {})}


class PodSecretTests(unittest.TestCase):
    def write(self, secrets, env, files, **options):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        target = Path(folder.name)
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            pod_secrets.write(Vault(secrets), target, env, files, **options)
        return target, output.getvalue()

    def test_values_reach_the_application_unchanged_and_are_never_printed(self):
        target, output = self.write({"initial-admin-password": body(PASSWORD), "backend-ca": body(PEM)},
                                    {"Administration__InitialPassword": "initial-admin-password"},
                                    {"backend-ca": "backend-ca"})
        self.assertNotIn(PASSWORD, output)
        if shutil.which("sh"):
            read = subprocess.run(["sh", "-c", f"set -a && . '{target / 'env'}' && "
                                   "printf %s \"$Administration__InitialPassword\""],
                                  capture_output=True, text=True, check=True)
            self.assertEqual(PASSWORD, read.stdout)
        self.assertEqual(PEM, (target / "backend-ca").read_text())
        for name in ("env", "backend-ca"):
            # The application and, through the group, the edge read them; nobody writes them again.
            self.assertEqual(0o440, os.stat(target / name).st_mode & 0o777, name)

    def test_a_chain_renewed_meanwhile_is_read_again_so_it_stays_consistent(self):
        pauses = []
        secrets = {"backend-pfx": [body("new-pfx", "b"), body("new-pfx", "b")],
                   "backend-pfx-password": [body("old-password", "a"), body("new-password", "b")],
                   "backend-ca": [body("old-ca", "a"), body("new-ca", "b")]}
        target, _ = self.write(secrets, {"BackendTls__PfxBase64": "backend-pfx",
                                         "BackendTls__Password": "backend-pfx-password"},
                               {"backend-ca": "backend-ca"}, sleep=pauses.append)
        self.assertEqual("new-ca", (target / "backend-ca").read_text())
        self.assertIn("new-password", (target / "env").read_text())
        self.assertEqual(1, len(pauses))

    def test_a_missing_secret_stops_the_pod(self):
        with self.assertRaisesRegex(pod_secrets.SecretError, "dkim-wrapping-key"):
            self.write({}, {"EmailDkim__WrappingKeyBase64": "dkim-wrapping-key"}, {}, sleep=lambda seconds: None)

    def test_names_are_checked_before_anything_is_written(self):
        for env, files in (({"BAD NAME": "a"}, {}), ({}, {"../escape": "a"}), ({}, {"env": "a"})):
            with self.subTest(env=env, files=files), self.assertRaises(pod_secrets.SecretError):
                self.write({"a": body("x")}, env, files)


if __name__ == "__main__":
    unittest.main()
