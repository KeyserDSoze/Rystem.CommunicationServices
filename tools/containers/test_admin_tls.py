from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT=Path(__file__).with_name("check_admin_tls.py")

class AdminTlsTests(unittest.TestCase):
    def setUp(self):
        temp=tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root=Path(temp.name)
        self.tls=self.root/"tls"
        self.tls.mkdir(mode=0o700)
        self.ca=self.root/"ca.crt"
        ca_key=self.root/"ca.key"
        key=self.tls/"edge.key"
        csr=self.root/"edge.csr"
        def run(*args):
            subprocess.run(["openssl",*map(str,args)],check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        run("req","-x509","-newkey","rsa:2048","-nodes","-days","90","-subj","/CN=synthetic CA",
            "-addext","basicConstraints=critical,CA:TRUE","-keyout",ca_key,"-out",self.ca)
        run("req","-newkey","rsa:2048","-nodes","-subj","/CN=admin.example.test","-keyout",key,"-out",csr)
        ext=self.root/"ext.cnf"
        ext.write_text("basicConstraints=critical,CA:FALSE\nsubjectAltName=DNS:admin.example.test\nextendedKeyUsage=serverAuth\n")
        run("x509","-req","-in",csr,"-CA",self.ca,"-CAkey",ca_key,"-CAcreateserial",
            "-days","45","-extfile",ext,"-out",self.tls/"edge.crt")
        key.chmod(0o600)
        (self.tls/"upstream-ca.crt").write_bytes(self.ca.read_bytes())
        self.ca_key=ca_key

    def invoke(self,success=True,host="admin.example.test",days=30):
        result=subprocess.run([sys.executable,str(SCRIPT),"--tls-dir",str(self.tls),
            "--edge-trust",str(self.ca),"--hostname",host,"--minimum-days",str(days)],capture_output=True,timeout=30)
        self.assertEqual(result.returncode,0 if success else 1)
        self.assertNotIn(str(self.root).encode(),result.stdout+result.stderr)
        if success:
            self.assertIn(b'"keyMatches":true',result.stdout)
        else:
            self.assertEqual(result.stdout,b"")
            self.assertEqual(result.stderr,b"TLS material verification failed; review private configuration.\n")

    def test_verified_material(self):
        self.invoke()

    def test_wrong_host_expiry_key_and_ca(self):
        self.invoke(False,host="wrong.example.test")
        self.invoke(False,days=60)
        key=self.tls/"edge.key"
        original=key.read_bytes()
        key.write_bytes(self.ca_key.read_bytes())
        self.invoke(False)
        key.write_bytes(original)
        (self.tls/"upstream-ca.crt").write_bytes((self.tls/"edge.crt").read_bytes())
        self.invoke(False)
