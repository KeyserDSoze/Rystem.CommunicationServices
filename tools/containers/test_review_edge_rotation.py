import copy
from pathlib import Path
import subprocess
import unittest
from test_review_email_edge_release import EmailEdgeReviewTests, HOST
from review_edge_rotation import review, review_pins

def reference(name):
    return {"name":name,"version":"1"*32}

def workload(digest,refs):
    return {"image_digest":"sha256:"+digest*64,"runtime_config_sha256":"a"*64,"secret_versions":refs}

def release():
    return {"format":1,"revision":"a"*40,"environment":"rystem-lab","database_generation":"1"*32,
            "schema_version":12,"foundation_sha256":"b"*64,"keyring":None,
            "workloads":{
                "email-api":workload("c",{"api-pfx":reference("api-pfx"),"api-password":reference("api-password")}),
                "email-edge":workload("d",{slot:reference("mail-"+slot) for slot in ("edge-crt","edge-key","upstream-ca")})
            }}

def candidate(current):
    result=copy.deepcopy(current)
    for slot in ("edge-crt","edge-key"):
        result["workloads"]["email-edge"]["secret_versions"][slot]["version"]="2"*32
    return result

class RotationPinTests(unittest.TestCase):
    def test_exact_rotation_only(self):
        current=release()
        target=candidate(current)
        review_pins(current,target,"email-edge")
        for field,value in (("schema_version",13),("revision","e"*40),("foundation_sha256","c"*64)):
            modified=copy.deepcopy(target)
            modified[field]=value
            with self.subTest(field=field),self.assertRaises(ValueError):
                review_pins(current,modified,"email-edge")

    def test_refuse_partial_pin_rotation_and_other_changes(self):
        current=release()
        target=candidate(current)
        refs=target["workloads"]["email-edge"]["secret_versions"]
        refs["edge-key"]["version"]="1"*32
        with self.assertRaises(ValueError):
            review_pins(current,target,"email-edge")
        refs["edge-key"]["version"]="2"*32
        refs["upstream-ca"]["version"]="3"*32
        with self.assertRaises(ValueError):
            review_pins(current,target,"email-edge")
        refs["upstream-ca"]["version"]="1"*32
        target["workloads"]["email-api"]["image_digest"]="sha256:"+"e"*64
        with self.assertRaises(ValueError):
            review_pins(current,target,"email-edge")

class RotationTlsTests(unittest.TestCase):
    def setUp(self):
        # Reuse the existing synthetic TLS fixture without inheriting or
        # rerunning its test methods.
        self.fixture=EmailEdgeReviewTests(methodName="test_candidate_review_never_claims_publication_or_image_binding")
        self.addCleanup(self.fixture.doCleanups)
        self.fixture.setUp()
        f=self.fixture
        self.next=f.root/"next"
        self.next.mkdir(mode=0o700)
        for name in ("edge.key","upstream-ca.crt"):
            (self.next/name).write_bytes((f.tls/name).read_bytes())
            (self.next/name).chmod(0o600)
        f.run_openssl("x509","-req","-in",f.csr,"-CA",f.ca,"-CAkey",f.ca_key,
            "-CAserial",f.root/"edge-ca.srl","-days","60","-extfile",f.ext,"-out",self.next/"edge.crt")
        self.current=release()
        self.target=candidate(self.current)

    def invoke(self):
        f=self.fixture
        return review(self.current,self.target,"email-edge",HOST,f.tls,self.next,f.ca)

    def test_verified_extension_not_activation(self):
        result=self.invoke()
        self.assertTrue(result["certificateOnlyCandidate"])
        self.assertTrue(result["newLeafExpiresLater"])
        self.assertFalse(result["vaultBindingVerified"])
        self.assertFalse(result["activated"])

    def test_refuse_identical_leaf_and_changed_upstream(self):
        f=self.fixture
        new_leaf=self.next/"edge.crt"
        original=new_leaf.read_bytes()
        new_leaf.write_bytes((f.tls/"edge.crt").read_bytes())
        with self.assertRaises(ValueError):
            self.invoke()
        new_leaf.write_bytes(original)
        upstream=self.next/"upstream-ca.crt"
        upstream.write_bytes(upstream.read_bytes()+b"\n")
        with self.assertRaises(ValueError):
            self.invoke()
