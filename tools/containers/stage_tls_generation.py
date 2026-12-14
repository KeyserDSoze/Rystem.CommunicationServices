#!/usr/bin/env python3
"""Stage externally issued TLS material in a new private, verified generation."""
import argparse
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
from check_admin_tls import read, check

def stage(output, leaf_chain, private_key, upstream_ca, edge_trust, hostname, days=30):
    if not output.is_absolute() or output!=Path(os.path.normpath(output)):
        raise ValueError()
    if output.exists() or output.is_symlink():
        raise ValueError()
    for parent in output.parents:
        if parent.is_symlink() or not parent.is_dir():
            raise ValueError()
    parent=output.parent.lstat()
    if parent.st_uid!=os.geteuid() or stat.S_IMODE(parent.st_mode)!=0o700:
        raise ValueError()
    # Sources must be reviewed, quiescent regular files. Never follow ACME
    # live symlinks; export a protected snapshot before invoking this tool.
    if len({leaf_chain,private_key,upstream_ca,edge_trust})!=4:
        raise ValueError()
    if private_key.lstat().st_uid!=os.geteuid():
        raise ValueError()
    if any(output==source or output in source.parents for source in (leaf_chain,private_key,upstream_ca,edge_trust)):
        raise ValueError()
    work=Path(tempfile.mkdtemp(prefix=".tls-generation-",dir=output.parent))
    try:
        for name,source,secret in (("edge.crt",leaf_chain,False),("edge.key",private_key,True),
                                   ("upstream-ca.crt",upstream_ca,False)):
            data=read(source,secret=secret)
            fd=os.open(work/name,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600)
            with os.fdopen(fd,"wb") as stream:
                stream.write(data)
                stream.flush()
                os.fsync(stream.fileno())
            (work/name).chmod(0o600)
        # Reuse actual chain/host/key/expiry verification on the staged bytes.
        report=check(work,edge_trust,hostname,days)
        if output.exists() or output.is_symlink():
            raise ValueError()
        # Destination parent must be controlled and quiescent; no concurrent
        # publisher. Rename exposes a complete generation, never a partial one.
        work.rename(output)
        return {**report,"staged":True,"activated":False}
    finally:
        if work.exists():
            shutil.rmtree(work)

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output",required=True,type=Path)
    parser.add_argument("--leaf-chain",required=True,type=Path)
    parser.add_argument("--private-key",required=True,type=Path)
    parser.add_argument("--upstream-ca",required=True,type=Path)
    parser.add_argument("--edge-trust",required=True,type=Path)
    parser.add_argument("--hostname",required=True)
    parser.add_argument("--minimum-days",type=int,default=30)
    args=parser.parse_args()
    try:
        result=stage(args.output,args.leaf_chain,args.private_key,args.upstream_ca,args.edge_trust,args.hostname,args.minimum_days)
    except (OSError,ValueError,TypeError,subprocess.SubprocessError):
        print("TLS generation staging failed; review protected local inputs.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
