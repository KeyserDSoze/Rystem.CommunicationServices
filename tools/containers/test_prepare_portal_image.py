import os
from pathlib import Path
import tempfile
import unittest
from admin_preflight import ASSETS
from portal_release import create
from prepare_portal_image import prepare

COMMIT="a"*40
IMAGE="nginx@sha256:"+"b"*64

class PortalImageTests(unittest.TestCase):
    def setUp(self):
        temp=tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root=Path(temp.name)
        self.portal=self.root/"dist"
        for name in ASSETS|{"_expo/static/js/web/main.js"}:
            path=self.portal/name
            path.parent.mkdir(parents=True,exist_ok=True)
            path.write_bytes(b"synthetic")
            path.chmod(0o644)
        for directory in [self.portal,*[p for p in self.portal.rglob("*") if p.is_dir()]]:
            directory.chmod(0o755)
        self.manifest=self.root/"reviewed.json"
        create(self.portal,self.manifest,COMMIT)
        self.target=self.root/"context"

    def test_exact_minimal_context(self):
        result=prepare(self.portal,self.manifest,COMMIT,IMAGE,self.target)
        self.assertFalse(result["imageBuilt"])
        self.assertEqual({"portal","portal-release.json","context-review.json","Dockerfile",".dockerignore","admin-nginx.conf","admin-proxy.conf"},
                         {p.name for p in self.target.iterdir()})
        self.assertIn("FROM "+IMAGE,(self.target/"Dockerfile").read_text())
        self.assertIn("USER 101:101",(self.target/"Dockerfile").read_text())
        self.assertNotIn("portal-release.json",(self.target/"Dockerfile").read_text())

    def test_reviewed_azure_target_and_receipt(self):
        import json,hashlib
        prepare(self.portal,self.manifest,COMMIT,IMAGE,self.target,"admin.example.org","rystem-lab-dbcheck","application.internal",8443)
        self.assertIn("proxy_pass https://rystem-lab-dbcheck:8443;",(self.target/"admin-proxy.conf").read_text())
        self.assertIn("server_name admin.example.org;",(self.target/"admin-nginx.conf").read_text())
        receipt=json.loads((self.target/"context-review.json").read_text())
        self.assertEqual(COMMIT,receipt["portalCommit"])
        for name,sha in receipt["configs"].items():
            self.assertEqual(sha,hashlib.sha256((self.target/name).read_bytes()).hexdigest())
        self.assertNotIn("!context-review.json",(self.target/".dockerignore").read_text())

    def test_azure_native_secret_filenames(self):
        import json
        prepare(self.portal,self.manifest,COMMIT,IMAGE,self.target,"admin.example.org","rystem-lab-dbcheck","application.internal",8443,azure_volume=True)
        config=(self.target/"admin-nginx.conf").read_text()
        proxy=(self.target/"admin-proxy.conf").read_text()
        self.assertIn("/tls/edge-crt;",config)
        self.assertIn("/tls/edge-key;",config)
        self.assertIn("/tls/upstream-ca;",proxy)
        self.assertNotIn("/tls/edge.key;",config)
        self.assertEqual("azure-secret-volume",json.loads((self.target/"context-review.json").read_text())["tlsLayout"])

    def test_partial_render_refused(self):
        with self.assertRaises(ValueError):
            prepare(self.portal,self.manifest,COMMIT,IMAGE,self.target,"admin.example.org")

    def test_reject_mutable_image_and_changed_asset(self):
        with self.assertRaises(ValueError): prepare(self.portal,self.manifest,COMMIT,"nginx:latest",self.target)
        (self.portal/"sw.js").write_bytes(b"modified")
        with self.assertRaises(ValueError): prepare(self.portal,self.manifest,COMMIT,IMAGE,self.target)
        self.assertFalse(self.target.exists())

    def test_no_overwrite(self):
        self.target.mkdir()
        with self.assertRaises(ValueError): prepare(self.portal,self.manifest,COMMIT,IMAGE,self.target)
