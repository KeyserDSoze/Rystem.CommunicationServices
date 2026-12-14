#!/usr/bin/env python3
"""Offline certificate and renewal readiness check; no issuance, reload or network."""
import argparse
import hmac
import json
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile

MAX_FILE = 1024*1024
PEM_CERT = re.compile(rb"-----BEGIN CERTIFICATE-----\r?\n[A-Za-z0-9+/=\r\n]+-----END CERTIFICATE-----")

def read(path, secret=False):
    if not path.is_absolute():
        raise ValueError()
    for part in (*reversed(path.parents), path):
        if stat.S_ISLNK(part.lstat().st_mode):
            raise ValueError()
    info=path.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_nlink!=1 or not 0<info.st_size<=MAX_FILE:
        raise ValueError()
    if secret and stat.S_IMODE(info.st_mode)!=0o600:
        raise ValueError()
    with path.open("rb") as stream:
        raw=stream.read(MAX_FILE+1)
    if len(raw)!=info.st_size:
        raise ValueError()
    return raw

def certificates(raw):
    certs=PEM_CERT.findall(raw)
    if not 1<=len(certs)<=16 or PEM_CERT.sub(b"",raw).strip():
        raise ValueError()
    return [c+b"\n" for c in certs]

def openssl(*args, data=None):
    run=subprocess.run(["openssl",*map(str,args)],input=data if data is not None else b"",
                       capture_output=True,timeout=10,check=True)
    if len(run.stdout)>MAX_FILE:
        raise ValueError()
    return run.stdout

def dns_name(host):
    if len(host)>253 or not all(re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?",label)
                                for label in host.split(".")) or "." not in host:
        raise ValueError()

def check(directory, trust, hostname, days):
    dns_name(hostname)
    if not 1<=days<=90:
        raise ValueError()
    if directory == trust or directory in trust.parents:
        raise ValueError()
    edge=certificates(read(directory/"edge.crt"))
    anchors=certificates(read(trust))
    upstream=certificates(read(directory/"upstream-ca.crt"))
    # Temporary copies contain public certificates only. The key stays in its
    # private source path and is not included in subprocess arguments as data.
    key=read(directory/"edge.key",secret=True)
    if not re.fullmatch(rb"-----BEGIN (?:PRIVATE KEY|RSA PRIVATE KEY|EC PRIVATE KEY)-----\r?\n[A-Za-z0-9+/=\r\n]+-----END (?:PRIVATE KEY|RSA PRIVATE KEY|EC PRIVATE KEY)-----\s*",key):
        raise ValueError()
    with tempfile.TemporaryDirectory() as work:
        root=Path(work)
        leaf=root/"leaf.pem"
        leaf.write_bytes(edge[0])
        ca=root/"trust.pem"
        ca.write_bytes(b"".join(anchors))
        verify_args=["verify","-no-CAfile","-no-CApath","-no-CAstore","-CAfile",ca,
                     "-purpose","sslserver","-verify_hostname",hostname]
        if len(edge)>1:
            chain=root/"chain.pem"
            chain.write_bytes(b"".join(edge[1:]))
            verify_args += ["-untrusted",chain]
        openssl(*verify_args,leaf)
        # Require a DNS SAN; do not rely on legacy common-name fallback.
        san=openssl("x509","-in",leaf,"-noout","-ext","subjectAltName")
        if b"DNS:" not in san:
            raise ValueError()
        cert_pub=openssl("x509","-in",leaf,"-pubkey","-noout")
        public_der=openssl("pkey","-pubin","-outform","DER",data=cert_pub)
        key_der=openssl("pkey","-passin","pass:","-pubout","-outform","DER",data=key)
        if not hmac.compare_digest(public_der,key_der):
            raise ValueError()
        for i, cert in enumerate(edge+anchors+upstream):
            path=root/f"cert-{i}.pem"
            path.write_bytes(cert)
            openssl("x509","-in",path,"-noout","-checkend",days*86400)
            # Every supplied trust anchor must be a CA, not an arbitrary leaf.
            if i>=len(edge) and b"CA:TRUE" not in openssl("x509","-in",path,"-noout","-ext","basicConstraints"):
                raise ValueError()
    return {"valid":True,"offlineOnly":True,"minimumRemainingDays":days,
            "edgeChainVerified":True,"keyMatches":True,"upstreamCaChecked":True}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tls-dir",required=True,type=Path)
    parser.add_argument("--edge-trust",required=True,type=Path)
    parser.add_argument("--hostname",required=True)
    parser.add_argument("--minimum-days",type=int,default=30)
    args=parser.parse_args()
    try:
        result=check(args.tls_dir,args.edge_trust,args.hostname,args.minimum_days)
    except (OSError,ValueError,subprocess.SubprocessError):
        print("TLS material verification failed; review private configuration.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
