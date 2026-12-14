#!/usr/bin/env python3
"""Offline structural preflight; never sources env files or prints private values."""
import argparse
import json
import os
from pathlib import Path
import re
import stat
import sys

DIRECTORIES = ("TLS_DIR", "APP_STATE_DIR", "SOCKET_DIR", "SPOOL_DIR",
               "LEDGER_DIR", "INBOX_DIR", "KEYS_DIR")
REQUIRED = {"RYSTEM_" + name for name in DIRECTORIES} | {
    "RYSTEM_APPLICATION_IMAGE", "RYSTEM_COLLECTOR_IMAGE", "RYSTEM_RUNTIME_ENV",
    "RYSTEM_COLLECTOR_ID", "RYSTEM_DSN_RETURN_PATH"}
ALLOWED = REQUIRED | {"RYSTEM_HTTPS_PORT"}

def private(path, mode, owner, directory=False):
    if not path.is_absolute() or path != Path(os.path.normpath(path)):
        raise ValueError()
    # Refuse symlinks in every existing component. Operator protects ancestors.
    for ancestor in (*reversed(path.parents), path):
        if stat.S_ISLNK(ancestor.lstat().st_mode):
            raise ValueError()
    info = path.lstat()
    if (stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode)) is not True:
        raise ValueError()
    if stat.S_IMODE(info.st_mode) != mode or info.st_uid != owner:
        raise ValueError()
    return info

def read_paths(path):
    info = private(path, 0o600, os.geteuid())
    if not 0 < info.st_size <= 16384:
        raise ValueError()
    with path.open("rb") as stream:
        raw = stream.read(16385)
    if len(raw) != info.st_size or b"\r" in raw:
        raise ValueError()
    values = {}
    for line in raw.decode("ascii").split("\n"):
        if not line or line.startswith("#"):
            continue
        key, sep, value = line.partition("=")
        if not sep or key not in ALLOWED or key in values or not value:
            raise ValueError()
        # This deliberately narrow subset avoids Compose interpolation, quoting,
        # whitespace and shell evaluation differences.
        if not re.fullmatch(r"[A-Za-z0-9_./:@+\-]+", value):
            raise ValueError()
        values[key] = value
    if not REQUIRED <= values.keys():
        raise ValueError()
    return values

def preflight(path, uid):
    if uid <= 0:
        raise ValueError()
    values = read_paths(path)
    dirs = [Path(values["RYSTEM_" + name]) for name in DIRECTORIES]
    for directory in dirs:
        private(directory, 0o700, uid, directory=True)
    for i, first in enumerate(dirs):
        for second in dirs[i + 1:]:
            if first == second or first in second.parents or second in first.parents:
                raise ValueError()
    runtime = Path(values["RYSTEM_RUNTIME_ENV"])
    if runtime == path or any(d == runtime or d in runtime.parents for d in dirs):
        raise ValueError()
    info = private(runtime, 0o600, os.geteuid())
    if not 0 < info.st_size <= 65536:
        raise ValueError()
    certificate = private(dirs[0] / "server.pfx", 0o600, uid)
    if not 0 < certificate.st_size <= 1024 * 1024:
        raise ValueError()
    if private(dirs[-1] / "attestation.key", 0o600, uid).st_size != 32:
        raise ValueError()
    port = values.get("RYSTEM_HTTPS_PORT", "8443")
    if not port.isdecimal() or str(int(port)) != port or not 1 <= int(port) <= 65535:
        raise ValueError()
    return {"valid": True, "privateDirectories": len(dirs),
            "structuralOnly": True}

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("paths_file")
    parser.add_argument("--uid", required=True, type=int)
    args = parser.parse_args()
    try:
        result = preflight(Path(args.paths_file), args.uid)
    except (OSError, ValueError, UnicodeError):
        print("Private deployment preflight failed; review local configuration.", file=sys.stderr)
        return 1
    print(json.dumps(result, separators=(",", ":")))
    return 0

if __name__ == "__main__":
    sys.exit(main())
