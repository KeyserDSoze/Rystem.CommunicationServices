#!/usr/bin/env python3
"""Stage a minimal reviewed email-only edge image context, without credentials."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
from render_edges import render_pair, replace_once, azure_secret_volume

def prepare(output, image, host, upstream, tls_name, upstream_port=10443):
    if not re.fullmatch(r"[a-z0-9][a-z0-9./:_-]*@sha256:[0-9a-f]{64}", image):
        raise ValueError()
    configs=azure_secret_volume(render_pair("email",host,upstream,tls_name,upstream_port))
    # ACA does not supply a stable, individually trusted proxy source address.
    # Do not claim original-client identity; use the actual backend peer bucket.
    proxy=replace_once(configs["email-proxy.conf"],
        "proxy_set_header X-Forwarded-For $remote_addr;",
        'proxy_set_header X-Forwarded-For "";')
    configs["email-proxy.conf"]=replace_once(proxy,"proxy_hide_header Cache-Control;",
        "proxy_hide_header Cache-Control;\nproxy_hide_header X-Accel-Redirect;\nproxy_ignore_headers X-Accel-Redirect;")
    if not output.is_absolute() or output!=Path(os.path.normpath(output)):
        raise ValueError()
    if output.exists() or output.is_symlink() or any(not p.is_dir() or p.is_symlink() for p in output.parents):
        raise ValueError()
    work=Path(tempfile.mkdtemp(prefix=".email-edge-context-",dir=output.parent))
    try:
        for name,value in configs.items():
            (work/name).write_text(value,encoding="ascii")
        (work/"Dockerfile").write_text(
            "FROM "+image+"\n"
            "COPY --chown=0:0 nginx.conf /etc/nginx/nginx.conf\n"
            "COPY --chown=0:0 email-proxy.conf /etc/nginx/email-proxy.conf\n"
            "USER 101:101\nEXPOSE 8443\n"
            'ENTRYPOINT ["nginx","-g","daemon off;"]\n',encoding="ascii")
        (work/".dockerignore").write_text(
            "*\n!Dockerfile\n!nginx.conf\n!email-proxy.conf\n",encoding="ascii")
        receipt={"version":1,"baseImage":image,"host":host,"upstream":upstream,
                 "upstreamPort":upstream_port,"tlsName":tls_name,"clientIdentity":"backend-peer-only","tlsLayout":"azure-secret-volume",
                 "sha256":{name:hashlib.sha256((work/name).read_bytes()).hexdigest()
                           for name in ("Dockerfile","nginx.conf","email-proxy.conf",".dockerignore")}}
        (work/"context-review.json").write_text(json.dumps(receipt,sort_keys=True,separators=(",",":"))+"\n",encoding="ascii")
        if output.exists() or output.is_symlink():
            raise ValueError()
        work.rename(output)
    finally:
        if work.exists():
            shutil.rmtree(work)
    return {"prepared":True,"imageBuilt":False,"publicIngressCreated":False}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output",required=True,type=Path)
    parser.add_argument("--nginx-image",required=True)
    parser.add_argument("--host",required=True)
    parser.add_argument("--upstream",required=True)
    parser.add_argument("--tls-name",required=True)
    parser.add_argument("--upstream-port",type=int,default=10443)
    args=parser.parse_args()
    try:
        result=prepare(args.output,args.nginx_image,args.host,args.upstream,args.tls_name,args.upstream_port)
    except (OSError,ValueError,TypeError,UnicodeError):
        print("Email edge context preparation failed; review local configuration.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
