from pathlib import Path
import subprocess
import tempfile
import unittest
from prepare_email_edge_image import prepare
from review_email_edge_release import review,public_host_shape

IMAGE="nginx@sha256:"+"a"*64
DIGEST="sha256:"+"b"*64
HOST="mail.example.org"

class EmailEdgeReviewTests(unittest.TestCase):
    def setUp(self):
        temp=tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root=Path(temp.name)
        self.context=self.root/"context"
        prepare(self.context,IMAGE,HOST,"rystem-lab-emailapi","email-api.internal")
        self.tls=self.root/"tls"
        self.tls.mkdir(mode=0o700)
        self.ca=self.root/"edge-ca.crt"
        ca_key=self.root/"edge-ca.key"
        def run(*args):
            subprocess.run(["openssl",*map(str,args)],check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        for cert,key in ((self.ca,ca_key),(self.tls/"upstream-ca.crt",self.root/"upstream.key")):
            run("req","-x509","-newkey","rsa:2048","-nodes","-days","90","-subj","/CN="+cert.stem,
                "-addext","basicConstraints=critical,CA:TRUE","-keyout",key,"-out",cert)
        key=self.tls/"edge.key"
        csr=self.root/"edge.csr"
        run("req","-newkey","rsa:2048","-nodes","-subj","/CN="+HOST,"-keyout",key,"-out",csr)
        ext=self.root/"ext.cnf"
        ext.write_text("basicConstraints=critical,CA:FALSE\nsubjectAltName=DNS:"+HOST+"\nextendedKeyUsage=serverAuth\n")
        run("x509","-req","-in",csr,"-CA",self.ca,"-CAkey",ca_key,"-CAcreateserial",
            "-days","45","-extfile",ext,"-out",self.tls/"edge.crt")
        key.chmod(0o600)
        self.ca_key=ca_key
        self.csr=csr
        self.ext=ext
        self.run_openssl=run

    def invoke(self,digest=DIGEST):
        return review(self.context,self.tls,self.ca,HOST,"rystem-lab-emailapi","email-api.internal",IMAGE,digest)

    def test_candidate_review_never_claims_publication_or_image_binding(self):
        result=self.invoke()
        self.assertTrue(result["contextVerified"])
        self.assertTrue(result["edgeTlsVerifiedOffline"])
        self.assertFalse(result["imageBindingVerified"])
        self.assertFalse(result["publicDnsVerified"])
        self.assertFalse(result["publicIngressCreated"])

    def test_reject_context_mutation_and_shared_ca(self):
        config=self.context/"nginx.conf"
        original=config.read_bytes()
        config.write_bytes(original+b"\n")
        with self.assertRaises(ValueError):
            self.invoke()
        config.write_bytes(original)
        (self.tls/"upstream-ca.crt").write_bytes(self.ca.read_bytes())
        with self.assertRaises(ValueError):
            self.invoke()

    def test_reject_wildcard_even_when_hostname_verifies(self):
        self.ext.write_text("basicConstraints=critical,CA:FALSE\nsubjectAltName=DNS:*.example.org\nextendedKeyUsage=serverAuth\n")
        self.run_openssl("x509","-req","-in",self.csr,"-CA",self.ca,"-CAkey",self.ca_key,
            "-CAserial",self.root/"edge-ca.srl","-days","45","-extfile",self.ext,"-out",self.tls/"edge.crt")
        with self.assertRaises(ValueError):
            self.invoke()

    def test_reject_reserved_names_and_zero_digest(self):
        for host in ("mail.internal","localhost","*.example.org","mail.test","192.0.2.1"):
            with self.assertRaises(ValueError):
                public_host_shape(host)
        with self.assertRaises(ValueError):
            self.invoke("sha256:"+"0"*64)
