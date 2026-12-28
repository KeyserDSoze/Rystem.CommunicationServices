#!/usr/bin/env python3
"""Start and stop the disposable local stack (deploy/compose.e2e.yml).

    stack.py up                  build and start, print the address and the temporary password
    stack.py dns NAME VALUE      publish a record in the stack's DNS stub (TXT, or --type MX, A, AAAA, PTR)
    stack.py dns                 list the published records
    stack.py status              print the addresses again (never the initial password)
    stack.py down                stop and remove containers, volumes, network and secrets

Everything listens on 127.0.0.1. Secrets and certificates are generated for each run and kept in a
private folder that "down" deletes. Nothing is installed in the system trust store.
"""
import argparse
import base64
import hashlib
import http.client
import ipaddress
import json
import os
import re
import secrets
import shutil
import socket
import ssl
import subprocess
import sys
import time
from pathlib import Path

import dns_stub

ROOT = Path(__file__).resolve().parents[2]
COMPOSE = ROOT / "deploy" / "compose.e2e.yml"
PORTS = {"admin": 9443, "api": 9444, "mail": 9445, "receiver": 9446, "imap": 9993, "smtps": 9465, "submission": 9587,
         "user": 9448, "idp": 9449, "hub": 9450, "hooks": 9451}
MARKER = "stack.json"
# The MX of the recipient domain the end-to-end test delivers to.
RECEIVER_HOST = "mx.rystem-e2e-receiver.org"
# The name of the platform's bounce listener in deploy/compose.e2e.yml.
BOUNCE_HOST = "mx.rystem-e2e-bounce.org"
# Mail programs read and send through these names (009).
IMAP_HOST = "imap.rystem-e2e-bounce.org"
SUBMISSION_HOST = "smtp.rystem-e2e-bounce.org"
# The stack's synthetic identity provider.
IDP_HOST = "id.rystem-e2e-bounce.org"
# The stand-in for Licensing Hub (013).
HUB_HOST = "hub.rystem-e2e-bounce.org"
# The lab application that receives webhooks (003), known to the dispatcher alone.
HOOKS_HOST = "hooks.rystem.test"


def user_host(host):
    """The mail settings page has a name of its own, so that it shares no origin with the portal."""
    return "my." + host


class StackError(Exception):
    pass


def new_secrets():
    roles = sorted(path.stem for path in (ROOT / "deploy/database/roles").glob("*.sql"))
    names = ["INITIAL_PASSWORD", "POSTGRES_PASSWORD", "SMTP_PASSWORD", "MAIL_UI_PASSWORD", "PFX_PASSWORD",
             "RYSTEM_OWNER_PASSWORD", *(role.upper() + "_PASSWORD" for role in roles)]
    values = {name: secrets.token_urlsafe(24) for name in names}
    values["DKIM_KEY"] = base64.b64encode(secrets.token_bytes(32)).decode()
    values["CREDENTIAL_KEY"] = base64.b64encode(secrets.token_bytes(32)).decode()
    values["DNS_KEY"] = base64.b64encode(secrets.token_bytes(32)).decode()
    values["CONTENT_KEY"] = base64.b64encode(secrets.token_bytes(32)).decode()
    values["WEBHOOK_KEY"] = base64.b64encode(secrets.token_bytes(32)).decode()
    for name in ("HUB_API_KEY", "HUB_WEBHOOK_KEY", "HUB_SIGNING_SECRET", "ENTRA_CLIENT_SECRET"):
        values[name] = secrets.token_urlsafe(32)
    return values


def default_state(project):
    base = os.environ.get("XDG_STATE_HOME") or Path.home() / ".local" / "state"
    return Path(base) / "rystem-e2e" / project


def create_state(state):
    if state.exists() and any(state.iterdir()):
        raise StackError(f"{state} is not empty. Is the stack already running? Remove it with: stack.py down")
    state.mkdir(mode=0o700, parents=True, exist_ok=True)
    state.chmod(0o700)


def write_private(path, text):
    with os.fdopen(os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), "w") as stream:
        stream.write(text)
    path.chmod(0o600)


def rename_edge(configuration, placeholder, host):
    """The reviewed edge configuration with the local host name in its two places."""
    replacements = (f"server_name {placeholder};", f"$host != {placeholder})")
    if any(configuration.count(old) != 1 for old in replacements):
        raise StackError("The edge configuration changed: its server name was not found where expected.")
    for old in replacements:
        configuration = configuration.replace(old, old.replace(placeholder, host))
    return configuration


def free_port(preferred, taken):
    for port in (preferred, 0, 0, 0):
        if port in taken and port:
            continue
        with socket.socket() as probe:
            try:
                probe.bind(("127.0.0.1", port))
            except OSError:
                continue
            chosen = probe.getsockname()[1]
            if chosen not in taken:
                return chosen
    raise StackError("No free loopback port.")


def free_subnet(used):
    networks = [ipaddress.ip_network(item, strict=False) for item in used]
    for index in range(256):
        candidate = ipaddress.ip_network(f"10.213.{index}.0/24")
        if not any(network.version == 4 and candidate.overlaps(network) for network in networks):
            return f"10.213.{index}"
    raise StackError("No free 10.213.x.0/24 network.")


def environment(state, values, ports, subnet, host):
    return {**values, "RYSTEM_STATE": str(state), "RYSTEM_SUBNET": subnet, "RYSTEM_HOST": host,
            "RYSTEM_ADMIN_PORT": ports["admin"], "RYSTEM_API_PORT": ports["api"], "RYSTEM_MAIL_PORT": ports["mail"],
            "RYSTEM_RECEIVER_PORT": ports["receiver"], "RYSTEM_IMAP_PORT": ports["imap"],
            "RYSTEM_SMTPS_PORT": ports["smtps"], "RYSTEM_SUBMISSION_PORT": ports["submission"],
            "RYSTEM_USER_PORT": ports["user"], "RYSTEM_IDP_PORT": ports["idp"],
            "RYSTEM_HUB_PORT": ports["hub"], "RYSTEM_HOOKS_PORT": ports["hooks"]}


def run(*command, cwd=ROOT, env=None, what=None):
    result = subprocess.run(command, cwd=cwd, env={**os.environ, **(env or {})}, capture_output=True, text=True)
    if result.returncode:
        tail = "\n".join((result.stdout + result.stderr).strip().splitlines()[-30:])
        raise StackError(f"{what or command[0]} failed:\n{tail}")
    return result.stdout


def compose(project, state, *arguments, what=None):
    return run("docker", "compose", "-p", project, "--env-file", str(state / "env"), "-f", str(COMPOSE),
               *arguments, what=what or "docker compose " + arguments[0])


def used_subnets():
    identifiers = run("docker", "network", "ls", "-q").split()
    used = run("docker", "network", "inspect", "--format",
               "{{range .IPAM.Config}}{{.Subnet}} {{end}}", *identifiers).split()
    if shutil.which("ip"):
        used += [line.split()[0] for line in run("ip", "-4", "route").splitlines()
                 if line and not line.startswith("default")]
    return used


def project_exists(project):
    label = "label=com.docker.compose.project=" + project
    return any(run("docker", *kind, "-q", "--filter", label).strip()
               for kind in (("ps", "-a"), ("volume", "ls"), ("network", "ls")))


def certificates(folder, host):
    """A certificate authority for this run only. Its key is deleted once the leaves are signed."""
    folder.mkdir(mode=0o755)

    def openssl(*arguments, env=None):
        run("openssl", *arguments, cwd=folder, env=env, what="Certificate generation")

    def key_and(*arguments):
        openssl("req", "-newkey", "rsa:2048", "-nodes", *arguments)

    key_and("-x509", "-days", "30", "-subj", "/CN=Rystem local stack (one run)", "-keyout", "ca.key", "-out", "ca.crt",
            "-addext", "keyUsage=critical,keyCertSign,cRLSign")
    for name, names in (("edge", f"DNS:{host},DNS:{user_host(host)},DNS:{IDP_HOST},DNS:{HUB_HOST},IP:127.0.0.1"),
                        ("application", "DNS:application.internal"),
                        ("mx", "DNS:" + BOUNCE_HOST),
                        ("hooks", f"DNS:{HOOKS_HOST},IP:127.0.0.1"),
                        # Also valid on the loopback ports a real mail program connects to.
                        ("mail", f"DNS:{IMAP_HOST},DNS:{SUBMISSION_HOST},DNS:localhost,IP:127.0.0.1")):
        (folder / "extensions").write_text(
            f"subjectAltName={names}\nbasicConstraints=critical,CA:FALSE\nextendedKeyUsage=serverAuth\n"
            "keyUsage=critical,digitalSignature,keyEncipherment\nauthorityKeyIdentifier=keyid\n")
        key_and("-subj", f"/CN={name}", "-keyout", name + ".key", "-out", name + ".csr")
        openssl("x509", "-req", "-in", name + ".csr", "-CA", "ca.crt", "-CAkey", "ca.key", "-CAcreateserial",
                "-days", "30", "-extfile", "extensions", "-out", name + ".crt")
    # The capture server's own certificate, trusted by the application alone.
    key_and("-x509", "-days", "30", "-subj", "/CN=mailpit", "-addext", "subjectAltName=DNS:mailpit",
            "-keyout", "relay.key", "-out", "relay.crt")
    # The receiving server of direct delivery, trusted by the delivery host alone.
    key_and("-x509", "-days", "30", "-subj", "/CN=" + RECEIVER_HOST, "-addext", "subjectAltName=DNS:" + RECEIVER_HOST,
            "-keyout", "receiver.key", "-out", "receiver.crt")
    return openssl


def make_tls(folder, host, password):
    openssl = certificates(folder, host)
    openssl("pkcs12", "-export", "-inkey", "application.key", "-in", "application.crt", "-out", "application.pfx",
            "-passout", "env:PFX_PASSWORD", env={"PFX_PASSWORD": password})
    (folder / "trust.crt").write_text((folder / "relay.crt").read_text() + (folder / "ca.crt").read_text())
    for leftover in ("ca.key", "ca.srl", "edge.csr", "application.csr", "mx.csr", "mail.csr", "hooks.csr",
                     "application.key", "application.crt",
                     "extensions"):
        (folder / leftover).unlink(missing_ok=True)
    # Readable by the unprivileged container users; the parent folder is private.
    for path in folder.iterdir():
        path.chmod(0o644)
    public = subprocess.run("openssl x509 -in edge.crt -pubkey -noout | openssl pkey -pubin -outform der",
                            shell=True, cwd=folder, capture_output=True, check=True).stdout
    return base64.b64encode(hashlib.sha256(public).digest()).decode()


def build_portal(target):
    frontend = ROOT / "src" / "frontend"
    if not (frontend / "node_modules").is_dir():
        run("npm", "install", "--no-audit", "--no-fund", "--no-package-lock", cwd=frontend, what="npm install")
    run("npm", "run", "build", cwd=frontend, env={"CI": "1"}, what="Portal build")
    shutil.copytree(frontend / "dist", target, ignore=shutil.ignore_patterns("metadata.json"))
    for path in (target, *target.rglob("*")):
        path.chmod(0o755 if path.is_dir() else 0o644)


def get(port, path, context=None, headers=None):
    connection = (http.client.HTTPSConnection("127.0.0.1", port, timeout=5, context=context) if context
                  else http.client.HTTPConnection("127.0.0.1", port, timeout=5))
    try:
        connection.request("GET", path, headers=headers or {})
        response = connection.getresponse()
        response.read()
        return response.status
    finally:
        connection.close()


def wait_until_ready(info, state):
    context = ssl.create_default_context(cafile=str(state / "tls" / "ca.crt"))
    authorization = "Basic " + base64.b64encode(f"rystem:{info['mailPassword']}".encode()).decode()
    probes = {
        "Portal": lambda: get(info["adminPort"], "/api/admin/auth/csrf", context, {"Host": info["host"]}),
        "Public API": lambda: get(info["apiPort"], "/api/email/openapi.json", context, {"Host": info["host"]}),
        "Mail settings page": lambda: get(info["userPort"], "/user", context, {"Host": user_host(info["host"])}),
        "Identity provider": lambda: get(info["idpPort"], "/.well-known/openid-configuration", context),
        "Licensing Hub stand-in": lambda: get(info["hubPort"], "/test/health", context),
        "Lab webhook receiver": lambda: get(info["hooksPort"], "/test/health", context),
        "Mail capture": lambda: get(info["mailPort"], "/api/v1/info", headers={"Authorization": authorization}),
        "Receiving server": lambda: get(info["receiverPort"], "/api/v1/info", headers={"Authorization": authorization})
    }
    deadline = time.monotonic() + 120
    for name, probe in probes.items():
        status = None
        while status != 200:
            if time.monotonic() > deadline:
                raise StackError(f"{name} did not become ready (last answer: {status}).")
            try:
                status = probe()
            except (OSError, http.client.HTTPException) as error:
                status = type(error).__name__
            if status != 200:
                time.sleep(0.5)


def read_info(state):
    try:
        return json.loads((state / MARKER).read_text())
    except FileNotFoundError:
        raise StackError("The stack is not running. Start it with: stack.py up") from None


def describe(info, state):
    host, ca = info["host"], state / "tls" / "ca.crt"
    return f"""
  Portal         https://{host}:{info['adminPort']}
  Sign in as     admin   (leave the organization ID empty)
  Captured mail  http://127.0.0.1:{info['mailPort']}   user rystem   password {info['mailPassword']}
  Direct mail    http://127.0.0.1:{info['receiverPort']}   same user and password (docs/getting-started.md)
  Public API     https://{host}:{info['apiPort']}
  Mail users     https://{user_host(host)}:{info['userPort']}/user   (a one-time code from Mailbox users)
  Identity       https://{IDP_HOST}:8443, synthetic, for the tests (docs/getting-started.md)
  Marketplace    https://127.0.0.1:{info['hubPort']}/test/..., a stand-in for Licensing Hub (docs/marketplace.md)
  Webhooks       https://{HOOKS_HOST}:8443/hook reaches a lab application; what it got:
                 https://127.0.0.1:{info['hooksPort']}/test/requests
  Mail programs  IMAP 127.0.0.1:{info['imapPort']} (TLS), SMTP 127.0.0.1:{info['smtpsPort']} (TLS) or {info['submissionPort']} (STARTTLS),
                 with an app password made in the portal and the certificate below
  Certificate    {ca}
                 For this run only and not installed anywhere: accept the browser warning, and for curl
                 use   export CURL_CA_BUNDLE={ca}
  Publish DNS    python3 tools/e2e/stack.py dns '<TXT name>' '<TXT value>'{info['option']}
  Stop, remove   python3 tools/e2e/stack.py down{info['option']}
"""


def up(project, state, host):
    started = time.monotonic()
    for tool in ("docker", "openssl", "npm"):
        if not shutil.which(tool):
            raise StackError(f"{tool} is required.")
    if project_exists(project):
        raise StackError(f"Docker already has resources of the project {project}. Remove them with: stack.py down")
    create_state(state)

    def step(text):
        print(f"[{time.monotonic() - started:5.0f}s] {text}", flush=True)

    try:
        values = new_secrets()
        ports = {}
        for name, preferred in PORTS.items():
            ports[name] = free_port(preferred, set(ports.values()))
        subnet = free_subnet(used_subnets())
        write_private(state / "env", "".join(f"{key}={value}\n" for key, value in
                                             environment(state, values, ports, subnet, host).items()))
        step("Generating certificates")
        pin = make_tls(state / "tls", host, values["PFX_PASSWORD"])
        (state / "nginx").mkdir(mode=0o755)
        for name, placeholder, served in (("admin-nginx.conf", "admin.example.test", host),
                                          ("nginx.conf", "mail.example.test", host),
                                          ("user-nginx.conf", "user.example.test", user_host(host))):
            target = state / "nginx" / name
            target.write_text(rename_edge((ROOT / "deploy/nginx" / name).read_text(), placeholder, served))
            target.chmod(0o644)
        # The simulated provider, an unprivileged container user, writes here; the parent folder is private.
        (state / "dns").mkdir(mode=0o777)
        (state / "dns").chmod(0o777)
        dns_stub.save(state / "dns" / "records.json", {})
        step("Building the portal")
        build_portal(state / "portal")
        step("Building the application image (slow the first time)")
        compose(project, state, "build", "application", "verify", "delivery", what="Image build")
        step("Starting PostgreSQL, DNS stub, simulated Azure DNS and mail capture")
        compose(project, state, "up", "-d", "--wait", "postgres", "dns", "azure-dns-simulator", "mailpit", "receiver", "egress",
                "idp", "hub", "hooks", "scanner")
        step("Creating database roles, migrating and granting")
        compose(project, state, "run", "--rm", "-T", "state-init", what="State folder setup")
        compose(project, state, "run", "--rm", "-T", "provision", "prepare", what="Role creation")
        compose(project, state, "run", "--rm", "-T", "migrate", what="Migration")
        compose(project, state, "run", "--rm", "-T", "provision", "grant", what="Grants")
        step("Starting the application and the edges")
        compose(project, state, "up", "-d", "--no-build", "application", "admin-portal", "email-edge", "user-edge",
                "delivery", "webhooks")
        step("Starting the bounce listener")
        compose(project, state, "up", "-d", "--no-build", "--wait", "mx", what="Bounce listener start")
        step("Starting the hosts for mail programs")
        compose(project, state, "up", "-d", "--no-build", "--wait", "imap", "submission", what="Mail program hosts start")
        info = {"project": project, "host": host, "adminPort": ports["admin"], "apiPort": ports["api"],
                "mailPort": ports["mail"], "receiverPort": ports["receiver"], "subnet": subnet,
                "imapPort": ports["imap"], "smtpsPort": ports["smtps"], "submissionPort": ports["submission"],
                "userPort": ports["user"], "idpPort": ports["idp"], "hubPort": ports["hub"], "hooksPort": ports["hooks"],
                "mailPassword": values["MAIL_UI_PASSWORD"], "spkiPin": pin,
                "option": "" if project == "rystem-try" else f" --project {project} --state {state}"}
        wait_until_ready(info, state)
    except BaseException:
        if (state / "env").exists():
            try:
                print(compose(project, state, "logs", "--no-color", "--tail", "30", "application", "admin-portal", "user-edge",
                              "idp", "hub", "delivery", "mx", "imap", "submission", "webhooks", "hooks"))
            except StackError:
                pass
        down(project, state)
        raise
    write_private(state / MARKER, json.dumps(info))
    step("Ready")
    print(describe(info, state))
    print(f"  Temporary administrator password (shown once, you must replace it):\n\n      {values['INITIAL_PASSWORD']}\n")
    return values["INITIAL_PASSWORD"]


def down(project, state):
    if not shutil.which("docker"):
        raise StackError("docker is required.")
    # Without the Compose file: the project label finds everything even when the state is gone.
    run("docker", "compose", "-p", project, "down", "--volumes", "--remove-orphans", cwd="/", what="docker compose down")
    if state.exists():
        if any(state.iterdir()) and not ((state / "env").exists() or (state / MARKER).exists()):
            raise StackError(f"{state} does not look like a stack folder; not deleted.")
        shutil.rmtree(state)


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("command", choices=("up", "down", "dns", "status"))
    parser.add_argument("values", nargs="*")
    parser.add_argument("--project", default="rystem-try", help="Compose project name (default: %(default)s)")
    parser.add_argument("--state", type=Path, help="private folder for secrets and certificates")
    parser.add_argument("--host", default="rystem.localhost", help="browser host name (default: %(default)s)")
    parser.add_argument("--password-file", type=Path, help="up: also write the temporary password here (mode 0600)")
    parser.add_argument("--type", default="TXT", choices=dns_stub.KINDS, help="dns: record type (default: %(default)s)")
    options = parser.parse_intermixed_args(arguments)
    if not re.fullmatch(r"[a-z0-9][a-z0-9_-]{0,40}", options.project):
        parser.error("a project name has lower case letters, digits, - and _")
    if not re.fullmatch(r"([a-z0-9-]+\.)*localhost", options.host):
        parser.error("the host must be localhost or end in .localhost")
    if len(options.values) != (2 if options.command == "dns" and options.values else 0):
        parser.error("dns takes a name and a value; other commands take none")
    state = (options.state or default_state(options.project)).resolve()
    try:
        if options.command == "up":
            password = up(options.project, state, options.host)
            if options.password_file:
                write_private(options.password_file, password)
        elif options.command == "down":
            down(options.project, state)
            print("Stack removed.")
        elif options.command == "status":
            print(describe(read_info(state), state))
        else:
            read_info(state)
            records = state / "dns" / "records.json"
            if options.values:
                dns_stub.add(records, *options.values, options.type)
                print("Published.")
            else:
                for line in dns_stub.lines(dns_stub.load(records)):
                    print(line)
    except (StackError, ValueError) as error:
        print(error, file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        return 130
    return 0


if __name__ == "__main__":
    sys.exit(main())
