#!/usr/bin/env python3
"""Stage one explicitly reviewed Certbot renewal; never activate or issue."""
import argparse
from contextlib import contextmanager
import fcntl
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
    raw=os.readlink(link)
    target=archive/Path(raw).name
    match=re.fullmatch(stem+r"([1-9][0-9]{0,8})[.]pem",target.name)
    if match is None or raw not in (str(target),os.path.relpath(target,live)):
        raise ValueError()
    # Inspect the lexical archive target, rather than following an alias
    # that ultimately resolves back into an otherwise accepted archive.
    info=target.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_nlink!=1 or info.st_uid!=os.geteuid() or info.st_mode&0o022:
        raise ValueError()
    return target,match.group(1)

@contextmanager
def publication_lock(output):
    # Local Linux filesystem advisory lock on the directory inode.
    # No lock file or secret material is left in the generation directory.
    fd=os.open(output,os.O_RDONLY|os.O_DIRECTORY|os.O_NOFOLLOW|os.O_CLOEXEC)
    try:
        info=os.fstat(fd)
        named=output.lstat()
        if info.st_uid!=os.geteuid() or stat.S_IMODE(info.st_mode)!=0o700 or (info.st_dev,info.st_ino)!=(named.st_dev,named.st_ino):
            raise ValueError()
        fcntl.flock(fd,fcntl.LOCK_EX|fcntl.LOCK_NB)
        yield
    finally:
        os.close(fd)

def renewal(root,lineage,host,output,upstream,trust,environment,days=30):
    owned_directory(output,private=True)
    with publication_lock(output):
        return stage_locked(root,lineage,host,output,upstream,trust,environment,days)

def stage_locked(root,lineage,host,output,upstream,trust,environment,days):
    public_host_shape(host)
    if not re.fullmatch(r"[a-z0-9][a-z0-9.-]{0,126}",lineage) or ".." in lineage:
        raise ValueError()
    owned_directory(root)
    owned_directory(output,private=True)
    owned_directory(root/"live")
    owned_directory(root/"archive")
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
