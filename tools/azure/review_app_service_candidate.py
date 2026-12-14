#!/usr/bin/env python3
"""Offline review of App Service acceptance candidate metadata."""
import argparse
import json
from pathlib import Path
import sys
from release_rollback import read_json, exact, require, matches, sha

def review(value,name,digest,sku,profile="HealthOnly"):
    exact(value,{"review_only","name","hostname","repository","digest","sku","visibility","runtime_profile"})
    require(profile in {"HealthOnly","DatabaseCheck","KeyRingCheck","ProxyCheck"} and value["runtime_profile"]==profile)
    require(value["review_only"] is True)
    require(matches(r"[a-z][a-z0-9-]{1,58}[a-z0-9]",name) and "--" not in name)
    require(matches(r"sha256:[0-9a-f]{64}",digest) and sha(digest[7:]))
    require(sku in {"P0v3","P1v3"})
    require(value["name"]==name and value["digest"]==digest and value["sku"]==sku)
    require(value["repository"]=="rystem/application" and value["visibility"]=="private-endpoint")
    host=value["hostname"]
    require(isinstance(host,str))
    require(host==name+".azurewebsites.net" or matches(
        name+r"-[a-z0-9]{1,32}[.][a-z0-9]{2,40}[.]azurewebsites[.]net",host))
    return {"candidateMetadataMatches":True,"expectedProfile":profile,"deploymentVerified":False,
            "privateNetworkVerified":False,"requiresOperatorApproval":True}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--inventory",required=True,type=Path)
    parser.add_argument("--name",required=True)
    parser.add_argument("--digest",required=True)
    parser.add_argument("--sku",required=True)
    parser.add_argument("--profile",choices=["HealthOnly","DatabaseCheck","KeyRingCheck","ProxyCheck"],default="HealthOnly")
    args=parser.parse_args()
    try:
        result=review(read_json(args.inventory),args.name,args.digest,args.sku,args.profile)
    except (OSError,ValueError,TypeError,UnicodeError,RecursionError):
        print("App Service candidate review refused; review private metadata.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
