#!/usr/bin/env python3
"""Stage one explicitly reviewed Certbot renewal; never activate or issue."""
import argparse
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import json
from check_admin_tls import read
from stage_tls_generation import stage
from review_email_edge_release import public_host_shape, verify_tls

def owned_directory(path, private=False):
    if not path.is_absolute() or path!=Path(os.path.normpath(path)):
        raise ValueError()
    for part in (*reversed(path.parents),path):
        info=part.lstat()
        if not stat.S_ISDIR(info.st_mode):
            raise ValueError()
    info=path.lstat()
    if info.st_uid!=os.geteuid() or stat.S_IMODE(info.st_mode)&0o022:
        raise ValueError()
    if private and stat.S_IMODE(info.st_mode)!=0o700:
        raise ValueError()

def archive_file(live,archive,stem):
    link=live/(stem+".pem")
    if not link.is_symlink() or link.lstat().st_uid!=os.geteuid():
        raise ValueError()
    target=link.resolve(strict=True)
    match=re.fullmatch(stem+r"([1-9][0-9]{0,8})[.]pem",target.name)
    if target.parent!=archive or match is None:
        raise ValueError()
    # Resolve only the expected Certbot link. The actual archive file
    # must itself be a regular, nonlinked, operator-owned file.
    if (archive/target.name).is_symlink() or target.lstat().st_uid!=os.geteuid():
        raise ValueError()
    if target.lstat().st_mode&0o022:
        raise ValueError()
    return target,match.group(1)

def renewal(root,lineage,host,output,upstream,trust,environment,days=30):
    public_host_shape(host)
    if not re.fullmatch(r"[a-z0-9][a-z0-9.-]{0,126}",lineage) or ".." in lineage:
        raise ValueError()
    owned_directory(root)
    owned_directory(output,private=True)
    live=root/"live"/lineage
    archive=root/"archive"/lineage
    owned_directory(live)
    owned_directory(archive)
    if environment.get("RENEWED_LINEAGE")!=str(live) or environment.get("RENEWED_DOMAINS","").split()!=[host]:
        raise ValueError()
    if root==output or root in output.parents or output in root.parents:
        raise ValueError()
    chain,n=archive_file(live,archive,"fullchain")
    key,m=archive_file(live,archive,"privkey")
    if n!=m:
        raise ValueError()
    target=output/("generation-"+n)
    work=Path(tempfile.mkdtemp(prefix=".certbot-stage-",dir=output))
    try:
        # Stage privately first; only publish after all checks, including
        # exact SAN and independent trust, have passed.
        candidate=work/"candidate"
        stage(candidate,chain,key,upstream,trust,host,days)
        verify_tls(candidate,trust,host,days)
        if archive_file(live,archive,"fullchain")!=(chain,n) or archive_file(live,archive,"privkey")!=(key,m):
            raise ValueError()
        if target.exists() or target.is_symlink():
            owned_directory(target,private=True)
            if {p.name for p in target.iterdir()}!={"edge.crt","edge.key","upstream-ca.crt"}:
                raise ValueError()
            for name in ("edge.crt","edge.key","upstream-ca.crt"):
                if read(target/name,secret=True)!=read(candidate/name,secret=True):
                    raise ValueError()
            return {"staged":True,"generation":int(n),"created":False,"activated":False}
        candidate.rename(target)
        return {"staged":True,"generation":int(n),"created":True,"activated":False}
    finally:
        shutil.rmtree(work)

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--certbot-root",type=Path,required=True)
    parser.add_argument("--lineage",required=True)
    parser.add_argument("--host",required=True)
    parser.add_argument("--output",type=Path,required=True)
    parser.add_argument("--upstream-ca",type=Path,required=True)
    parser.add_argument("--edge-trust",type=Path,required=True)
    parser.add_argument("--minimum-days",type=int,default=30)
    args=parser.parse_args()
    try:
        report=renewal(args.certbot_root,args.lineage,args.host,args.output,args.upstream_ca,args.edge_trust,os.environ,args.minimum_days)
    except (OSError,ValueError,TypeError,RuntimeError,subprocess.SubprocessError):
        print("Certificate renewal staging refused; review private lineage and trust.",file=sys.stderr)
        return 1
    print(json.dumps(report,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
