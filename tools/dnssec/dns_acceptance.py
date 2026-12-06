"""Bounded, read-only DNS acceptance probe; not a firewall certification."""
import argparse
import datetime as dt
import hashlib
import ipaddress
import json
from pathlib import Path
import re
import subprocess
import sys

ENVIRONMENTS = {"lab", "onprem", "azure-app-service", "azure-container-apps"}
LABEL = re.compile(r"[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?")
TOKEN = re.compile(r"[A-Za-z0-9._:=/-]{1,200}")
HEADER = re.compile(r"^;; ->>HEADER<<- opcode: QUERY, status: ([A-Z0-9]+), id: \d+\s*$", re.M)
FLAGS = re.compile(r"^;; flags: ([^;]+);", re.M)
EMPTY_ANSWER = re.compile(r"^;; flags: [^;]+; QUERY: 1, ANSWER: 0,", re.M)
TXT = re.compile(r'^([^\s]+)\s+\d+\s+IN\s+TXT\s+"([^"\\]*)"\s*$')


def name_ok(name):
    return (isinstance(name, str) and name.endswith(".") and len(name) <= 254
            and len(name.split(".")) >= 3
            and all(LABEL.fullmatch(label) for label in name[:-1].split(".")))


def endpoint(value):
    if not isinstance(value, dict) or set(value) != {"address", "port"}:
        raise ValueError("Endpoint requires address and port")
    if not isinstance(value["address"], str) or "%" in value["address"]:
        raise ValueError("Endpoint must be a numeric unicast address")
    ip = ipaddress.ip_address(value["address"])
    if ip.version == 6 and ip.ipv4_mapped is not None:
        ip = ip.ipv4_mapped
    if ip.is_unspecified or ip.is_multicast or str(ip) == "255.255.255.255":
        raise ValueError("Endpoint must be a numeric unicast address")
    port = value["port"]
    if type(port) is not int or not 1 <= port <= 65535:
        raise ValueError("Invalid DNS port")
    return str(ip), port


def validate(config):
    if not isinstance(config, dict) or set(config) != {"environment", "approved", "alternate", "signed", "negative", "bogus", "canary"}:
        raise ValueError("Invalid acceptance configuration fields")
    if config["environment"] not in ENVIRONMENTS:
        raise ValueError("Invalid environment label")
    approved, alternate = endpoint(config["approved"]), endpoint(config["alternate"])
    if approved == alternate or (config["environment"] != "lab" and approved[0] == alternate[0]):
        raise ValueError("Alternate must be a distinct operator-controlled endpoint")
    names = []
    for key in ("signed", "canary"):
        item = config[key]
        if not isinstance(item, dict) or set(item) != {"name", "value"}:
            raise ValueError("TXT probe requires name and value")
        if not isinstance(item["value"], str) or not TOKEN.fullmatch(item["value"]):
            raise ValueError("Use a nonsecret, simple ASCII canary value")
        names.append(item["name"])
    names += [config["negative"], config["bogus"]]
    if not all(name_ok(name) for name in names) or len({name.lower() for name in names}) != 4:
        raise ValueError("Use four distinct absolute DNS names (ASCII/IDNA)")


def query(target, name, transport):
    address, port = endpoint(target)
    if not name_ok(name) or transport not in ("udp", "tcp"):
        raise ValueError("Invalid DNS query")
    args = ["dig", "-r", "@" + address, "-p", str(port), name, "TXT",
            "+noall", "+comments", "+answer", "+dnssec", "+nocdflag",
            "+nosearch", "+nocookie", "+time=2", "+tries=1"]
    args += ["+tcp"] if transport == "tcp" else ["+notcp", "+ignore"]
    return subprocess.run(args, capture_output=True, text=True, timeout=6, check=False,
                          env={"PATH": "/usr/bin:/bin", "LC_ALL": "C"})


def parsed(result):
    if result.returncode != 0:
        return None
    headers = HEADER.findall(result.stdout)
    flags = FLAGS.findall(result.stdout)
    if len(headers) != 1 or len(flags) != 1:
        return None
    return headers[0], set(flags[0].split())


def recursive(result, status, authenticated=False):
    reply = parsed(result)
    if reply is None:
        return False
    code, flags = reply
    return (code == status and {"qr", "rd", "ra"} <= flags
            and not flags & {"cd", "tc"}
            and (not authenticated or "ad" in flags))


def exact_txt(result, name, expected):
    answers = []
    for line in result.stdout.splitlines():
        if not line.strip() or line.startswith(";;") or line.startswith(";"):
            continue
        match = TXT.fullmatch(line)
        if match:
            answers.append((match[1].lower(), match[2]))
        elif not re.match(r"^\S+\s+\d+\s+IN\s+RRSIG\s+TXT\s+", line):
            return False
    return answers == [(name.lower(), expected)]


def signed_ok(result, name, expected):
    return recursive(result, "NOERROR", True) and exact_txt(result, name, expected)


def negative_ok(result):
    return recursive(result, "NXDOMAIN", True) and EMPTY_ANSWER.search(result.stdout) is not None


def bogus_ok(result):
    return recursive(result, "SERVFAIL") and EMPTY_ANSWER.search(result.stdout) is not None


def alternate_unreachable(result):
    # A DNS REFUSED/SERVFAIL reply is evidence of reachability, not isolation.
    # A missing executable, bad arguments, or Python timeout is not a network result.
    return (result.returncode == 9 and not HEADER.search(result.stdout)
            and "no servers could be reached" in (result.stdout + result.stderr).lower())


def run(config):
    validate(config)
    checks = []
    for transport in ("udp", "tcp"):
        cases = [
            ("signed_txt", config["approved"], config["signed"]["name"],
             lambda result: signed_ok(result, config["signed"]["name"], config["signed"]["value"])),
            ("authenticated_nxdomain", config["approved"], config["negative"], negative_ok),
            ("bogus_servfail", config["approved"], config["bogus"], bogus_ok),
            ("expected_dns_view", config["approved"], config["canary"]["name"],
             lambda result: recursive(result, "NOERROR") and exact_txt(result, config["canary"]["name"], config["canary"]["value"])),
            ("alternate_no_response", config["alternate"], config["signed"]["name"], alternate_unreachable),
        ]
        for label, target, name, predicate in cases:
            try:
                passed = predicate(query(target, name, transport))
                reason = "expected_result" if passed else "unexpected_result"
            except (OSError, subprocess.SubprocessError, UnicodeError):
                passed, reason = False, "probe_error"
            checks.append({"check": label, "transport": transport, "passed": passed, "reason": reason})
    return {"schema": 1, "environment": config["environment"],
            "checked_at_utc": dt.datetime.now(dt.timezone.utc).isoformat(),
            "approved": config["approved"], "alternate": config["alternate"],
            "config_sha256": hashlib.sha256(json.dumps(config, sort_keys=True, separators=(",", ":")).encode("utf-8")).hexdigest(),
            "passed": all(item["passed"] for item in checks), "checks": checks,
            "scope": "DNS observations only; not proof of firewall, public root trust or load capacity"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    try:
        if args.report.exists():
            raise ValueError("Report already exists")
        config = json.loads(args.config.read_text(encoding="utf-8"))
        report = run(config)
        # Exclusive create; never overwrite existing evidence.
        with args.report.open("x", encoding="utf-8") as output:
            json.dump(report, output, indent=2)
            output.write("\n")
        print("DNS acceptance observations: " + ("PASS" if report["passed"] else "FAIL"))
        return 0 if report["passed"] else 1
    except (OSError, ValueError, TypeError, KeyError):
        print("Invalid acceptance configuration or report path", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
