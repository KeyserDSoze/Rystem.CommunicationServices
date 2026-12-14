#!/usr/bin/env python3
"""Offline review of a public-facing email edge candidate; no DNS or deployment."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from check_admin_tls import read, certificates, openssl, dns_name, check
from prepare_email_edge_image import context_files, receipt_bytes

RESERVED_SUFFIXES={"localhost","local","internal","test","example","invalid","onion","arpa","lan"}

def public_host_shape(host):
    dns_name(host)
    suffix=host.split(".")[-1]
    if suffix in RESERVED_SUFFIXES or not re.fullmatch(r"[a-z][a-z0-9-]{1,62}",suffix):
        raise ValueError()
    # Syntax only: does not establish registry eligibility, DNS ownership or
    # actual public DNS. The operator must independently verify those facts.

def certificate_digest(pem):
    der=openssl("x509","-outform","DER",data=pem)
    return hashlib.sha256(der).hexdigest()

def verify_tls(tls,edge_trust,host,days):
    result=check(tls,edge_trust,host,days)
    leaf=certificates(read(tls/"edge.crt"))[0]
    anchors=certificates(read(edge_trust))
    upstream=certificates(read(tls/"upstream-ca.crt"))
    if {certificate_digest(cert) for cert in anchors} & {certificate_digest(cert) for cert in upstream}:
        raise ValueError()
    # Require exactly the requested DNS SAN, no wildcard or extra SANs, and
    # an explicit non-CA TLS server leaf.
    with tempfile.TemporaryDirectory() as work:
        path=Path(work)/"leaf.pem"
        path.write_bytes(leaf)
        san=openssl("x509","-in",path,"-noout","-ext","subjectAltName").decode("ascii").splitlines()
        if len(san)<2 or "".join(san[1:]).strip()!="DNS:"+host:
            raise ValueError()
        basic=openssl("x509","-in",path,"-noout","-ext","basicConstraints")
        eku=openssl("x509","-in",path,"-noout","-ext","extendedKeyUsage")
        if b"CA:FALSE" not in basic or b"TLS Web Server Authentication" not in eku:
            raise ValueError()
    return result

def review(context,tls,edge_trust,host,upstream,tls_name,base_image,edge_digest,days=30):
    public_host_shape(host)
    if tls_name!="email-api.internal" or not re.fullmatch(r"sha256:[0-9a-f]{64}",edge_digest) or edge_digest.endswith("0"*64):
        raise ValueError()
    for path in (context,tls):
        if not path.is_absolute() or path.is_symlink() or not path.is_dir() or any(parent.is_symlink() for parent in path.parents):
            raise ValueError()
    if context==tls or context in tls.parents or tls in context.parents or edge_trust==context or context in edge_trust.parents:
        raise ValueError()
    expected=context_files(base_image,host,upstream,tls_name,10443)
    if {p.name for p in context.iterdir()} != set(expected)|{"context-review.json"}:
        raise ValueError()
    for name,value in expected.items():
        if read(context/name)!=value.encode("ascii"):
            raise ValueError()
    if read(context/"context-review.json")!=receipt_bytes(expected,base_image,host,upstream,tls_name,10443):
        raise ValueError()
    if {p.name for p in tls.iterdir()}!={"edge.crt","edge.key","upstream-ca.crt"}:
        raise ValueError()
    verify_tls(tls,edge_trust,host,days)
    return {"contextVerified":True,"edgeTlsVerifiedOffline":True,"independentTrustAnchors":True,
            "imageDigestShapeVerified":True,"imageBindingVerified":False,"publicDnsVerified":False,
            "publicIngressCreated":False,"requiresOperatorApproval":True}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--context",type=Path,required=True)
    parser.add_argument("--tls-dir",type=Path,required=True)
    parser.add_argument("--edge-trust",type=Path,required=True)
    parser.add_argument("--host",required=True)
    parser.add_argument("--upstream",required=True)
    parser.add_argument("--tls-name",default="email-api.internal")
    parser.add_argument("--nginx-image",required=True)
    parser.add_argument("--edge-image-digest",required=True)
    parser.add_argument("--minimum-days",type=int,default=30)
    args=parser.parse_args()
    try:
        result=review(args.context,args.tls_dir,args.edge_trust,args.host,args.upstream,args.tls_name,
                      args.nginx_image,args.edge_image_digest,args.minimum_days)
    except (OSError,ValueError,TypeError,UnicodeError,subprocess.SubprocessError):
        print("Email edge release review refused; review private configuration.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
