#!/usr/bin/env python3
"""Check an explicit dedicated submission policy snapshot; never run postconf or print values."""
import argparse
import json
import os
from pathlib import Path
import re
import stat
import sys

MAX_BYTES = 65536
REFERENCE = Path(__file__).resolve().parents[2] / "deploy/postfix/submission-main.cf"
VARIABLE = {"myhostname", "relayhost"}
def private_read(path):
    if not path.is_absolute():
        raise ValueError()
    with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), "rb") as stream:
        info = os.fstat(stream.fileno())
        if (not stat.S_ISREG(info.st_mode) or stat.S_IMODE(info.st_mode) != 0o600
                or info.st_uid != os.geteuid() or info.st_size > MAX_BYTES):
            raise ValueError()
        data = stream.read(MAX_BYTES + 1)
        if len(data) != info.st_size:
            raise ValueError()
    return data.decode("ascii")

def parameters(text):
    result = {}
    for line in text.splitlines():
        if not line.strip() or line.startswith("#"):
            continue
        key, sep, value = line.partition("=")
        key = key.strip()
        if not sep or not re.fullmatch(r"[a-zA-Z0-9_]+", key) or key in result:
            raise ValueError()
        result[key] = value.strip()
    return result

def dns_name(value):
    return (len(value) <= 253 and "." in value and value == value.lower()
            and all(re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", label)
                    for label in value.split(".")))

def check(main, master, overrides):
    reference = parameters(REFERENCE.read_text(encoding="ascii"))
    actual = parameters(main)
    # Strictly accept the documented parameter subset only. A complete
    # installation can have additional parameters; require review rather than
    # treating an arbitrary extra setting as safe.
    if actual.keys() != reference.keys():
        raise ValueError()
    for key, expected in reference.items():
        if key not in VARIABLE and actual[key] != expected:
            raise ValueError()
    if not dns_name(actual["myhostname"]):
        raise ValueError()
    relay = re.fullmatch(r"\[([^\]]+)\]:587", actual["relayhost"])
    if not relay or not dns_name(relay[1]) or relay[1] == actual["myhostname"]:
        raise ValueError()
    listeners = []
    for line in master.splitlines():
        if not line.strip() or line.startswith("#"):
            continue
        if line[0].isspace():
            raise ValueError()
        fields = line.split()
        if len(fields) < 8:
            raise ValueError()
        if fields[1] == "inet":
            listeners.append(fields)
    if listeners != [["submission", "inet", "n", "-", "n", "-", "-", "smtpd"]]:
        raise ValueError()
    if overrides.strip():
        raise ValueError()
    return {"referencePolicyMatched": True, "submissionListeners": 1,
            "mandatoryTls": True, "authenticationRequired": True,
            "upstreamTlsVerification": True, "structuralOnly": True}

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("main_snapshot")
    parser.add_argument("master_snapshot")
    parser.add_argument("overrides_snapshot")
    args = parser.parse_args()
    try:
        result = check(*(private_read(Path(path)) for path in
                         (args.main_snapshot, args.master_snapshot, args.overrides_snapshot)))
    except (OSError, ValueError, UnicodeError):
        print("Postfix reference policy check failed; review private configuration.", file=sys.stderr)
        return 1
    print(json.dumps(result, separators=(",", ":")))
    return 0
if __name__ == "__main__":
    sys.exit(main())
