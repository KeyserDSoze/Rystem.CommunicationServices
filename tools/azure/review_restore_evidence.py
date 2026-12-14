#!/usr/bin/env python3
"""Offline consistency review of backup, release and operator recovery evidence."""
import argparse
import hashlib
import json
from pathlib import Path
import sys
from release_rollback import read, read_json, exact, require, identifier, version, sha

# Import the repository's existing integrity implementation, not a second
# incompatible manifest format. Run from a trusted source checkout.
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"backup"))
import manifest as backup

CHECKS={"network_isolated","intake_stopped","dispatch_stopped","relay_egress_blocked",
        "roles_reviewed","tenant_isolation_reviewed","key_material_reviewed",
        "outbox_reconciled","artifact_restore_reviewed"}
FIELDS={"format","release_sha256","backup_generation","backup_manifest_sha256",
        "restored_environment","database_report_sha256","rpo_target_seconds",
        "rto_target_seconds","observed_rpo_seconds","observed_rto_seconds","checks"}
ROLE_COUNTS={"administration":0,"email-api":5,"dispatch":2,"dns-refresh":1,"retention":1}

def digest(data):
    return hashlib.sha256(data).hexdigest()

def canonical(value):
    return (json.dumps(value,sort_keys=True,separators=(",",":"),ensure_ascii=True)+"\n").encode("ascii")

def seconds(value,minimum):
    return type(value) is int and minimum<=value<=31*86400

def review(release, directory, database_report, evidence):
    exact(evidence,FIELDS)
    require(type(evidence["format"]) is int and evidence["format"]==1)
    require(version(evidence["backup_generation"]))
    require(all(sha(evidence[key]) for key in ("release_sha256","backup_manifest_sha256","database_report_sha256")))
    require(identifier(evidence["restored_environment"]) and evidence["restored_environment"]!=release["environment"])
    require(all(seconds(evidence[key],1) for key in ("rpo_target_seconds","rto_target_seconds")))
    require(all(seconds(evidence[key],0) for key in ("observed_rpo_seconds","observed_rto_seconds")))
    checks=evidence["checks"]
    exact(checks,CHECKS)
    require(all(type(value) is bool for value in checks.values()))
    exact(database_report,{"verified","schemaVersion","capabilityRoles"})
    require(database_report["verified"] is True)
    require(type(database_report["schemaVersion"]) is int and type(database_report["capabilityRoles"]) is int)
    require(bool(set(release["workloads"]) & set(ROLE_COUNTS)))
    required_roles=2+sum(count for profile,count in ROLE_COUNTS.items() if profile in release["workloads"])

    # Recompute actual backup hashes against the existing canonical manifest.
    # This can read substantial encrypted artifacts; require a quiescent generation.
    require(directory==Path(directory).resolve())
    data,entries=backup.build(directory,evidence["backup_generation"])
    require(backup.read_manifest(directory/backup.MANIFEST)==data)
    require(digest(data)==evidence["backup_manifest_sha256"])
    require(digest(canonical(release))==evidence["release_sha256"])
    require(digest(canonical(database_report))==evidence["database_report_sha256"])

    blockers=[]
    if database_report["schemaVersion"]!=release["schema_version"]:
        blockers.append("schema_version")
    if database_report["capabilityRoles"]!=required_roles:
        blockers.append("capability_count")
    if evidence["observed_rpo_seconds"]>evidence["rpo_target_seconds"]:
        blockers.append("rpo_target")
    if evidence["observed_rto_seconds"]>evidence["rto_target_seconds"]:
        blockers.append("rto_target")
    blockers.extend(sorted(key for key,value in checks.items() if not value))
    return {"metadataConsistent":True,"reviewCandidate":not blockers,"blockers":blockers,
            "backupArtifacts":len(entries),"requiredCapabilityCount":required_roles,
            "requiresOperatorApproval":True,"restorePerformed":False}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--release",required=True,type=Path)
    parser.add_argument("--backup-directory",required=True,type=Path)
    parser.add_argument("--database-report",required=True,type=Path)
    parser.add_argument("--evidence",required=True,type=Path)
    args=parser.parse_args()
    try:
        report=review(read(args.release),args.backup_directory,read_json(args.database_report),read_json(args.evidence))
    except (OSError,ValueError,TypeError,UnicodeError,RecursionError,RuntimeError):
        print("Restore evidence review refused; review private custody and metadata.",file=sys.stderr)
        return 1
    print(json.dumps(report,separators=(",",":")))
    return 0 if report["reviewCandidate"] else 2

if __name__=="__main__":
    sys.exit(main())
