#!/usr/bin/env python3
"""Offline review of a conservative, image-only rollback candidate."""
import argparse
import json
import os
from pathlib import Path
import re
import stat
import sys

MAX_BYTES=65536
TOP={"format","revision","environment","database_generation","schema_version","keyring",
     "foundation_sha256","workloads"}
SLOTS={
    "health":set(),
    "administration":{"backend-pfx","backend-password"},
    "admin-portal":{"edge-crt","edge-key","upstream-ca"},
    "email-api":{"api-pfx","api-password"},
    "email-edge":{"edge-crt","edge-key","upstream-ca"},
    "dispatch":{"DkimWrappingKey","SmtpPassword"},
    "dns-refresh":set(),
    "retention":set(),
    "metrics-collector":{"server-crt","server-key"}
}
REQUIRES={"admin-portal":"administration","email-edge":"email-api"}
METRICS_PUBLISHERS={"email-api","dispatch","dns-refresh","retention"}
METRICS_CLIENT_SLOTS={"metrics-client-pfx","metrics-client-password"}

def require(condition):
    if not condition:
        raise ValueError()

def matches(pattern,value):
    return isinstance(value,str) and re.fullmatch(pattern,value) is not None

def exact(value,keys):
    require(isinstance(value,dict) and set(value)==keys)

def unique_object(pairs):
    result={}
    for key,value in pairs:
        require(key not in result)
        result[key]=value
    return result

def version(value):
    return matches(r"[0-9a-f]{32}",value) and value!="0"*32

def sha(value):
    return matches(r"[0-9a-f]{64}",value) and value!="0"*64

def identifier(value):
    return matches(r"[a-z0-9][a-z0-9-]{1,61}[a-z0-9]",value)

def validate(value):
    exact(value,TOP)
    require(type(value["format"]) is int and value["format"]==1)
    require(matches(r"[0-9a-f]{40}",value["revision"]) and value["revision"]!="0"*40)
    require(identifier(value["environment"]))
    require(version(value["database_generation"]))
    require(type(value["schema_version"]) is int and 1<=value["schema_version"]<=2147483647)
    require(sha(value["foundation_sha256"]))
    workloads=value["workloads"]
    require(isinstance(workloads,dict) and bool(workloads) and set(workloads)<=set(SLOTS))
    require(all(edge not in workloads or dependency in workloads for edge,dependency in REQUIRES.items()))
    ring=value["keyring"]
    if "administration" in workloads:
        exact(ring,{"account","container","application_name","vault","key_name","key_version"})
        require(matches(r"[a-z0-9]{3,24}",ring["account"]))
        require(identifier(ring["container"]) and "--" not in ring["container"])
        require(matches(r"[A-Za-z0-9][A-Za-z0-9._-]{7,79}",ring["application_name"]))
        require(matches(r"[a-z][a-z0-9-]{1,22}[a-z0-9]",ring["vault"]))
        require(matches(r"[A-Za-z0-9-]{1,127}",ring["key_name"]) and version(ring["key_version"]))
    else:
        require(ring is None)
    all_names=set()
    collector_requires_client=False
    publishers_with_credentials=set()
    for profile,item in workloads.items():
        exact(item,{"image_digest","runtime_config_sha256","secret_versions"})
        require(matches(r"sha256:[0-9a-f]{64}",item["image_digest"]) and sha(item["image_digest"][7:]))
        require(sha(item["runtime_config_sha256"]))
        refs=item["secret_versions"]
        require(isinstance(refs,dict))
        slots=set(refs)
        base=SLOTS[profile]
        if profile=="metrics-collector" and slots==base|{"client-ca"}:
            collector_requires_client=True
        elif profile in METRICS_PUBLISHERS and slots==base|METRICS_CLIENT_SLOTS:
            publishers_with_credentials.add(profile)
        else:
            exact(refs,base)
        for reference in refs.values():
            exact(reference,{"name","version"})
            name=reference["name"]
            require(matches(r"[A-Za-z0-9-]{1,127}",name) and version(reference["version"]))
            require(name.lower() not in all_names)
            all_names.add(name.lower())
    require(not publishers_with_credentials or collector_requires_client)
    return value

def read_json(path):
    require(path.is_absolute() and path==Path(os.path.normpath(path)))
    for parent in path.parents:
        require(parent.is_dir() and not parent.is_symlink())
    fd=os.open(path,os.O_RDONLY|os.O_NOFOLLOW|os.O_NONBLOCK)
    with os.fdopen(fd,"rb") as stream:
        info=os.fstat(stream.fileno())
        require(stat.S_ISREG(info.st_mode) and info.st_nlink==1 and info.st_uid==os.geteuid()
                and stat.S_IMODE(info.st_mode)==0o600 and 0<info.st_size<=MAX_BYTES)
        raw=stream.read(MAX_BYTES+1)
        after=os.fstat(stream.fileno())
        require(len(raw)==info.st_size and (info.st_ino,info.st_dev,info.st_mtime_ns,info.st_ctime_ns,info.st_size)==
                (after.st_ino,after.st_dev,after.st_mtime_ns,after.st_ctime_ns,after.st_size))
    return json.loads(raw.decode("ascii"),object_pairs_hook=unique_object)

def read(path):
    return validate(read_json(path))

def compare(current,target):
    validate(current)
    validate(target)
    blockers=[]
    for field in ("environment","database_generation","schema_version","keyring","foundation_sha256"):
        if current[field]!=target[field]:
            blockers.append(field)
    if set(current["workloads"])!=set(target["workloads"]):
        blockers.append("workload_topology")
    changed=[]
    for profile in sorted(set(current["workloads"]) & set(target["workloads"])):
        old,new=current["workloads"][profile],target["workloads"][profile]
        if old["runtime_config_sha256"]!=new["runtime_config_sha256"]:
            blockers.append(profile+":runtime_config")
        if old["secret_versions"]!=new["secret_versions"]:
            blockers.append(profile+":secret_versions")
        if old["image_digest"]!=new["image_digest"]:
            changed.append(profile)
    if current["revision"]==target["revision"] or not changed:
        blockers.append("no_distinct_image_release")
    return {"imageOnlyCandidate":not blockers,"blockers":blockers,"changedWorkloads":changed,
            "requiresOperatorApproval":True,"deployed":False}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--current",required=True,type=Path)
    parser.add_argument("--target",required=True,type=Path)
    args=parser.parse_args()
    try:
        report=compare(read(args.current),read(args.target))
    except (OSError,ValueError,TypeError,UnicodeError,RecursionError):
        print("Release review refused; review private manifest inputs.",file=sys.stderr)
        return 1
    print(json.dumps(report,separators=(",",":")))
    return 0 if report["imageOnlyCandidate"] else 2

if __name__=="__main__":
    sys.exit(main())
