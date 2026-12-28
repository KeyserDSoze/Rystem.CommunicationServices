#!/usr/bin/env python3
"""Offline render of reviewed separate NGINX edge references; no deployment."""
import argparse
import ipaddress
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile

ROOT=Path(__file__).resolve().parents[2]/"deploy/nginx"
LABEL=re.compile(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\Z")

def dns_name(value, fqdn=True):
    if not isinstance(value,str) or not 1<=len(value)<=253:
        raise ValueError()
    labels=value.split(".")
    if (fqdn and len(labels)<2) or not all(LABEL.fullmatch(label) for label in labels):
        raise ValueError()
    if not any(c.isalpha() for c in labels[-1]):
        raise ValueError()
    try:
        ipaddress.ip_address(value)
    except ValueError:
        return value
    raise ValueError()

def port(value):
    if type(value) is not int or not 1<=value<=65535:
        raise ValueError()
    return value

def replace_once(text,old,new):
    if text.count(old)!=1:
        raise ValueError("Reference directive changed; review template")
    return text.replace(old,new,1)

def render_pair(kind, host, target, tls_name, upstream_port):
    if kind not in ("admin","email"):
        raise ValueError()
    dns_name(host)
    dns_name(target,fqdn=False)
    dns_name(tls_name)
    port(upstream_port)
    if host in (target,tls_name):
        raise ValueError()
    placeholder="admin.example.test" if kind=="admin" else "mail.example.test"
    main_name="admin-nginx.conf" if kind=="admin" else "nginx.conf"
    proxy_names=("admin-proxy.conf",) if kind=="admin" else ("email-proxy.conf","upload-proxy.conf")
    main=(ROOT/main_name).read_text(encoding="ascii")
    main=replace_once(main,"server_name "+placeholder+";","server_name "+host+";")
    main=replace_once(main,"if ($host != "+placeholder+")","if ($host != "+host+")")
    result={"nginx.conf":main}
    for proxy_name in proxy_names:
        proxy=(ROOT/proxy_name).read_text(encoding="ascii")
        proxy=replace_once(proxy,"proxy_set_header Host "+placeholder+";","proxy_set_header Host "+host+";")
        proxy=replace_once(proxy,"proxy_ssl_name application.internal;","proxy_ssl_name "+tls_name+";")
        result[proxy_name]=replace_once(proxy,"proxy_pass https://application:8443;",
            "proxy_pass https://"+target+":"+str(upstream_port)+";")
    # Keep path, method, header and TLS-verification policies byte-for-byte
    # outside the exact substitution sites.
    return result

def prepare(output,admin_host,email_host,admin_upstream,email_upstream,
            admin_tls,email_tls,admin_port=8443,email_port=8443):
    dns_name(admin_host)
    dns_name(email_host)
    if admin_host==email_host or any(name in (admin_host,email_host) for name in
                                     (admin_upstream,email_upstream,admin_tls,email_tls)):
        raise ValueError()
    pairs={
        "admin":render_pair("admin",admin_host,admin_upstream,admin_tls,admin_port),
        "email":render_pair("email",email_host,email_upstream,email_tls,email_port)
    }
    if not output.is_absolute() or output!=Path(os.path.normpath(output)):
        raise ValueError()
    if output.exists() or output.is_symlink() or any(not p.is_dir() or p.is_symlink() for p in output.parents):
        raise ValueError()
    # Trusted quiescent destination parent; no overwrite of a reviewed generation.
    work=Path(tempfile.mkdtemp(prefix=".edge-config-",dir=output.parent))
    try:
        for kind,configs in pairs.items():
            dest=work/kind
            dest.mkdir(mode=0o700)
            for name,text in configs.items():
                with (dest/name).open("x",encoding="ascii") as stream:
                    stream.write(text)
                (dest/name).chmod(0o644)
        if output.exists() or output.is_symlink():
            raise ValueError()
        work.rename(output)
    finally:
        if work.exists():
            shutil.rmtree(work)
    return {"prepared":True,"separateEdges":True,"deployed":False}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output",required=True,type=Path)
    for edge in ("admin","email"):
        parser.add_argument("--"+edge+"-host",required=True)
        parser.add_argument("--"+edge+"-upstream",required=True)
        parser.add_argument("--"+edge+"-tls-name",required=True)
        parser.add_argument("--"+edge+"-upstream-port",type=int,default=8443)
    args=parser.parse_args()
    try:
        result=prepare(args.output,args.admin_host,args.email_host,args.admin_upstream,args.email_upstream,
                       args.admin_tls_name,args.email_tls_name,args.admin_upstream_port,args.email_upstream_port)
    except (OSError,ValueError,TypeError,UnicodeError):
        print("Edge configuration preparation failed; review local settings.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0


def azure_secret_volume(configs):
    """Use native ACA Secret volume filenames; never add a secret value."""
    result=dict(configs)
    result["nginx.conf"]=replace_once(result["nginx.conf"],"/tls/edge.crt;","/tls/edge-crt;")
    result["nginx.conf"]=replace_once(result["nginx.conf"],"/tls/edge.key;","/tls/edge-key;")
    for proxy in (name for name in result if name!="nginx.conf"):
        result[proxy]=replace_once(result[proxy],"/tls/upstream-ca.crt;","/tls/upstream-ca;")
    return result

if __name__=="__main__":
    sys.exit(main())
