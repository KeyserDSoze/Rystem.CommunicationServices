#!/usr/bin/env python3
"""Compare reviewed release metadata with two Terraform review-only outputs."""
import argparse
import json
from pathlib import Path
import sys
from release_rollback import read, read_json, validate, exact, require, matches, version

NAME_SPECS={
    "health":(23,"health"),"administration":(23,"dbcheck"),
    "admin-portal":(23,"portal"),"email-api":(23,"emailapi"),
    "email-edge":(20,"email-edge"),"dispatch":(19,"dispatch"),
    "dns-refresh":(19,"dns-refresh"),"retention":(19,"retention"),
    "metrics-collector":(23,"metrics")
}
PORTS={"administration":8443,"admin-portal":9443,"email-api":10443,
       "email-edge":11443,"metrics-collector":4318}
EDGE_PROFILES={"admin-portal","email-edge"}

def repository(profile):
    return "rystem/"+(profile if profile in EDGE_PROFILES|{"metrics-collector"} else "application")

def app_name(prefix,profile):
    limit,suffix=NAME_SPECS[profile]
    return prefix[:limit].strip("-")+"-"+suffix

def reader_name(prefix,profile,slot):
    if slot in {"metrics-client-pfx","metrics-client-password"}:
        publisher="api" if profile=="email-api" else profile
        return prefix+"-metrics-"+publisher+"-client"
    return prefix+{
        "administration":"-backend-tls","admin-portal":"-portal-tls",
        "email-api":"-email-api-tls","email-edge":"-email-edge-tls",
        "metrics-collector":"-metrics-tls","dispatch":"-secret-reader"
    }[profile]

def reconcile(release,workload_inventory,secret_inventory,prefix,vault_name):
    validate(release)
    require(matches(r"[a-z][a-z0-9-]{1,22}[a-z0-9]",prefix) and "--" not in prefix)
    require(matches(r"[a-z][a-z0-9-]{1,22}[a-z0-9]",vault_name))
    exact(workload_inventory,{"review_only","workloads"})
    exact(secret_inventory,{"review_only","vault_name","pinned","unbound_grants","distinct_names"})
    require(workload_inventory["review_only"] is True and secret_inventory["review_only"] is True)
    require(secret_inventory["vault_name"]==vault_name and secret_inventory["distinct_names"] is True)
    require(release["keyring"] is None or release["keyring"]["vault"]==vault_name)
    apps=workload_inventory["workloads"]
    pins=secret_inventory["pinned"]
    require(isinstance(apps,dict) and isinstance(pins,dict) and isinstance(secret_inventory["unbound_grants"],dict))
    # A release-ready review has no name-scoped grant without an assigned pin.
    require(not secret_inventory["unbound_grants"])
    require(set(apps)==set(release["workloads"]))
    expected={}
    for profile,item in release["workloads"].items():
        app=apps[profile]
        exact(app,{"app_name","repository","digest","tcp_port","visibility"})
        require(app["app_name"]==app_name(prefix,profile) and app["repository"]==repository(profile))
        require(app["digest"]==item["image_digest"])
        port=PORTS.get(profile)
        require(app["tcp_port"]==port and (port is None or type(app["tcp_port"]) is int))
        allowed={"none"} if port is None else ({"environment","vnet"} if profile in EDGE_PROFILES else {"environment"})
        require(app["visibility"] in allowed)
        for slot,ref in item["secret_versions"].items():
            expected[profile+"/"+slot]={
                "workload":profile,"slot":slot,"name":ref["name"],"version":ref["version"],
                "identity":reader_name(prefix,profile,slot)
            }
    require(pins==expected)
    require(len({app["app_name"] for app in apps.values()})==len(apps))
    require(len({pin["name"].lower() for pin in pins.values()})==len(pins))
    return {"inventoryMatchesRelease":True,"workloads":len(apps),"pinnedReferences":len(pins),
            "unboundGrants":0,"configurationHashesVerified":False,"deployedStateVerified":False,
            "requiresOperatorApproval":True}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--release",type=Path,required=True)
    parser.add_argument("--workload-inventory",type=Path,required=True)
    parser.add_argument("--secret-inventory",type=Path,required=True)
    parser.add_argument("--prefix",required=True)
    parser.add_argument("--vault-name",required=True)
    args=parser.parse_args()
    try:
        result=reconcile(read(args.release),read_json(args.workload_inventory),
                         read_json(args.secret_inventory),args.prefix,args.vault_name)
    except (OSError,ValueError,TypeError,KeyError,UnicodeError,RecursionError):
        print("Release inventory reconciliation refused; review private metadata.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
