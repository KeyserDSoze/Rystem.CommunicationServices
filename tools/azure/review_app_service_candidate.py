#!/usr/bin/env python3
"""Offline review of App Service acceptance candidate metadata."""
import argparse
import ipaddress
import json
from pathlib import Path
import sys
from release_rollback import read_json, exact, require, matches, sha

PRIVATE_PEER_NETWORKS = tuple(ipaddress.IPv4Network(cidr) for cidr in
                              ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"))

def canonical_peers(peers):
    require(isinstance(peers,list) and 1 <= len(peers) <= 8)
    for peer in peers:
        require(isinstance(peer,str))
        address = ipaddress.IPv4Address(peer)
        require(str(address) == peer and any(address in network for network in PRIVATE_PEER_NETWORKS))
    require(len(set(peers)) == len(peers))
    return sorted(peers)

def review_proxy(value, name, digest, host, expected_host, expected_peers):
    exact(value,{"review_only","name","hostname","digest","runtime_profile",
                 "proxy_host","peers","ambient_forwarding"})
    require(value["review_only"] is True and value["runtime_profile"] == "ProxyCheck")
    require(value["name"] == name and value["digest"] == digest)
    require(expected_host == host == value["hostname"] == value["proxy_host"])
    require(value["ambient_forwarding"] == "false")
    expected = canonical_peers(expected_peers)
    require(value["peers"] == canonical_peers(value["peers"]) == expected)

def review(value,name,digest,sku,profile="HealthOnly",*,proxy=None,expected_host=None,expected_peers=None):
    exact(value,{"review_only","name","hostname","repository","digest","sku","visibility","runtime_profile"})
    require(profile in {"HealthOnly","DatabaseCheck","KeyRingCheck","ProxyCheck"} and value["runtime_profile"]==profile)
    require(value["review_only"] is True)
    require(matches(r"[a-z][a-z0-9-]{1,58}[a-z0-9]",name) and "--" not in name)
    require(matches(r"sha256:[0-9a-f]{64}",digest) and sha(digest[7:]))
    require(sku in {"P0v3","P1v3"})
    require(value["name"]==name and value["digest"]==digest and value["sku"]==sku)
    require(value["repository"]=="rystem/application" and value["visibility"]=="private-endpoint")
    host=value["hostname"]
    require(isinstance(host,str) and len(host.split(".")[0]) <= 63)
    require(host==name+".azurewebsites.net" or matches(
        name+r"-[a-z0-9]{1,32}[.][a-z0-9]{2,40}[.]azurewebsites[.]net",host))
    if profile == "ProxyCheck":
        review_proxy(proxy,name,digest,host,expected_host,expected_peers)
    else:
        require(proxy is None and expected_host is None and expected_peers is None)
    return {"candidateMetadataMatches":True,"expectedProfile":profile,"deploymentVerified":False,
            "privateNetworkVerified":False,"requiresOperatorApproval":True}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--inventory",required=True,type=Path)
    parser.add_argument("--name",required=True)
    parser.add_argument("--digest",required=True)
    parser.add_argument("--sku",required=True)
    parser.add_argument("--profile",choices=["HealthOnly","DatabaseCheck","KeyRingCheck","ProxyCheck"],default="HealthOnly")
    parser.add_argument("--proxy-inventory",type=Path,help="private resolved proxy metadata")
    parser.add_argument("--proxy-host",help="independently reviewed exact default hostname")
    parser.add_argument("--proxy-peer",action="append",help="independently reviewed immediate IPv4 peer; repeat for each")
    args=parser.parse_args()
    try:
        if args.profile != "ProxyCheck":
            require(args.proxy_inventory is None and args.proxy_host is None and args.proxy_peer is None)
        proxy = read_json(args.proxy_inventory) if args.proxy_inventory is not None else None
        result=review(read_json(args.inventory),args.name,args.digest,args.sku,args.profile,
                      proxy=proxy,expected_host=args.proxy_host,expected_peers=args.proxy_peer)
    except (OSError,ValueError,TypeError,UnicodeError,RecursionError):
        print("App Service candidate review refused; review private metadata.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
