import os
from pathlib import Path
import tempfile
import unittest
from admin_preflight import ASSETS
from portal_release import create, verify

COMMIT="a"*40

@unittest.skipIf(os.geteuid()==0,"non-root fixture required")
class PortalReleaseTests(unittest.TestCase):
    def setUp(self):
        temp=tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root=Path(temp.name)
        self.portal=self.root/"dist"
        self.portal.mkdir(mode=0o755)
        self.portal.chmod(0o755)
        for name in ASSETS|{"_expo/static/js/web/main.js"}:
            p=self.portal/name
            p.parent.mkdir(parents=True,exist_ok=True)
            p.write_bytes(b"synthetic")
            p.chmod(0o644)
        for p in self.portal.rglob("*"):
            if p.is_dir():
                p.chmod(0o755)
        self.manifest=self.root/"release.json"

    def test_deterministic_and_read_only(self):
        create(self.portal,self.manifest,COMMIT)
        other=self.root/"second.json"
        create(self.portal,other,COMMIT)
        self.assertEqual(self.manifest.read_bytes(),other.read_bytes())
        self.assertTrue(verify(self.portal,self.manifest,COMMIT)["verified"])
        with self.assertRaises(FileExistsError): create(self.portal,self.manifest,COMMIT)
        with self.assertRaises(ValueError): verify(self.portal,self.manifest,"b"*40)

    def test_changed_missing_extra_and_link(self):
        create(self.portal,self.manifest,COMMIT)
        p=self.portal/"sw.js"
        p.write_bytes(b"modified!")
        with self.assertRaises(ValueError): verify(self.portal,self.manifest,COMMIT)
        p.unlink()
        with self.assertRaises(ValueError): verify(self.portal,self.manifest,COMMIT)
        p.write_bytes(b"synthetic")
        p.chmod(0o644)
        extra=self.portal/"_expo/static/extra.js"
        extra.write_bytes(b"synthetic")
        extra.chmod(0o644)
        with self.assertRaises(ValueError): verify(self.portal,self.manifest,COMMIT)
        extra.unlink()
        extra.symlink_to(p)
        with self.assertRaises(ValueError): verify(self.portal,self.manifest,COMMIT)

    def test_invalid_manifest(self):
        create(self.portal,self.manifest,COMMIT)
        original=self.manifest.read_bytes()
        self.manifest.write_bytes(original.replace(b'"version":1',b'"version":1,"version":1'))
        with self.assertRaises(ValueError): verify(self.portal,self.manifest,COMMIT)
        self.manifest.write_bytes(original)
        with self.assertRaises(ValueError): create(self.portal,self.portal/"manifest.json",COMMIT)
