#!/usr/bin/env python3
"""Private offline integrity manifest for operator-created encrypted backup artifacts."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys

NAMES = ("database.enc", "roles.enc", "application-state.enc", "collector-state.enc",
         "postfix-state.enc", "configuration.enc")
MANIFEST = "backup-manifest.json"
TEMP = MANIFEST + ".tmp"
MAX_ARTIFACT_BYTES = 64 * 1024**3
MAX_MANIFEST_BYTES = 8192
PRIVATE = 0o600

def check_directory(path):
    if not path.is_absolute():
        raise ValueError()
    for part in (*reversed(path.parents), path):
        if stat.S_ISLNK(part.lstat().st_mode):
            raise ValueError()
    info = path.lstat()
    if not stat.S_ISDIR(info.st_mode) or stat.S_IMODE(info.st_mode) != 0o700 or info.st_uid != os.geteuid():
        raise ValueError()

def private_file(path, maximum):
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    try:
        info = os.fstat(fd)
        if (not stat.S_ISREG(info.st_mode) or stat.S_IMODE(info.st_mode) != PRIVATE
                or info.st_uid != os.geteuid() or info.st_nlink != 1
                or not 1 <= info.st_size <= maximum):
            raise ValueError()
        return os.fdopen(fd, "rb"), info
    except BaseException:
        os.close(fd)
        raise

def fingerprint(info):
    return (info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns)

def hash_artifact(path):
    stream, before = private_file(path, MAX_ARTIFACT_BYTES)
    with stream:
        digest = hashlib.sha256()
        count = 0
        while chunk := stream.read(1024 * 1024):
            count += len(chunk)
            if count > before.st_size:
                raise ValueError()
            digest.update(chunk)
        if count != before.st_size or fingerprint(os.fstat(stream.fileno())) != fingerprint(before):
            raise ValueError()
    if fingerprint(path.lstat()) != fingerprint(before):
        raise ValueError()
    return {"name": path.name, "bytes": count, "sha256": digest.hexdigest()}

def build(directory, generation):
    check_directory(directory)
    if not re.fullmatch(r"[0-9a-f]{32}", generation) or generation == "0"*32:
        raise ValueError()
    present = {p.name for p in directory.iterdir()}
    if not set(NAMES) <= present or present - set(NAMES) - {MANIFEST}:
        raise ValueError()
    entries = [hash_artifact(directory / name) for name in NAMES]
    return (json.dumps({"version": 1, "generation": generation, "artifacts": entries},
                       sort_keys=True, separators=(",", ":")) + "\n").encode("ascii"), entries

def read_manifest(path):
    stream, info = private_file(path, MAX_MANIFEST_BYTES)
    with stream:
        data = stream.read(MAX_MANIFEST_BYTES + 1)
        if len(data) != info.st_size or fingerprint(os.fstat(stream.fileno())) != fingerprint(info):
            raise ValueError()
    if fingerprint(path.lstat()) != fingerprint(info):
        raise ValueError()
    return data

def seal(directory, generation, confirmed):
    if not confirmed:
        raise ValueError()
    data, entries = build(directory, generation)
    target = directory / MANIFEST
    if target.exists() or target.is_symlink():
        if read_manifest(target) != data:
            raise ValueError()
        return summary(entries, False)
    temporary = directory / TEMP
    fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, PRIVATE)
    with os.fdopen(fd, "wb") as stream:
        os.fchmod(stream.fileno(), PRIVATE)
        stream.write(data)
        stream.flush()
        os.fsync(stream.fileno())
    # Hard-link publication is atomic and refuses overwrite. If interrupted
    # before unlink, the extra temporary is refused on subsequent operations.
    os.link(temporary, target, follow_symlinks=False)
    temporary.unlink()
    return summary(entries, True)

def verify(directory, generation):
    data, entries = build(directory, generation)
    if read_manifest(directory / MANIFEST) != data:
        raise ValueError()
    return summary(entries)

def summary(entries, stored=None):
    value = {"verified": True, "artifacts": len(entries),
             "logicalBytes": sum(entry["bytes"] for entry in entries)}
    if stored is not None:
        value["stored"] = stored
    return value

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("seal", "verify"))
    parser.add_argument("directory")
    parser.add_argument("generation")
    parser.add_argument("--confirm-encrypted-custody", action="store_true")
    args = parser.parse_args()
    try:
        directory = Path(args.directory)
        if args.command == "seal":
            value = seal(directory, args.generation, args.confirm_encrypted_custody)
        else:
            if args.confirm_encrypted_custody:
                raise ValueError()
            value = verify(directory, args.generation)
    except (OSError, ValueError, UnicodeError):
        print("Backup manifest operation refused; review private custody.", file=sys.stderr)
        return 1
    print(json.dumps(value, separators=(",", ":")))
    return 0
if __name__ == "__main__":
    sys.exit(main())
