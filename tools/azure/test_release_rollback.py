import copy
import json
from pathlib import Path
import tempfile
import unittest
from release_rollback import compare, read, validate

def reference(name):
    return {"name":name,"version":"1"*32}

def workload(digest,refs=None):
    return {"image_digest":"sha256:"+digest*64,"runtime_config_sha256":"a"*64,"secret_versions":refs or {}}

def release():
    return {"format":1,"revision":"a"*40,"environment":"rystem-lab","database_generation":"1"*32,
            "schema_version":12,"foundation_sha256":"b"*64,
            "keyring":{"account":"rystemlab","container":"private-keys","application_name":"rystem-lab",
                       "vault":"rystem-lab-vault","key_name":"wrapping-key","key_version":"2"*32},
            "workloads":{"administration":workload("c",{"backend-pfx":reference("admin-pfx"),
                          "backend-password":reference("admin-password")}),
                         "email-api":workload("c",{"api-pfx":reference("api-pfx"),
                          "api-password":reference("api-password")}),
                         "retention":workload("c")}}

class ReleaseReviewTests(unittest.TestCase):
    def setUp(self):
        self.current=release()
        self.target=copy.deepcopy(self.current)
        self.target["revision"]="d"*40
        self.target["workloads"]["email-api"]["image_digest"]="sha256:"+"d"*64

    def test_image_only_candidate(self):
        result=compare(self.current,self.target)
        self.assertTrue(result["imageOnlyCandidate"])
        self.assertEqual(["email-api"],result["changedWorkloads"])
        self.assertFalse(result["deployed"])
        self.assertTrue(result["requiresOperatorApproval"])

    def test_schema_keyring_secret_and_topology_changes_block(self):
        self.target["schema_version"]+=1
        self.target["keyring"]["key_version"]="3"*32
        self.target["workloads"]["email-api"]["secret_versions"]["api-pfx"]["version"]="4"*32
        del self.target["workloads"]["retention"]
        result=compare(self.current,self.target)
        self.assertFalse(result["imageOnlyCandidate"])
        self.assertEqual({"schema_version","keyring","workload_topology","email-api:secret_versions"},set(result["blockers"]))

    def test_invalid_extra_values_or_shared_secret_ref(self):
        for key,value in (("password","synthetic"),("format",True)):
            candidate=copy.deepcopy(self.target)
            candidate[key]=value
            with self.assertRaises(ValueError):
                validate(candidate)
        candidate=copy.deepcopy(self.target)
        candidate["workloads"]["email-api"]["secret_versions"]["api-pfx"]["name"]="ADMIN-PFX"
        with self.assertRaises(ValueError):
            validate(candidate)
        candidate=copy.deepcopy(self.target)
        candidate["workloads"]["admin-portal"]=workload("e")
        with self.assertRaises(ValueError):
            validate(candidate)

    def test_private_regular_input_and_duplicate_json_fields(self):
        with tempfile.TemporaryDirectory() as tmp:
            path=Path(tmp)/"candidate.json"
            path.write_text(json.dumps(self.current),encoding="ascii")
            path.chmod(0o600)
            self.assertEqual(self.current,read(path))
            path.chmod(0o644)
            with self.assertRaises(ValueError):
                read(path)
            path.chmod(0o600)
            path.write_text('{"format":1,"format":1}',encoding="ascii")
            with self.assertRaises(ValueError):
                read(path)

    def test_mtls_optional_pair_and_ca_are_versioned_rollback_boundaries(self):
        for candidate in (self.current,self.target):
            candidate["workloads"]["metrics-collector"]=workload("e",{
                "server-crt":reference("metrics-cert"),"server-key":reference("metrics-key"),
                "client-ca":reference("metrics-client-ca")})
            candidate["workloads"]["email-api"]["secret_versions"].update({
                "metrics-client-pfx":reference("api-client-pfx"),
                "metrics-client-password":reference("api-client-password")})
        self.assertTrue(compare(self.current,self.target)["imageOnlyCandidate"])
        self.target["workloads"]["metrics-collector"]["secret_versions"]["client-ca"]["version"]="2"*32
        self.target["workloads"]["email-api"]["secret_versions"]["metrics-client-pfx"]["version"]="3"*32
        report=compare(self.current,self.target)
        self.assertFalse(report["imageOnlyCandidate"])
        self.assertEqual({"metrics-collector:secret_versions","email-api:secret_versions"},set(report["blockers"]))

    def test_refuse_partial_client_pair_or_missing_receiver_ca(self):
        candidate=copy.deepcopy(self.current)
        candidate["workloads"]["retention"]["secret_versions"]["metrics-client-pfx"]=reference("retention-client")
        with self.assertRaises(ValueError):
            validate(candidate)
        candidate["workloads"]["retention"]["secret_versions"]["metrics-client-password"]=reference("retention-password")
        with self.assertRaises(ValueError):
            validate(candidate)
        candidate["workloads"]["metrics-collector"]=workload("e",{
            "server-crt":reference("metrics-cert"),"server-key":reference("metrics-key")})
        with self.assertRaises(ValueError):
            validate(candidate)
        candidate["workloads"]["metrics-collector"]["secret_versions"]["client-ca"]=reference("metrics-client-ca")
        validate(candidate)
        candidate["workloads"]["email-api"]["secret_versions"].update({
            "metrics-client-pfx":reference("RETENTION-CLIENT"),
            "metrics-client-password":reference("api-client-password")})
        with self.assertRaises(ValueError):
            validate(candidate)
