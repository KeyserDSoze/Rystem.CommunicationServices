import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).with_name("preflight.py")

@unittest.skipIf(os.geteuid() == 0, "non-root fixture required")
class PreflightTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.dirs = {}
        for name in ("TLS_DIR", "APP_STATE_DIR", "SOCKET_DIR", "SPOOL_DIR",
                     "LEDGER_DIR", "INBOX_DIR", "KEYS_DIR"):
            directory = self.root / name
            directory.mkdir(mode=0o700)
            self.dirs["RYSTEM_" + name] = str(directory)
        self.runtime = self.root / "runtime.env"
        self.key = Path(self.dirs["RYSTEM_KEYS_DIR"]) / "attestation.key"
        self.cert = Path(self.dirs["RYSTEM_TLS_DIR"]) / "server.pfx"
        self.paths = self.root / "paths.env"
        for path, data in ((self.runtime, b"synthetic=secret\n"), (self.key, b"k"*32),
                           (self.cert, b"synthetic")):
            path.write_bytes(data)
            path.chmod(0o600)
        self.values = dict(self.dirs, RYSTEM_APPLICATION_IMAGE="app:lab",
                           RYSTEM_COLLECTOR_IMAGE="collector:lab",
                           RYSTEM_RUNTIME_ENV=str(self.runtime),
                           RYSTEM_COLLECTOR_ID="lab",
                           RYSTEM_DSN_RETURN_PATH="feedback@lab.test")
        self.write()

    def write(self):
        self.paths.write_text("".join(f"{k}={v}\n" for k,v in self.values.items()))
        self.paths.chmod(0o600)

    def invoke(self, success=True):
        result = subprocess.run([sys.executable, str(SCRIPT), str(self.paths),
                                 "--uid", str(os.geteuid())], capture_output=True)
        self.assertEqual(result.returncode, 0 if success else 1)
        if success:
            self.assertIn(b'"valid":true', result.stdout)
            self.assertEqual(result.stderr, b"")
        else:
            self.assertEqual(result.stdout, b"")
            self.assertEqual(result.stderr, b"Private deployment preflight failed; review local configuration.\n")
        self.assertNotIn(str(self.root).encode(), result.stdout + result.stderr)

    def test_valid_read_only(self):
        before = {p: p.read_bytes() for p in (self.runtime,self.key,self.cert,self.paths)}
        self.invoke()
        self.assertEqual(before, {p: p.read_bytes() for p in before})

    def test_invalid_inputs(self):
        self.key.chmod(0o644)
        self.invoke(False)
        self.key.chmod(0o600)
        self.key.write_bytes(b"short")
        self.invoke(False)
        self.key.write_bytes(b"k"*32)
        self.cert.unlink()
        self.cert.symlink_to(self.key)
        self.invoke(False)
        self.cert.unlink()
        self.cert.write_bytes(b"synthetic")
        self.cert.chmod(0o600)
        old = self.values["RYSTEM_SPOOL_DIR"]
        self.values["RYSTEM_SPOOL_DIR"] = self.values["RYSTEM_LEDGER_DIR"]
        self.write()
        self.invoke(False)
        self.values["RYSTEM_SPOOL_DIR"] = old
        self.values["RYSTEM_HTTPS_PORT"] = "0"
        self.write()
        self.invoke(False)
        del self.values["RYSTEM_HTTPS_PORT"]
        self.write()
        with self.paths.open("a") as stream:
            stream.write("RYSTEM_COLLECTOR_ID=duplicate\n")
        self.invoke(False)
        self.write()
        self.values["RYSTEM_COLLECTOR_ID"] = "${unsafe}"
        self.write()
        self.invoke(False)
