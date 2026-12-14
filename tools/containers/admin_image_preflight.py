#!/usr/bin/env python3
"""Offline structural checks for the packaged private administrative overlay."""
import argparse
import json
import os
from pathlib import Path
import re
import sys
from admin_preflight import separate,port
from preflight import private,read_paths,DIRECTORIES
from render_edges import render_pair

REQUIRED={"RYSTEM_ADMIN_PORTAL_IMAGE","RYSTEM_ADMIN_CONFIG_DIR","RYSTEM_ADMIN_TLS_DIR",
          "RYSTEM_ADMIN_HOST","RYSTEM_ADMIN_UPSTREAM_TLS_NAME"}
ALLOWED=REQUIRED|{"RYSTEM_ADMIN_HTTPS_PORT"}

def paths(path):
    info=private(path,0o600,os.geteuid())
    if not 0<info.st_size<=8192:
        raise ValueError()
    with path.open("rb") as stream:
        raw=stream.read(8193)
    if len(raw)!=info.st_size or b"\r" in raw:
        raise ValueError()
    result={}
    for line in raw.decode("ascii").split("\n"):
        if not line or line.startswith("#"):
            continue
        key,sep,value=line.partition("=")
        if not sep or key not in ALLOWED or key in result or not re.fullmatch(r"[A-Za-z0-9_./:@+\-]+",value):
            raise ValueError()
        result[key]=value
    if not REQUIRED<=result.keys():
        raise ValueError()
    return result

def check(base_file,admin_file,uid=101):
    base=read_paths(base_file)
    admin=paths(admin_file)
    if uid<=0 or not re.fullmatch(r"[a-z0-9][a-z0-9./:_-]*@sha256:[0-9a-f]{64}",admin["RYSTEM_ADMIN_PORTAL_IMAGE"]):
        raise ValueError()
    if port(admin.get("RYSTEM_ADMIN_HTTPS_PORT","9443"))==port(base.get("RYSTEM_HTTPS_PORT","8443")):
        raise ValueError()
    tls=Path(admin["RYSTEM_ADMIN_TLS_DIR"])
    config=Path(admin["RYSTEM_ADMIN_CONFIG_DIR"])
    separate([tls,config,base_file,admin_file,Path(base["RYSTEM_RUNTIME_ENV"])] +
             [Path(base["RYSTEM_"+name]) for name in DIRECTORIES])
    private(tls,0o700,uid,directory=True)
    private(config,0o700,os.geteuid(),directory=True)
    if {p.name for p in tls.iterdir()}!={"edge.crt","edge.key","upstream-ca.crt"}:
        raise ValueError()
    for name in ("edge.crt","edge.key","upstream-ca.crt"):
        info=private(tls/name,0o600,uid)
        if info.st_nlink!=1 or not 0<info.st_size<=1024*1024:
            raise ValueError()
    # Compose reference topology has a fixed backend service DNS name/port.
    expected=render_pair("admin",admin["RYSTEM_ADMIN_HOST"],"application",
                         admin["RYSTEM_ADMIN_UPSTREAM_TLS_NAME"],8443)
    if {p.name for p in config.iterdir()}!=set(expected):
        raise ValueError()
    for name,value in expected.items():
        path=config/name
        info=private(path,0o644,os.geteuid())
        raw=value.encode("ascii")
        if info.st_nlink!=1 or info.st_size!=len(raw):
            raise ValueError()
        with path.open("rb") as stream:
            if stream.read(len(raw)+1)!=raw:
                raise ValueError()
    return {"valid":True,"structuralOnly":True,"imageVerified":False}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base_paths",type=Path)
    parser.add_argument("admin_paths",type=Path)
    args=parser.parse_args()
    try:
        result=check(args.base_paths,args.admin_paths)
    except (OSError,ValueError,TypeError,UnicodeError):
        print("Packaged portal preflight failed; review private configuration.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
