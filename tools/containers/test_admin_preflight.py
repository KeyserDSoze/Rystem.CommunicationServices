import os
from pathlib import Path
import tempfile
import unittest
from admin_preflight import check, ASSETS
from preflight import DIRECTORIES

@unittest.skipIf(os.geteuid() == 0, "non-root fixture required")
class AdminPreflightTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.base, self.admin = self.root/"base.env", self.root/"admin.env"
        self.tls, self.portal = self.root/"tls-admin", self.root/"dist"
        self.tls.mkdir(mode=0o700)
        self.portal.mkdir(mode=0o755)
        self.portal.chmod(0o755)
        for name in ("edge.crt","edge.key","upstream-ca.crt"):
            p=self.tls/name
            p.write_bytes(b"synthetic")
            p.chmod(0o600)
        for name in ASSETS | {"_expo/static/js/web/main.js"}:
            p=self.portal/name
            p.parent.mkdir(parents=True,exist_ok=True)
            p.write_bytes(b"synthetic")
            p.chmod(0o644)
        for p in self.portal.rglob("*"):
            if p.is_dir():
                p.chmod(0o755)
        values={"RYSTEM_"+name:str(self.root/name) for name in DIRECTORIES}
        values.update(RYSTEM_APPLICATION_IMAGE="app:lab",RYSTEM_COLLECTOR_IMAGE="collector:lab",
            RYSTEM_RUNTIME_ENV=str(self.root/"runtime.env"),RYSTEM_COLLECTOR_ID="lab",
            RYSTEM_DSN_RETURN_PATH="feedback@lab.test")
        self.base.write_text("".join(f"{k}={v}\n" for k,v in values.items()))
        self.base.chmod(0o600)
        self.values={"RYSTEM_ADMIN_NGINX_IMAGE":"nginx@sha256:"+"a"*64,
                     "RYSTEM_ADMIN_PORTAL_DIR":str(self.portal),"RYSTEM_ADMIN_TLS_DIR":str(self.tls)}
        self.write()

    def write(self):
        self.admin.write_text("".join(f"{k}={v}\n" for k,v in self.values.items()))
        self.admin.chmod(0o600)

    def verify(self):
        return check(self.base,self.admin,os.geteuid())

    def test_valid(self):
        self.assertTrue(self.verify()["valid"])

    def test_unsafe_artifacts(self):
        p=self.portal/"assets"/"secret.env"
        p.parent.mkdir(mode=0o755)
        p.write_text("synthetic")
        with self.assertRaises(ValueError): self.verify()
        p.unlink()
        p=self.portal/"assets"/"alias.js"
        p.symlink_to(self.portal/"sw.js")
        with self.assertRaises(ValueError): self.verify()
        p.unlink()
        (self.portal/"sw.js").chmod(0o666)
        with self.assertRaises(ValueError): self.verify()

    def test_ports_images_and_tls(self):
        self.values["RYSTEM_ADMIN_HTTPS_PORT"]="8443"
        self.write()
        with self.assertRaises(ValueError): self.verify()
        del self.values["RYSTEM_ADMIN_HTTPS_PORT"]
        self.values["RYSTEM_ADMIN_NGINX_IMAGE"]="nginx:latest"
        self.write()
        with self.assertRaises(ValueError): self.verify()
        self.values["RYSTEM_ADMIN_NGINX_IMAGE"]="nginx@sha256:"+"a"*64
        self.write()
        (self.tls/"edge.key").chmod(0o644)
        with self.assertRaises(ValueError): self.verify()
