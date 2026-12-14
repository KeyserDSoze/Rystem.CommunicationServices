#!/usr/bin/env python3
"""Review a certificate-only edge rotation without changing a deployment."""
import argparse
import copy
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import subprocess
import sys
from check_admin_tls import read, certificates, openssl
from review_email_edge_release import public_host_shape, verify_tls, certificate_digest

sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"azure"))
from release_rollback import read as read_release, validate, require

EDGE_SLOTS={"edge-crt","edge-key"}
TLS_FILES={"edge.crt","edge.key","upstream-ca.crt"}

def review_pins(current,candidate,profile):
    validate(current)
    validate(candidate)
    require(profile in {"admin-portal","email-edge"})
    require(profile in current["workloads"] and profile in candidate["workloads"])
    # The source commit and image digests stay unchanged: this is a
    # certificate-only maintenance operation, not a software release.
    before=current["workloads"][profile]["secret_versions"]
    after=candidate["workloads"][profile]["secret_versions"]
    normalized=copy.deepcopy(candidate)
    for slot in EDGE_SLOTS:
        require(before[slot]["name"]==after[slot]["name"])
        require(before[slot]["version"]!=after[slot]["version"])
        normalized["workloads"][profile]["secret_versions"][slot]=before[slot]
    require(normalized==current)

def expiry(pem):
    raw=openssl("x509","-noout","-enddate",data=pem).decode("ascii").strip()
    match=re.fullmatch(r"notAfter=([A-Z][a-z]{2})\s+([0-9]{1,2}) ([0-9]{2}):([0-9]{2}):([0-9]{2}) ([0-9]{4}) GMT",raw)
    require(match is not None)
    month,day,hour,minute,second,year=match.groups()
    months=("Jan","Feb","Mar","Apr","May","Jun","Jul","Aug","Sep","Oct","Nov","Dec")
    return datetime(int(year),months.index(month)+1,int(day),int(hour),int(minute),int(second),tzinfo=timezone.utc)

def directory(path):
    require(path.is_absolute() and path==path.resolve() and path.is_dir())
    require(not path.is_symlink() and {item.name for item in path.iterdir()}==TLS_FILES)
    require(all(not (path/name).is_symlink() for name in TLS_FILES))

def review(current,candidate,profile,host,previous,next_generation,trust,days=30):
    public_host_shape(host)
    require(type(days) is int and 1<=days<=90)
    review_pins(current,candidate,profile)
    directory(previous)
    directory(next_generation)
    require(previous!=next_generation and previous not in next_generation.parents and next_generation not in previous.parents)
    # The previous generation must still be a valid rollback candidate;
    # recovery from an already expired certificate requires a separate review.
    verify_tls(previous,trust,host,1)
    verify_tls(next_generation,trust,host,days)
    require(read(previous/"upstream-ca.crt")==read(next_generation/"upstream-ca.crt"))
    old_leaf=certificates(read(previous/"edge.crt"))[0]
    new_leaf=certificates(read(next_generation/"edge.crt"))[0]
    require(certificate_digest(old_leaf)!=certificate_digest(new_leaf))
    require(expiry(new_leaf)>expiry(old_leaf))
    return {"certificateOnlyCandidate":True,"profile":profile,
            "changedSlots":sorted(EDGE_SLOTS),"newLeafExpiresLater":True,
            "previousGenerationVerified":True,"upstreamTrustUnchanged":True,
            "vaultBindingVerified":False,"activated":False,"requiresOperatorApproval":True}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--current",type=Path,required=True)
    parser.add_argument("--candidate",type=Path,required=True)
    parser.add_argument("--profile",choices=["admin-portal","email-edge"],required=True)
    parser.add_argument("--host",required=True)
    parser.add_argument("--previous",type=Path,required=True)
    parser.add_argument("--next-generation",type=Path,required=True)
    parser.add_argument("--edge-trust",type=Path,required=True)
    parser.add_argument("--minimum-days",type=int,default=30)
    args=parser.parse_args()
    try:
        result=review(read_release(args.current),read_release(args.candidate),args.profile,args.host,
                      args.previous,args.next_generation,args.edge_trust,args.minimum_days)
    except (OSError,ValueError,TypeError,KeyError,UnicodeError,RecursionError,subprocess.SubprocessError):
        print("Certificate-only rotation review refused; review private metadata and TLS generations.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
