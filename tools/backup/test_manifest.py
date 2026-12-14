import importlib.util
import os
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location("manifest", Path(__file__).with_name("manifest.py"))
manifest = importlib.util.module_from_spec(spec)
spec.loader.exec_module(manifest)

class ManifestTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.root.chmod(0o700)
        self.generation = "a"*32
        for name in manifest.NAMES:
            self.write(name, b"synthetic ciphertext fixture " + name.encode())

    def write(self, name, data):
        path = self.root / name
        path.write_bytes(data)
        path.chmod(0o600)
        return path

    def test_exact_repeat_and_independent_verification(self):
        with self.assertRaises(ValueError):
            manifest.seal(self.root, self.generation, False)
        result = manifest.seal(self.root, self.generation, True)
        self.assertTrue(result["stored"])
        self.assertEqual(result["artifacts"], 6)
        target = self.root / manifest.MANIFEST
        before = (target.read_bytes(), target.stat().st_mtime_ns)
        self.assertFalse(manifest.seal(self.root, self.generation, True)["stored"])
        self.assertTrue(manifest.verify(self.root, self.generation)["verified"])
        self.assertEqual(before, (target.read_bytes(), target.stat().st_mtime_ns))
        self.assertEqual(target.stat().st_mode & 0o777, 0o600)
        with self.assertRaises(ValueError):
            manifest.verify(self.root, "b"*32)
        self.write("database.enc", b"changed")
        with self.assertRaises(ValueError):
            manifest.verify(self.root, self.generation)
        with self.assertRaises(ValueError):
            manifest.seal(self.root, self.generation, True)
        self.assertEqual(before[0], target.read_bytes())

    def test_unsafe_and_incomplete_inputs(self):
        path = self.root / "database.enc"
        path.chmod(0o644)
        with self.assertRaises(ValueError):
            manifest.seal(self.root, self.generation, True)
        path.chmod(0o600)
        extra = self.write(manifest.TEMP, b"partial")
        with self.assertRaises(ValueError):
            manifest.seal(self.root, self.generation, True)
        extra.unlink()
        extra = self.write("unknown.enc", b"extra")
        with self.assertRaises(ValueError):
            manifest.seal(self.root, self.generation, True)
        extra.unlink()
        path.unlink()
        with self.assertRaises(ValueError):
            manifest.seal(self.root, self.generation, True)
        path.symlink_to(self.root / "roles.enc")
        with self.assertRaises(OSError):
            manifest.seal(self.root, self.generation, True)
        path.unlink()
        os.link(self.root / "roles.enc", path)
        with self.assertRaises(ValueError):
            manifest.seal(self.root, self.generation, True)
        self.assertFalse((self.root / manifest.MANIFEST).exists())
