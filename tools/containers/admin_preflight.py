#!/usr/bin/env python3
"""Offline structural preflight for the private administrative Compose overlay."""
import argparse
import json
import os
from pathlib import Path
import re
import stat
import sys
from preflight import private, read_paths, DIRECTORIES

REQUIRED = {"RYSTEM_ADMIN_NGINX_IMAGE", "RYSTEM_ADMIN_PORTAL_DIR", "RYSTEM_ADMIN_TLS_DIR"}
ALLOWED = REQUIRED | {"RYSTEM_ADMIN_HTTPS_PORT"}
ASSETS = {"index.html", "sw.js", "pwa/manifest.webmanifest", "pwa/register.js",
          "pwa/icon-192.png", "pwa/icon-512.png"}
MAX_FILES = 10000
MAX_FILE = 64 * 1024 * 1024
MAX_TOTAL = 512 * 1024 * 1024

def admin_paths(path):
    info = private(path, 0o600, os.geteuid())
    if not 0 < info.st_size <= 8192:
        raise ValueError()
    with path.open("rb") as stream:
        raw = stream.read(8193)
    if len(raw) != info.st_size or b"\r" in raw:
        raise ValueError()
    values = {}
    for line in raw.decode("ascii").split("\n"):
        if not line or line.startswith("#"):
            continue
        key, sep, value = line.partition("=")
        if not sep or key not in ALLOWED or key in values or not re.fullmatch(r"[A-Za-z0-9_./:@+\-]+", value):
            raise ValueError()
        values[key] = value
    if not REQUIRED <= values.keys():
        raise ValueError()
    return values

def separate(paths):
    for i, first in enumerate(paths):
        for second in paths[i+1:]:
            if first == second or first in second.parents or second in first.parents:
                raise ValueError()

def port(value):
    if not re.fullmatch(r"[1-9][0-9]{0,4}", value) or int(value) > 65535:
        raise ValueError()
    return int(value)

def safe_asset(name):
    if name in ASSETS or name == "favicon.ico":
        return True
    if not name.startswith(("_expo/static/", "assets/")):
        return False
    if not re.fullmatch(r"[A-Za-z0-9._/-]+", name):
        return False
    return all(not p.startswith(".") for p in name.split("/")) and Path(name).suffix.lower() in {
        ".js", ".css", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".svg", ".woff", ".woff2", ".ttf", ".otf", ".ico"}

def inventory(root):
    # Read-only mount is not proof of immutable source custody. Require an
    # operator-owned, non-group/world-writable tree, without symlinks/hardlinks.
    owner = os.geteuid()
    private(root, 0o755, owner, directory=True)
    found, total, visited = {}, 0, 0
    stack = [root]
    while stack:
        directory = stack.pop()
        with os.scandir(directory) as entries:
            for entry in entries:
                visited += 1
                if visited > MAX_FILES * 2:
                    raise ValueError()
                p = Path(entry.path)
                info = entry.stat(follow_symlinks=False)
                if info.st_uid != owner or info.st_mode & 0o022 or entry.name.startswith("."):
                    raise ValueError()
                if stat.S_ISDIR(info.st_mode):
                    if stat.S_IMODE(info.st_mode) != 0o755:
                        raise ValueError()
                    stack.append(p)
                    continue
                name = p.relative_to(root).as_posix()
                if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or stat.S_IMODE(info.st_mode) != 0o644 or not safe_asset(name):
                    raise ValueError()
                if not 0 < info.st_size <= MAX_FILE:
                    raise ValueError()
                found[name] = info.st_size
                total += info.st_size
                if len(found) > MAX_FILES or total > MAX_TOTAL:
                    raise ValueError()
    if not ASSETS <= found.keys() or not any(p.startswith("_expo/static/") and p.endswith(".js") for p in found):
        raise ValueError()
    return found

def check(base_file, admin_file, uid=101):
    base = read_paths(base_file)
    admin = admin_paths(admin_file)
    if uid <= 0 or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_./:\-]*@sha256:[0-9a-f]{64}", admin["RYSTEM_ADMIN_NGINX_IMAGE"]):
        raise ValueError()
    tls = Path(admin["RYSTEM_ADMIN_TLS_DIR"])
    portal = Path(admin["RYSTEM_ADMIN_PORTAL_DIR"])
    private(tls, 0o700, uid, directory=True)
    separate([tls, portal, base_file, admin_file, Path(base["RYSTEM_RUNTIME_ENV"])] +
             [Path(base["RYSTEM_"+name]) for name in DIRECTORIES])
    if port(admin.get("RYSTEM_ADMIN_HTTPS_PORT", "9443")) == port(base.get("RYSTEM_HTTPS_PORT", "8443")):
        raise ValueError()
    # Dedicated TLS mount: reject additional files and aliases.
    if {p.name for p in tls.iterdir()} != {"edge.crt", "edge.key", "upstream-ca.crt"}:
        raise ValueError()
    for name in ("edge.crt", "edge.key", "upstream-ca.crt"):
        info = private(tls/name, 0o600, uid)
        if info.st_nlink != 1 or not 0 < info.st_size <= 1024*1024:
            raise ValueError()
    found = inventory(portal)
    return {"valid": True, "structuralOnly": True, "staticFiles": len(found)}

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("base_paths")
    parser.add_argument("admin_paths")
    args = parser.parse_args()
    try:
        result = check(Path(args.base_paths), Path(args.admin_paths))
    except (OSError, ValueError, UnicodeError):
        print("Administrative deployment preflight failed; review private configuration.", file=sys.stderr)
        return 1
    print(json.dumps(result, separators=(",", ":")))
    return 0

if __name__ == "__main__":
    sys.exit(main())
