#!/usr/bin/env python3
"""Init container: read the secrets one workload needs from Key Vault into memory.

SECRETS is {"env": {variable: secret}, "files": {file name: secret}}. Variables are written to the file
`env`, which the application sources before it starts. Nothing is stored in the cluster and no value is printed.
"""
import json
import os
from pathlib import Path
import re
import shlex
import sys
import time

import seed_secrets

OUTPUT = Path("/run/secrets")
TLS = set(seed_secrets.TLS_SECRETS)


class SecretError(Exception):
    pass


def read(vault, names, sleep):
    for _ in range(20):
        found = {name: vault.get(name) for name in names}
        missing = sorted(name for name, value in found.items() if value is None)
        if not missing:
            chain = [found[name] for name in names if name in TLS]
            if len({(item.get("tags") or {}).get("set") for item in chain}) <= 1:
                return {name: value["value"] for name, value in found.items()}
        sleep(15)
    raise SecretError(f"Secrets are missing or the TLS chain is inconsistent: {', '.join(missing) or 'backend TLS'}.")


def private(path, text):
    if path.exists():
        path.unlink()
    with open(path, "x", encoding="utf-8", newline="\n") as stream:
        stream.write(text)
    path.chmod(0o440)


def write(vault, target, env, files, sleep=time.sleep):
    if not all(re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", variable) for variable in env):
        raise SecretError("Variable names are letters, digits and underscores.")
    if not all(re.fullmatch(r"[a-z0-9][a-z0-9.-]*", name) and name != "env" for name in files):
        raise SecretError("File names are lowercase and stay in their folder.")
    values = read(vault, sorted({*env.values(), *files.values()}), sleep)
    for name, secret in files.items():
        private(target / name, values[secret])
    private(target / "env", "".join(f"{variable}={shlex.quote(values[secret])}\n"
                                    for variable, secret in sorted(env.items())))
    print(f"Read {len(values)} secrets.")


def main():
    try:
        wanted = json.loads(os.environ["SECRETS"])
        vault = seed_secrets.Vault(os.environ["VAULT_URI"], os.environ["AZURE_CLIENT_ID"], os.environ)
        write(vault, OUTPUT, wanted.get("env") or {}, wanted.get("files") or {})
    except KeyError as missing:
        print(f"Missing setting {missing}.", file=sys.stderr)
        return 1
    except (SecretError, seed_secrets.SeedError, ValueError) as error:
        print(error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
