import os
from pathlib import Path
import tempfile
import unittest
from admin_image_preflight import check
from preflight import DIRECTORIES
from render_edges import render_pair

@unittest.skipIf(os.geteuid()==0,"non-root fixture required")
class AdminImagePreflightTests(unittest.TestCase):
    def setUp(self):
        temp=tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root=Path(temp.name)
        self.base=self.root/"base.env"
        self.admin=self.root/"admin.env"
        self.tls=self.root/"tls-admin"
        self.config=self.root/"config-admin"
        self.tls.mkdir(mode=0o700)
        self.config.mkdir(mode=0o700)
        for name in ("edge.crt","edge.key","upstream-ca.crt"):
            path=self.tls/name
            path.write_bytes(b"synthetic")
            path.chmod(0o600)
        for name,value in render_pair("admin","admin.example.org","application","application.internal",8443).items():
            path=self.config/name
            path.write_text(value,encoding="ascii")
            path.chmod(0o644)
        base={"RYSTEM_"+name:str(self.root/name) for name in DIRECTORIES}
        base.update(RYSTEM_APPLICATION_IMAGE="app:lab",RYSTEM_COLLECTOR_IMAGE="collector:lab",
                    RYSTEM_RUNTIME_ENV=str(self.root/"runtime.env"),RYSTEM_COLLECTOR_ID="lab",
                    RYSTEM_DSN_RETURN_PATH="feedback@lab.test")
        self.base.write_text("".join(f"{key}={value}\n" for key,value in base.items()))
        self.base.chmod(0o600)
        self.values={"RYSTEM_ADMIN_PORTAL_IMAGE":"portal@sha256:"+"a"*64,
                     "RYSTEM_ADMIN_CONFIG_DIR":str(self.config),"RYSTEM_ADMIN_TLS_DIR":str(self.tls),
                     "RYSTEM_ADMIN_HOST":"admin.example.org","RYSTEM_ADMIN_UPSTREAM_TLS_NAME":"application.internal"}
        self.write()

    def write(self):
        self.admin.write_text("".join(f"{key}={value}\n" for key,value in self.values.items()))
        self.admin.chmod(0o600)

    def verify(self):
        return check(self.base,self.admin,os.geteuid())

    def test_exact_reviewed_config(self):
        self.assertEqual({"valid":True,"structuralOnly":True,"imageVerified":False},self.verify())
        path=self.config/"admin-proxy.conf"
        path.write_text(path.read_text().replace("proxy_ssl_verify on;","proxy_ssl_verify off;"))
        with self.assertRaises(ValueError): self.verify()

    def test_refuses_mutable_image_and_conflicting_port(self):
        self.values["RYSTEM_ADMIN_HTTPS_PORT"]="8443"
        self.write()
        with self.assertRaises(ValueError): self.verify()
        del self.values["RYSTEM_ADMIN_HTTPS_PORT"]
        self.values["RYSTEM_ADMIN_PORTAL_IMAGE"]="portal:latest"
        self.write()
        with self.assertRaises(ValueError): self.verify()
