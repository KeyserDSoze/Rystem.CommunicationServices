from pathlib import Path
import fcntl
import os
import subprocess
import tempfile
import unittest
from certbot_stage_hook import renewal

HOST="mail.example.org"

class CertbotHookTests(unittest.TestCase):
    def setUp(self):
        temp=tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        base=Path(temp.name)
        self.root=base/"certbot"
        self.live=self.root/"live"/HOST
        self.archive=self.root/"archive"/HOST
        self.live.mkdir(parents=True,mode=0o700)
        self.archive.mkdir(parents=True,mode=0o700)
        self.output=base/"generations"
        self.output.mkdir(mode=0o700)
        self.ca=base/"edge-ca.pem"
        self.upstream=base/"upstream-ca.pem"
        ca_key=base/"edge-ca.key"
        def run(*args):
            subprocess.run(["openssl",*map(str,args)],check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        for cert,key in ((self.ca,ca_key),(self.upstream,base/"upstream.key")):
            run("req","-x509","-newkey","rsa:2048","-nodes","-days","90","-subj","/CN="+cert.stem,
                "-addext","basicConstraints=critical,CA:TRUE","-keyout",key,"-out",cert)
        key=self.archive/"privkey1.pem"
        csr=base/"edge.csr"
        run("req","-newkey","rsa:2048","-nodes","-subj","/CN="+HOST,"-keyout",key,"-out",csr)
        ext=base/"ext.cnf"
        ext.write_text("basicConstraints=critical,CA:FALSE\nsubjectAltName=DNS:"+HOST+"\nextendedKeyUsage=serverAuth\n")
        run("x509","-req","-in",csr,"-CA",self.ca,"-CAkey",ca_key,"-CAcreateserial",
            "-days","45","-extfile",ext,"-out",self.archive/"fullchain1.pem")
        key.chmod(0o600)
        for stem in ("fullchain","privkey"):
            (self.live/(stem+".pem")).symlink_to("../../archive/"+HOST+"/"+stem+"1.pem")
        self.env={"RENEWED_LINEAGE":str(self.live),"RENEWED_DOMAINS":HOST}

    def invoke(self):
        return renewal(self.root,HOST,HOST,self.output,self.upstream,self.ca,self.env)

    def test_stage_once_and_idempotent_repeat(self):
        self.assertTrue(self.invoke()["created"])
        result=self.invoke()
        self.assertFalse(result["created"])
        self.assertFalse(result["activated"])
        target=self.output/"generation-1"
        self.assertEqual({"edge.crt","edge.key","upstream-ca.crt"},{p.name for p in target.iterdir()})
        self.assertEqual((self.archive/"privkey1.pem").read_bytes(),(target/"edge.key").read_bytes())

    def test_wrong_lineage_or_domains_refused(self):
        self.env["RENEWED_DOMAINS"]=HOST+" other.example.org"
        with self.assertRaises(ValueError):
            self.invoke()
        self.env["RENEWED_DOMAINS"]=HOST
        self.env["RENEWED_LINEAGE"]=str(self.archive)
        with self.assertRaises(ValueError):
            self.invoke()
        self.assertEqual([],list(self.output.iterdir()))

    def test_mixed_generation_or_external_target_refused(self):
        link=self.live/"privkey.pem"
        link.unlink()
        (self.archive/"privkey2.pem").write_bytes((self.archive/"privkey1.pem").read_bytes())
        (self.archive/"privkey2.pem").chmod(0o600)
        link.symlink_to(self.archive/"privkey2.pem")
        with self.assertRaises(ValueError):
            self.invoke()
        link.unlink()
        link.symlink_to(self.upstream)
        with self.assertRaises(ValueError):
            self.invoke()
        self.assertEqual([],list(self.output.iterdir()))

    def test_existing_generation_never_overwritten(self):
        self.invoke()
        path=self.output/"generation-1"/"edge.crt"
        path.write_bytes(b"changed")
        with self.assertRaises(ValueError):
            self.invoke()
        self.assertEqual(b"changed",path.read_bytes())

    def test_refuse_indirect_archive_alias(self):
        actual=self.archive/"privkey1.pem"
        alias=self.archive/"privkey2.pem"
        alias.symlink_to(actual.name)
        link=self.live/"privkey.pem"
        link.unlink()
        link.symlink_to("../../archive/"+HOST+"/privkey2.pem")
        with self.assertRaises(ValueError):
            self.invoke()
        self.assertEqual([],list(self.output.iterdir()))

    def test_refuse_hardlinked_archive_key(self):
        os.link(self.archive/"privkey1.pem",self.archive/"extra.pem")
        with self.assertRaises(ValueError):
            self.invoke()
        self.assertEqual([],list(self.output.iterdir()))

    def test_concurrent_cooperating_publisher_refused(self):
        fd=os.open(self.output,os.O_RDONLY|os.O_DIRECTORY)
        try:
            fcntl.flock(fd,fcntl.LOCK_EX|fcntl.LOCK_NB)
            with self.assertRaises(BlockingIOError):
                self.invoke()
            self.assertEqual([],list(self.output.iterdir()))
        finally:
            os.close(fd)
        self.assertTrue(self.invoke()["created"])
