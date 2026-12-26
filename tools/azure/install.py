#!/usr/bin/env python3
"""Install or update the whole Azure installation (specification 007, profile GM-A).

    python3 tools/azure/install.py my-installation.tfvars.json

Needs Terraform, the Azure CLI (signed in) and git. The workstation only talks to the Azure management
API: images are built by the registry, and secrets and the database are handled by jobs inside the
virtual network. Safe to run again after a failure and to apply a newer commit. See docs/azure-install.md.
"""
import argparse
import base64
import dataclasses
import fnmatch
import getpass
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[2]
TERRAFORM = ROOT / "infra" / "azure" / "install"
PROVIDERS = ("Microsoft.App", "Microsoft.ContainerRegistry", "Microsoft.ContainerService", "Microsoft.DBforPostgreSQL",
             "Microsoft.KeyVault", "Microsoft.ManagedIdentity", "Microsoft.Network", "Microsoft.OperationalInsights",
             "Microsoft.Storage")
# What Contributor lacks is roleAssignments/write; a subscription without it fails halfway through.
REQUIRED_ACTIONS = ("Microsoft.Resources/subscriptions/resourceGroups/write",
                    "Microsoft.Authorization/roleAssignments/write")
TIERS = {"B": "Burstable", "GP": "GeneralPurpose", "MO": "MemoryOptimized"}
JOBS = ("seed", "db-prepare", "db-migrate", "db-grant")
SECRETS = ("backend-ca", "backend-pfx", "backend-pfx-password", "dkim-wrapping-key", "dns-credential-key",
           "relay-credential-key")
# Encrypts stored mail; exists only with a mail server.
CONTENT_SECRET = "content-encryption-key"
PASSWORD_SECRET = "initial-admin-password"
SECRET_API = "?api-version=2023-07-01"


@dataclasses.dataclass(frozen=True)
class Image:
    repository: str
    dockerfile: str
    # Build context: destination -> source in the repository.
    files: dict
    target: str | None = None


def _image(name, dockerfile, files, target=None):
    return Image(f"rystem/{name}", dockerfile, files, target)


IMAGES = {
    "application": _image("application", "deploy/Dockerfile", {".": "."}, "application"),
    "portal_edge": _image("portal-edge", "infra/azure/images/portal.Dockerfile",
                          {"frontend": "src/frontend", "edge.sh": "infra/azure/images/edge.sh"}),
    "api_edge": _image("api-edge", "infra/azure/images/api-edge.Dockerfile",
                       {"edge.sh": "infra/azure/images/edge.sh"}),
    "resolver": _image("resolver", "infra/azure/images/resolver.Dockerfile",
                       {"unbound.conf": "infra/azure/images/unbound.conf",
                        "resolver.sh": "infra/azure/images/resolver.sh"}),
    "database": _image("database", "infra/azure/images/database.Dockerfile",
                       {"database.sh": "infra/azure/images/database.sh"}),
    "seed": _image("seed", "infra/azure/images/seed.Dockerfile", {"seed_secrets.py": "tools/azure/seed_secrets.py"}),
    "mailhost": _image("mailhost", "deploy/Dockerfile", {".": "."}, "mailhost"),
    "clamav": _image("clamav", "infra/azure/images/clamav.Dockerfile", {}),
}
# Built only for an installation with a mail server.
MAIL_IMAGES = ("mailhost", "clamav")


class InstallError(Exception):
    pass


class CommandError(InstallError):
    def __init__(self, program, detail):
        super().__init__(f"{program} failed. {detail}".strip())
        self.detail = detail


def execute(args, cwd=None, capture=True):
    program = shutil.which(args[0])
    if program is None:
        raise InstallError(f"{args[0]} is not installed or not on PATH.")
    result = subprocess.run([program, *args[1:]], cwd=cwd, text=True,
                            stdout=subprocess.PIPE if capture else None,
                            stderr=subprocess.PIPE if capture else None)
    if result.returncode:
        raise CommandError(args[0], (result.stderr or "").strip()[-2000:])
    return (result.stdout or "").strip()


def allowed(permissions, action):
    def matches(patterns):
        return any(fnmatch.fnmatchcase(action.lower(), pattern.lower()) for pattern in patterns)

    return any(matches(item.get("actions", [])) and not matches(item.get("notActions", [])) for item in permissions)


def declared_variables():
    return set(re.findall(r'^variable "([a-z0-9_]+)"', (TERRAFORM / "variables.tf").read_text(encoding="utf-8"), re.M))


def stage_contexts(commit, directory):
    """One minimal build context per image, taken from the committed sources only."""
    archive = Path(directory) / "source.tar"
    execute(["git", "-C", str(ROOT), "archive", "--format=tar", "-o", str(archive), commit])
    source = Path(directory) / "source"
    with tarfile.open(archive) as stream:
        stream.extractall(source, filter="data")
    contexts = {}
    for key, image in IMAGES.items():
        if not (source / image.dockerfile).is_file():
            raise InstallError(f"{image.dockerfile} is not committed; install from a committed checkout.")
        if image.files == {".": "."}:
            contexts[key] = source
            continue
        context = Path(directory) / key
        context.mkdir()
        shutil.copyfile(source / image.dockerfile, context / "Dockerfile")
        for destination, path in image.files.items():
            if (source / path).is_dir():
                shutil.copytree(source / path, context / destination)
            else:
                shutil.copyfile(source / path, context / destination)
        contexts[key] = context
    return contexts


def reachable(url):
    try:
        with urllib.request.urlopen(url, timeout=15) as response:
            return response.status == 200
    except (OSError, ValueError):
        return False


def resolve_ipv4(name):
    try:
        return {item[4][0] for item in socket.getaddrinfo(name, None, socket.AF_INET)}
    except (OSError, UnicodeError):
        return set()


def server_script(files):
    """Writes the deployment onto the mail server and runs it; none of the files holds a secret."""
    lines = ["#!/bin/sh", "set -eu", "install -d -m 0755 /etc/rystem /opt/rystem"]
    for name, text in sorted(files.items()):
        folder = "/opt/rystem" if name == "mail.sh" else "/etc/rystem"
        encoded = base64.b64encode(text.encode("utf-8")).decode("ascii")
        # Replaced whole: a certificate renewal may run the script meanwhile.
        lines.append(f"printf '%s' '{encoded}' | base64 -d > {folder}/{name}.new")
        if name == "mail.sh":
            lines.append(f"chmod 0755 {folder}/{name}.new")
        lines.append(f"mv -f {folder}/{name}.new {folder}/{name}")
    lines.append("/opt/rystem/mail.sh deploy")
    return "\n".join(lines) + "\n"


STOP_SCRIPT = """#!/bin/sh
set -eu
if [ -x /opt/rystem/mail.sh ]; then /opt/rystem/mail.sh stop; else echo RYSTEM_STOP_OK; fi
"""


def address_records(mail):
    return "\n".join(f"  {name}  A  {mail['public_ip']}" for name in mail["hostnames"])


def ask_password():
    value = os.environ.get("RYSTEM_INITIAL_PASSWORD")
    if value:
        return value
    print("Choose the initial password of the user 'admin' (20 to 128 characters). It must be changed at first sign-in.")
    first = getpass.getpass("Initial password: ")
    if first != getpass.getpass("Repeat it: "):
        raise InstallError("The two passwords differ.")
    return first


def ask_confirmation(text):
    return input(f"{text} Type yes to continue: ").strip().lower() == "yes"


class Installer:
    def __init__(self, settings, run=execute, password=ask_password, confirm=ask_confirmation, sleep=time.sleep,
                 probe=reachable, stage=stage_contexts, local_build=False, assume_yes=False, which=shutil.which,
                 resolve=resolve_ipv4, remove_mail_server=False):
        self.settings_file = Path(settings).resolve()
        self.run = run
        self.password = password
        self.confirm = confirm
        self.sleep = sleep
        self.probe = probe
        self.stage = stage
        self.local_build = local_build
        self.assume_yes = assume_yes
        self.which = which
        self.resolve = resolve
        self.remove_mail_server = remove_mail_server

    # Terraform ---------------------------------------------------------------------------------------------

    def terraform(self, *args, capture=False):
        return self.run(["terraform", f"-chdir={TERRAFORM}", *args], capture=capture)

    def outputs(self):
        if not self.state.is_file():
            return {}
        raw = self.terraform("output", "-json", f"-state={self.state}", capture=True)
        return {name: item["value"] for name, item in json.loads(raw or "{}").items()}

    def apply(self, images, release):
        with tempfile.TemporaryDirectory() as directory:
            phase = Path(directory) / "phase.tfvars.json"
            phase.write_text(json.dumps({"images": images, "app_release": release}), encoding="utf-8")
            for attempt in (1, 2):
                try:
                    self.terraform("apply", "-input=false", "-auto-approve", f"-state={self.state}",
                                   f"-var-file={self.settings_file}", f"-var-file={phase}")
                    break
                except CommandError:
                    if attempt == 2:
                        raise InstallError(
                            "Terraform failed twice; fix the cause shown above and run the installer again. If it "
                            "says a resource already exists, an earlier run created it without recording it: see "
                            "'Recover from a partial installation' in docs/azure-install.md.") from None
                    print("Terraform failed; new permissions can take minutes to apply. Retrying in 90 seconds...")
                    self.sleep(90)
        return self.outputs()

    # Steps ---------------------------------------------------------------------------------------------------

    def load_settings(self):
        try:
            settings = json.loads(self.settings_file.read_text(encoding="utf-8"))
        except (OSError, ValueError) as error:
            raise InstallError(f"Cannot read {self.settings_file}: {error}") from None
        required = ("subscription_id", "location", "name", "operator_ip_ranges")
        if not isinstance(settings, dict) or any(not settings.get(key) for key in required):
            raise InstallError(f"The settings need {', '.join(required)}.")
        if {"images", "app_release"} & settings.keys():
            raise InstallError("images and app_release are managed by the installer; remove them from the settings.")
        unknown = sorted(settings.keys() - declared_variables())
        if unknown:
            raise InstallError(f"Unknown settings: {', '.join(unknown)}. See docs/azure-install.md.")
        if not isinstance(settings.get("email_templates", False), bool):
            raise InstallError("email_templates is true or false, without quotes.")
        if settings.get("mail_server") is not None and not isinstance(settings["mail_server"], dict):
            raise InstallError("mail_server is an object; see docs/azure-install.md.")
        if self.remove_mail_server and settings.get("mail_server") is not None:
            raise InstallError("--remove-mail-server deletes the mail server; remove mail_server from the settings too.")
        self.settings = settings
        self.state = self.settings_file.parent / f"{settings['name']}.tfstate"

    def require_committed_sources(self):
        # Terraform reads the edge and grant files from disk; the images are built from the commit.
        changes = self.run(["git", "-C", str(ROOT), "status", "--porcelain", "--untracked-files=no"])
        if changes:
            raise InstallError(f"Commit or stash the changes of the checkout first:\n{changes}")

    def require_tools(self):
        needed = ["git", "az", "terraform", *(["docker"] if self.local_build else [])]
        missing = [name for name in needed if self.which(name) is None]
        if missing:
            raise InstallError(f"Install {', '.join(missing)} first; see docs/azure-install.md.")
        if not hasattr(tarfile, "data_filter"):
            raise InstallError("This Python cannot extract archives safely; use Python 3.12 or later.")
        try:
            version = json.loads(self.run(["terraform", "version", "-json"]))["terraform_version"]
            major, minor = (int(part) for part in version.split(".")[:2])
        except (ValueError, KeyError) as error:
            raise InstallError(f"Cannot read the Terraform version: {error}") from None
        if major != 1 or minor < 9:
            raise InstallError(f"Terraform 1.9 or a later 1.x is needed; this is {version}.")

    def sign_in(self):
        subscription = self.settings["subscription_id"]
        try:
            self.run(["az", "account", "set", "--subscription", subscription])
            active = self.run(["az", "account", "show", "--query", "id", "--output", "tsv"])
        except CommandError as error:
            raise InstallError(f"Sign in with 'az login' first. {error.detail}") from None
        if active.lower() != subscription.lower():
            raise InstallError("The Azure CLI is not using the subscription of the settings.")

    def check_permissions(self):
        url = (f"https://management.azure.com/subscriptions/{self.settings['subscription_id']}"
               "/providers/Microsoft.Authorization/permissions?api-version=2022-04-01")
        try:
            permissions = json.loads(self.run(["az", "rest", "--method", "get", "--url", url]))["value"]
            missing = [action for action in REQUIRED_ACTIONS if not allowed(permissions, action)]
        except (CommandError, ValueError, LookupError, TypeError, AttributeError):
            print("Could not check your permissions; you need Owner, or Contributor plus "
                  "Role Based Access Control Administrator, on the subscription.")
            return
        if missing:
            raise InstallError(f"Your account may not {', '.join(missing)} on the subscription. Ask for Owner, or "
                               "Contributor plus Role Based Access Control Administrator.")

    def check_resource_groups(self):
        if self.state.is_file():
            return
        for group in (f"{self.settings['name']}-rg", f"{self.settings['name']}-aca-rg"):
            if self.run(["az", "group", "exists", "--name", group]) == "true":
                raise InstallError(
                    f"The resource group {group} exists but {self.state} does not. Restore that state file (an "
                    "installation cannot be updated without it), choose another name, or delete the group if it "
                    "holds nothing you need.")

    def check_database_offer(self):
        """New subscriptions are often refused PostgreSQL in some regions."""
        location = self.settings["location"]
        sku = self.settings.get("postgres_sku") or "B_Standard_B1ms"
        try:
            offer = json.loads(self.run(["az", "postgres", "flexible-server", "list-skus", "--location", location,
                                         "--output", "json"]))[0]
            restricted = any(item["name"] == "OfferRestricted" and item["status"] == "Enabled"
                             for item in offer.get("supportedFeatures") or [])
            editions = {item["name"].lower(): [size["name"] for size in item["supportedServerSkus"]]
                        for item in offer["supportedServerEditions"]}
            versions = [item["name"] for item in offer["supportedServerVersions"]]
        except (CommandError, ValueError, LookupError, TypeError, AttributeError):
            print(f"Could not check the PostgreSQL offer of {location}; Terraform reports it if it is missing.")
            return
        if restricted or not editions:
            raise InstallError(f"Azure does not offer PostgreSQL in {location} to this subscription. "
                               f"{offer.get('reason') or ''} Choose another location.")
        tier, _, size = sku.partition("_")
        sizes = editions.get(TIERS.get(tier, "").lower(), [])
        if size.lower() not in (name.lower() for name in sizes):
            raise InstallError(f"PostgreSQL {sku} is not offered in {location}; set postgres_sku or location.")
        if "17" not in versions:
            raise InstallError(f"PostgreSQL 17 is not offered in {location}; choose another location.")

    def register_providers(self):
        print("Registering resource providers...")
        for namespace in (*PROVIDERS, *(["Microsoft.Compute"] if self.settings.get("mail_server") else [])):
            self.run(["az", "provider", "register", "--namespace", namespace, "--wait"])

    def secret(self, vault_id, name):
        """Metadata of a secret through the management API, which never returns its value."""
        url = f"https://management.azure.com{vault_id}/secrets/{name}{SECRET_API}"
        try:
            return json.loads(self.run(["az", "rest", "--method", "get", "--url", url]))
        except CommandError as error:
            if "NotFound" in error.detail or "Not Found" in error.detail:
                return None
            raise

    def ensure_initial_password(self, vault_id):
        if self.secret(vault_id, PASSWORD_SECRET) is not None:
            return
        value = self.password()
        if not 20 <= len(value) <= 128 or not value.strip():
            raise InstallError("The initial password needs 20 to 128 characters.")
        url = f"https://management.azure.com{vault_id}/secrets/{PASSWORD_SECRET}{SECRET_API}"
        # A private file keeps the value out of the process list.
        with tempfile.TemporaryDirectory() as directory:
            body = Path(directory) / "secret.json"
            body.write_text(json.dumps({"properties": {"value": value}}), encoding="utf-8")
            body.chmod(0o600)
            self.run(["az", "rest", "--method", "put", "--url", url, "--body", f"@{body}", "--output", "none"])

    def digest(self, registry, reference):
        try:
            return self.run(["az", "acr", "repository", "show", "--name", registry, "--image", reference,
                             "--query", "digest", "--output", "tsv"])
        except CommandError as error:
            if any(text in error.detail.lower() for text in ("not found", "unknown", "not known")):
                return None
            raise

    def build_images(self, registry):
        with_mail = self.settings.get("mail_server") is not None
        commit = self.run(["git", "-C", str(ROOT), "rev-parse", "--short=12", "HEAD"])
        digests = {}
        with tempfile.TemporaryDirectory() as directory:
            contexts = None
            for key, image in IMAGES.items():
                if key in MAIL_IMAGES and not with_mail:
                    continue
                reference = f"{image.repository}:{commit}"
                digests[key] = self.digest(registry["name"], reference)
                if digests[key]:
                    continue
                contexts = contexts or self.stage(commit, directory)
                print(f"Building {image.repository}...")
                self.build(registry, image, reference, contexts[key])
                digests[key] = self.digest(registry["name"], reference)
                if not digests[key]:
                    raise InstallError(f"The registry does not hold {reference} after the build.")
        return digests

    def build(self, registry, image, reference, context):
        dockerfile = image.dockerfile if image.files == {".": "."} else "Dockerfile"
        target = ["--target", image.target] if image.target else []
        if self.local_build:
            name = f"{registry['login_server']}/{reference}"
            self.run(["az", "acr", "login", "--name", registry["name"]])
            self.run(["docker", "build", "--platform", "linux/amd64", "--tag", name, "--file", dockerfile,
                      *target, "."], cwd=context, capture=False)
            self.run(["docker", "push", name], cwd=context, capture=False)
        else:
            try:
                self.run(["az", "acr", "build", "--registry", registry["name"], "--image", reference,
                          "--file", dockerfile, *target, "."], cwd=context, capture=False)
            except CommandError as error:
                raise InstallError(
                    f"The registry build of {image.repository} failed. {error.detail} If the message above is "
                    "TasksOperationsNotAllowed (common with free credits) or 'toomanyrequests' (Docker Hub limit), "
                    "run again with --local-build, which needs Docker.") from None

    def run_job(self, resource_group, job):
        name = f"{self.settings['name']}-{job}"
        scope = ["--name", name, "--resource-group", resource_group]
        for attempt in range(1, 4):
            print(f"Running job {name}...")
            try:
                execution = self.run(["az", "containerapp", "job", "start", *scope, "--query", "name",
                                      "--output", "tsv"])
            except CommandError as error:
                status = f"not started ({error.detail[-500:]})"
            else:
                status = self.wait_for_job(name, scope, execution)
            if status == "Succeeded":
                return
            if attempt < 3:
                print(f"Job {name} ended as {status}; new permissions can take minutes. Retrying...")
                self.sleep(90)
        raise InstallError(
            f"Job {name} did not succeed; the applications were not changed. Read its log with "
            f"(after: az extension add --name containerapp) "
            f"az containerapp job logs show --name {name} --resource-group {resource_group} --container {job}. "
            "Then run the installer again.")

    def wait_for_job(self, name, scope, execution):
        """A started execution is followed to its end: a second one must never run beside it."""
        check = (f"Check it with: az containerapp job execution list --name {name} "
                 f"--resource-group {scope[-1]}. Then run the installer again.")
        errors = 0
        for _ in range(180):
            try:
                status = self.run(["az", "containerapp", "job", "execution", "show", *scope, "--job-execution-name",
                                   execution, "--query", "properties.status", "--output", "tsv"])
                errors = 0
            except CommandError as error:
                errors += 1
                if errors >= 6:
                    raise InstallError(f"Cannot read the status of job {name}. {error.detail} {check}") from None
                status = None
            if status in ("Succeeded", "Failed", "Degraded", "Stopped"):
                return status
            self.sleep(10)
        raise InstallError(f"Job {name} did not finish in 30 minutes. {check}")

    def bind_domain(self, resource_group, domain):
        scope = ["--resource-group", resource_group, "--name", domain["app_name"]]
        bound = json.loads(self.run(["az", "containerapp", "hostname", "list", *scope, "--output", "json"]) or "[]")
        if any(item["name"] == domain["hostname"] and item.get("bindingType") == "SniEnabled" for item in bound):
            return
        if not self.settings.get("dns_zone_id"):
            print(f"Create these DNS records for {domain['hostname']}:\n"
                  f"  {domain['hostname']}  CNAME  {domain['cname_target']}\n"
                  f"  {domain['txt_name']}  TXT  {domain['txt_value']}\n"
                  "If the zone has CAA records, they must allow digicert.com.")
            if not self.confirm("Are both records published?"):
                print("The custom name is not bound yet. Run the installer again after publishing the records.")
                return
        hostname = ["--hostname", domain["hostname"]]
        if not any(item["name"] == domain["hostname"] for item in bound):
            self.run(["az", "containerapp", "hostname", "add", *scope, *hostname])
        print("Requesting the free managed certificate; this can take several minutes...")
        self.run(["az", "containerapp", "hostname", "bind", *scope, *hostname, "--environment",
                  domain["environment"], "--validation-method", "CNAME"])

    # Mail server ---------------------------------------------------------------------------------------------

    def run_on_server(self, resource_group, vm, script):
        """Through the management API: the server needs no open management port. Azure reports success even when
        the script failed, so callers look for the line the script prints last."""
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "server.sh"
            path.write_text(script, encoding="utf-8", newline="\n")
            try:
                self.run(["az", "vm", "start", "--resource-group", resource_group, "--name", vm, "--output", "none"])
                answer = self.run(["az", "vm", "run-command", "invoke", "--resource-group", resource_group, "--name",
                                   vm, "--command-id", "RunShellScript", "--scripts", f"@{path}", "--output", "json"])
                return "\n".join(item.get("message", "") for item in json.loads(answer)["value"])
            except CommandError as error:
                raise InstallError(f"Cannot run a command on the mail server {vm}. {error.detail} "
                                   "Then run the installer again.") from None
            except (ValueError, LookupError, TypeError, AttributeError):
                raise InstallError(f"Unexpected answer of the run command on the mail server {vm}.") from None

    def stop_mail_hosts(self, resource_group, mail):
        print("Stopping the mail hosts while the database is updated...")
        message = self.run_on_server(resource_group, mail["vm_name"], STOP_SCRIPT)
        if "RYSTEM_STOP_OK" not in message:
            raise InstallError(f"Could not stop the mail hosts; the database was not changed.\n{message}")

    def records_lead_to(self, mail):
        return all(mail["public_ip"] in self.resolve(name) for name in mail["hostnames"])

    def deploy_mail(self, resource_group, mail, files):
        automatic = " (created in your Azure DNS zone)" if self.settings.get("dns_zone_id") else ""
        print(f"\nAddress records of the mail server{automatic}:\n{address_records(mail)}\n"
              "If the zone has CAA records, they must allow letsencrypt.org.")
        if not self.settings.get("dns_zone_id") and not self.records_lead_to(mail):
            if not self.confirm("Are the address records published?"):
                print("The mail server is not deployed yet. Publish the records and run the installer again.")
                return False
        print("Deploying the mail server; the first time takes several minutes...")
        message = self.run_on_server(resource_group, mail["vm_name"], server_script(files))
        if "RYSTEM_CERTIFICATE_PENDING" in message:
            raise InstallError(
                "The mail server could not get its certificates, so its hosts are not running. Each name needs:\n"
                f"{address_records(mail)}\nWait for DNS and run the installer again. Let's Encrypt allows only a few "
                f"failed attempts per hour.\n{message}")
        if "RYSTEM_DEPLOY_OK" not in message:
            raise InstallError("The mail server was not deployed; the portal and the API are installed. Fix the cause "
                               f"and run the installer again.\n{message}")
        return True

    def set_reverse_dns(self, mail, images, release):
        """Azure accepts a reverse name only once it resolves to the address."""
        name = mail["hostnames"][0]
        if release["reverse_fqdn"] == name or mail["public_ip"] not in self.resolve(name):
            return
        print(f"Setting the reverse DNS of {mail['public_ip']} to {name}...")
        try:
            self.apply(images, {**release, "reverse_fqdn": name})
        except InstallError:
            self.apply(images, release)
            print("Reverse DNS is not set yet; Azure may not see the record. Run the installer again later.")

    def mail_summary(self, mail, user_url):
        name = mail["hostnames"][0]
        print(f"\nMail server: {name} ({mail['public_ip']}). Add your receiving domains in the portal; it shows the "
              "MX and other records of each.")
        if mail["direct_delivery"]:
            print(f"Direct delivery: in 'Platform delivery' add a sending address with public address "
                  f"{mail['public_ip']}, local address {mail['private_ip']} and EHLO name {name}, and publish\n"
                  f"  v=spf1 ip4:{mail['public_ip']} -all\nunder the SPF record name you enter there.")
        if user_url:
            print(f"Page of mail users (public): {user_url}")
        print("Back up the content encryption key of the key vault: without it stored mail cannot be read.")

    def install(self):
        self.load_settings()
        self.require_tools()
        self.require_committed_sources()
        # Everything that only reads comes before the question and before any change.
        self.sign_in()
        self.check_permissions()
        self.check_resource_groups()
        name, location = self.settings["name"], self.settings["location"]
        if not self.assume_yes and not self.confirm(f"This creates or updates billable resources for '{name}' in {location} "
                            f"(subscription {self.settings['subscription_id']}); see docs/azure-install.md."):
            raise InstallError("Nothing was changed.")
        self.register_providers()
        self.check_database_offer()
        self.terraform("init", "-input=false")
        previous = self.outputs().get("deployment") or {}
        images, release = previous.get("images"), previous.get("app_release")
        wanted = self.settings.get("mail_server") is not None
        running = bool(release and release.get("mail"))
        if running and not wanted and not self.remove_mail_server:
            raise InstallError(
                "This installation runs a mail server and the settings have no mail_server. Put it back, or pass "
                "--remove-mail-server to delete the server and its public address. Remove the MX records first; "
                "stored mail and its key stay.")

        print("Creating the network, database, vault, storage and registry...")
        outputs = self.apply(images, release)
        resource_group = outputs["resource_group_name"]
        self.ensure_initial_password(outputs["vault_id"])

        images = self.build_images(outputs["registry"])
        # The applications keep their images and secret versions until the database is ready.
        self.apply(images, release)
        mail = outputs.get("mail_server")
        # Mail hosts of the previous version must not run while the database changes.
        if mail and running:
            self.stop_mail_hosts(resource_group, mail)
        for job in JOBS:
            self.run_job(resource_group, job)

        versions = {}
        for secret in (*SECRETS, *([CONTENT_SECRET] if wanted else [])):
            metadata = self.secret(outputs["vault_id"], secret)
            if metadata is None:
                raise InstallError(f"The seed job did not create the secret {secret}.")
            versions[secret] = metadata["properties"]["secretUriWithVersion"].rstrip("/").split("/")[-1]

        print("Deploying the portal, the API and the workers...")
        # The grant job has just run, so the new release may use what the settings switch on.
        release = {"images": images, "secret_versions": versions,
                   "email_templates": self.settings.get("email_templates", False), "mail": wanted,
                   # A reverse name already accepted stays until the server is removed.
                   "reverse_fqdn": (release or {}).get("reverse_fqdn") if wanted else None}
        outputs = self.apply(images, release)
        mail, deployed = outputs.get("mail_server"), False
        if mail:
            deployed = self.deploy_mail(resource_group, mail, outputs["mail_deployment"])
            if deployed:
                self.set_reverse_dns(mail, images, release)
        if outputs.get("api_custom_domain"):
            self.bind_domain(resource_group, outputs["api_custom_domain"])

        document = f"{outputs['api_url']}/api/email/openapi.json"
        for _ in range(30):
            if self.probe(document):
                print("The public API answers.")
                break
            self.sleep(20)
        else:
            print(f"The public API does not answer yet at {document}; check the revisions of the applications.")
        print(f"\nPortal (only from the operator addresses): {outputs['portal_url']}\n"
              f"Public API: {outputs['api_url']}\n"
              "Sign in as 'admin' with the initial password, change it and enroll the second factor.\n"
              f"Keep {self.state.name} private and backed up: it describes the installation.")
        if deployed:
            self.mail_summary(mail, outputs.get("user_url"))
        if running and not wanted:
            print("The mail server was removed. Make sure no MX record still points to it.")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("settings", type=Path, help="JSON file with the Terraform variables of the installation")
    parser.add_argument("--yes", action="store_true", help="do not ask before creating or updating resources")
    parser.add_argument("--local-build", action="store_true",
                        help="build with the local Docker instead of the registry build service")
    parser.add_argument("--remove-mail-server", action="store_true",
                        help="delete the mail server of this installation (with mail_server removed from the settings)")
    args = parser.parse_args(argv)
    try:
        Installer(args.settings, local_build=args.local_build, assume_yes=args.yes,
                  remove_mail_server=args.remove_mail_server).install()
    except InstallError as error:
        print(error, file=sys.stderr)
        return 1
    except (EOFError, KeyboardInterrupt):
        print("Interrupted; run the installer again to continue.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
