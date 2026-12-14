import copy
from pathlib import Path
import tempfile
import unittest
from test_release_rollback import release, workload, reference
from review_restore_evidence import backup, canonical, digest, review, CHECKS
from release_rollback import validate

class RestoreEvidenceTests(unittest.TestCase):
    def setUp(self):
        temp=tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.directory=Path(temp.name)/"generation"
        self.directory.mkdir(mode=0o700)
        for name in backup.NAMES:
            path=self.directory/name
            path.write_bytes(b"synthetic encrypted fixture")
            path.chmod(0o600)
        self.release=release()
        self.release["workloads"]["metrics-collector"]=workload("e",{"server-crt":reference("metrics-cert"),
            "server-key":reference("metrics-key")})
        validate(self.release)
        self.generation="3"*32
        backup.seal(self.directory,self.generation,True)
        self.report={"verified":True,"schemaVersion":12,"capabilityRoles":8}
        self.evidence={"format":1,"release_sha256":digest(canonical(self.release)),
            "backup_generation":self.generation,"backup_manifest_sha256":digest(backup.read_manifest(self.directory/backup.MANIFEST)),
            "restored_environment":"rystem-restore","database_report_sha256":digest(canonical(self.report)),
            "rpo_target_seconds":3600,"rto_target_seconds":14400,
            "observed_rpo_seconds":120,"observed_rto_seconds":600,
            "checks":{key:True for key in CHECKS}}

    def invoke(self):
        return review(self.release,self.directory,self.report,self.evidence)

    def test_consistent_candidate_is_not_restore_proof(self):
        result=self.invoke()
        self.assertTrue(result["reviewCandidate"])
        self.assertEqual(8,result["requiredCapabilityCount"])
        self.assertEqual(6,result["backupArtifacts"])
        self.assertFalse(result["restorePerformed"])
        self.assertTrue(result["requiresOperatorApproval"])

    def test_objective_and_safety_attestation_block(self):
        self.evidence["observed_rto_seconds"]=14401
        self.evidence["checks"]["outbox_reconciled"]=False
        self.report["capabilityRoles"]=7
        self.evidence["database_report_sha256"]=digest(canonical(self.report))
        result=self.invoke()
        self.assertFalse(result["reviewCandidate"])
        self.assertEqual({"capability_count","rto_target","outbox_reconciled"},set(result["blockers"]))

    def test_modified_backup_or_release_refused(self):
        self.release["revision"]="c"*40
        with self.assertRaises(ValueError):
            self.invoke()
        self.release["revision"]="a"*40
        (self.directory/"database.enc").write_bytes(b"modified")
        with self.assertRaises(ValueError):
            self.invoke()

    def test_same_environment_and_unknown_fields_refused(self):
        original=copy.deepcopy(self.evidence)
        self.evidence["restored_environment"]=self.release["environment"]
        with self.assertRaises(ValueError):
            self.invoke()
        self.evidence=original
        self.evidence["checks"]["secret"]="synthetic"
        with self.assertRaises(ValueError):
            self.invoke()
