#!/usr/bin/env python3
"""Create or verify an offline static portal release manifest (not a signature)."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import sys
from admin_preflight import inventory, MAX_FILES, MAX_FILE, MAX_TOTAL, safe_asset

MAX_MANIFEST = 4*1024*1024

def digest(path, size):
    sha=hashlib.sha256()
    with path.open("rb") as stream:
        info=os.fstat(stream.fileno())
        if not stat.S_ISREG(info.st_mode) or info.st_nlink!=1 or info.st_size!=size:
            raise ValueError()
        count=0
        while chunk:=stream.read(1024*1024):
            count+=len(chunk)
            if count>size or count>MAX_FILE:
                raise ValueError()
            sha.update(chunk)
    if count!=size:
        raise ValueError()
    return sha.hexdigest()

def revision(value):
    if not isinstance(value,str) or not re.fullmatch(r"[0-9a-f]{40}",value):
        raise ValueError()
    return value

def make_manifest(root, commit):
    sizes=inventory(root)
    return {"version":1,"commit":revision(commit),"files":[
        {"path":name,"size":sizes[name],"sha256":digest(root/name,sizes[name])}
        for name in sorted(sizes)]}

def external(root, path):
    if not path.is_absolute() or path!=Path(os.path.normpath(path)) or root==path or root in path.parents:
        raise ValueError()
    for part in reversed(path.parents):
        if stat.S_ISLNK(part.lstat().st_mode):
            raise ValueError()

def encode(value):
    result=(json.dumps(value,ensure_ascii=True,separators=(",",":"),sort_keys=True)+"\n").encode("ascii")
    if len(result)>MAX_MANIFEST:
        raise ValueError()
    return result

def create(root, path, commit):
    external(root,path)
    raw=encode(make_manifest(root,commit))
    # Exclusive creation; never replace an independently reviewed manifest.
    with path.open("xb") as stream:
        stream.write(raw)

def load(path):
    info=path.lstat()
    if not stat.S_ISREG(info.st_mode) or info.st_nlink!=1 or not 0<info.st_size<=MAX_MANIFEST:
        raise ValueError()
    with path.open("rb") as stream:
        raw=stream.read(MAX_MANIFEST+1)
    if len(raw)!=info.st_size:
        raise ValueError()
    value=json.loads(raw)
    if not isinstance(value,dict) or set(value)!={"version","commit","files"} or type(value["version"]) is not int or value["version"]!=1:
        raise ValueError()
    revision(value["commit"])
    items=value["files"]
    if not isinstance(items,list) or not 1<=len(items)<=MAX_FILES:
        raise ValueError()
    seen=set()
    total=0
    for item in items:
        if not isinstance(item,dict) or set(item)!={"path","size","sha256"}:
            raise ValueError()
        name,size,sha=item["path"],item["size"],item["sha256"]
        if (not isinstance(name,str) or not safe_asset(name) or name in seen or
            type(size) is not int or not 0<size<=MAX_FILE or
            not isinstance(sha,str) or not re.fullmatch(r"[0-9a-f]{64}",sha)):
            raise ValueError()
        seen.add(name)
        total+=size
        if total>MAX_TOTAL:
            raise ValueError()
    # Canonical serialization rejects duplicate JSON members, trailing material
    # and noncanonical ordering rather than silently normalizing them.
    if raw!=encode(value):
        raise ValueError()
    return value

def verify(root,path,commit):
    external(root,path)
    expected=load(path)
    if expected["commit"]!=revision(commit) or expected!=make_manifest(root,commit):
        raise ValueError()
    return {"verified":True,"integrityOnly":True,"files":len(expected["files"])}

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation",choices=["create","verify"])
    parser.add_argument("--portal",required=True,type=Path)
    parser.add_argument("--manifest",required=True,type=Path)
    parser.add_argument("--commit",required=True)
    args=parser.parse_args()
    try:
        if args.operation=="create":
            create(args.portal,args.manifest,args.commit)
            result={"created":True,"integrityOnly":True}
        else:
            result=verify(args.portal,args.manifest,args.commit)
    except (OSError,ValueError,TypeError,UnicodeError):
        print("Portal release manifest operation failed; review local artifact.",file=sys.stderr)
        return 1
    print(json.dumps(result,separators=(",",":")))
    return 0

if __name__=="__main__":
    sys.exit(main())
