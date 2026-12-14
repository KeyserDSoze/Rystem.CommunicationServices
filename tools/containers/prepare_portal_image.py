#!/usr/bin/env python3
"""Stage a minimal, verified, secret-free administrative portal build context."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import sys
import tempfile
from portal_release import verify, load, revision
from render_edges import render_pair, azure_secret_volume

ROOT=Path(__file__).resolve().parents[2]
CONFIGS=("admin-nginx.conf","admin-proxy.conf")

def prepare(portal, manifest, commit, image, target, admin_host=None, upstream=None, tls_name=None, upstream_port=8443, azure_volume=False):
    settings=(admin_host,upstream,tls_name)
    if any(v is not None for v in settings) and not all(v is not None for v in settings):
        raise ValueError()
    if admin_host is None and upstream_port!=8443:
        raise ValueError()
    rendered=render_pair('admin',admin_host,upstream,tls_name,upstream_port) if admin_host is not None else None
    if azure_volume:
        if rendered is None:
            raise ValueError()
        rendered=azure_secret_volume(rendered)
    revision(commit)
    if not re.fullmatch(r"[a-z0-9][a-z0-9./:_-]*@sha256:[0-9a-f]{64}",image):
        raise ValueError()
    if not target.is_absolute() or target!=Path(os.path.normpath(target)):
        raise ValueError()
    for parent in reversed(target.parents):
        if not parent.is_dir() or parent.is_symlink():
            raise ValueError()
    if target.exists() or target.is_symlink() or target==portal or portal in target.parents:
        raise ValueError()
    verify(portal,manifest,commit)
    reviewed=load(manifest)
    if reviewed["commit"]!=commit:
        raise ValueError()
    # Caller must control and quiesce source tree and destination parent.
    # Publish only after re-verifying the exact staged bytes.
    work=Path(tempfile.mkdtemp(prefix=".portal-context-",dir=target.parent))
    try:
        staged=work/"portal"
        staged.mkdir(mode=0o755)
        for item in reviewed["files"]:
            source=portal/item["path"]
            dest=staged/item["path"]
            dest.parent.mkdir(parents=True,exist_ok=True)
            with source.open("rb") as stream, dest.open("xb") as out:
                data=stream.read(item["size"]+1)
                if len(data)!=item["size"] or hashlib.sha256(data).hexdigest()!=item["sha256"]:
                    raise ValueError()
                out.write(data)
            dest.chmod(0o644)
        for directory in [staged,*[p for p in staged.rglob("*") if p.is_dir()]]:
            directory.chmod(0o755)
        # Recheck the manifest independently of the source tree.
        copied=work/"portal-release.json"
        copied.write_bytes(manifest.read_bytes())
        copied.chmod(0o644)
        verify(staged,copied,commit)
        for name in CONFIGS:
            source=ROOT/"deploy/nginx"/name
            if source.is_symlink() or not source.is_file():
                raise ValueError()
            data=source.read_bytes() if rendered is None else rendered["nginx.conf" if name=="admin-nginx.conf" else name].encode("ascii")
            (work/name).write_bytes(data)
        # Review metadata stays outside the actual Docker context.
        receipt={"version":1,"portalCommit":commit,"baseImage":image,
                 "tlsLayout":"azure-secret-volume" if azure_volume else "pem-files",
                 "portalManifestSha256":hashlib.sha256(copied.read_bytes()).hexdigest(),
                 "configs":{name:hashlib.sha256((work/name).read_bytes()).hexdigest() for name in CONFIGS}}
        (work/"context-review.json").write_text(json.dumps(receipt,sort_keys=True,separators=(",",":"))+"\n",encoding="ascii")
        (work/"Dockerfile").write_text(
            "FROM "+image+"\n"
            "LABEL org.opencontainers.image.revision="+commit+"\n"
            "COPY --chown=0:0 portal/ /portal/\n"
            "COPY --chown=0:0 admin-nginx.conf /etc/nginx/nginx.conf\n"
            "COPY --chown=0:0 admin-proxy.conf /etc/nginx/admin-proxy.conf\n"
            "USER 101:101\nEXPOSE 8443\n"
            'ENTRYPOINT ["nginx","-g","daemon off;"]\n',encoding="ascii")
        (work/".dockerignore").write_text(
            "*\n!Dockerfile\n!portal/\n!portal/**\n!admin-nginx.conf\n!admin-proxy.conf\n",encoding="ascii")
        if target.exists() or target.is_symlink():
            raise ValueError()
        work.rename(target)
    finally:
        if work.exists():
            shutil.rmtree(work)
    return {"prepared":True,"files":len(reviewed["files"]),"imageBuilt":False}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--portal",required=True,type=Path)
    parser.add_argument("--manifest",required=True,type=Path)
    parser.add_argument("--commit",required=True)
    parser.add_argument("--nginx-image",required=True)
    parser.add_argument("--output",required=True,type=Path)
    parser.add_argument("--admin-host")
    parser.add_argument("--upstream")
    parser.add_argument("--tls-name")
    parser.add_argument("--upstream-port",type=int,default=8443)
    parser.add_argument("--azure-secret-volume",action="store_true")
    args=parser.parse_args()
    try:
        print(json.dumps(prepare(args.portal,args.manifest,args.commit,args.nginx_image,args.output,args.admin_host,args.upstream,args.tls_name,args.upstream_port,args.azure_secret_volume),separators=(",",":")))
    except (OSError,ValueError,TypeError,UnicodeError):
        print("Portal build context preparation failed; review local artifact.",file=sys.stderr)
        return 1
    return 0

if __name__=="__main__":
    sys.exit(main())
