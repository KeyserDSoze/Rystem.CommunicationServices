#!/usr/bin/env python3
"""Install or update the whole Azure installation (specification 007, profile GM-A).

    python3 tools/azure/install.py my-installation.tfvars.json

Needs Terraform, the Azure CLI (signed in) and git. The workstation only talks to the Azure management
API: images are built by the registry, and secrets and the database are handled by jobs inside the
virtual network. Safe to run again after a failure and to apply a newer commit. See docs/azure-install.md.
"""
import argparse
import dataclasses
import getpass
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[2]
TERRAFORM = ROOT / "infra" / "azure" / "install"
PROVIDERS = ("Microsoft.App", "Microsoft.ContainerRegistry", "Microsoft.DBforPostgreSQL", "Microsoft.KeyVault",
             "Microsoft.ManagedIdentity", "Microsoft.Network", "Microsoft.OperationalInsights", "Microsoft.Storage")
JOBS = ("seed", "db-prepare", "db-migrate", "db-grant")
SECRETS = ("backend-ca", "backend-pfx", "backend-pfx-password", "dkim-wrapping-key", "dns-credential-key",
           "relay-credential-key")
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
}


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
                 probe=reachable, stage=stage_contexts, local_build=False, assume_yes=False):
        self.settings_file = Path(settings).resolve()
        self.run = run
        self.password = password
        self.confirm = confirm
        self.sleep = sleep
        self.probe = probe
        self.stage = stage
        self.local_build = local_build
        self.assume_yes = assume_yes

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
            self.terraform("apply", "-input=false", "-auto-approve", f"-state={self.state}",
                           f"-var-file={self.settings_file}", f"-var-file={phase}")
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
        self.settings = settings
        self.state = self.settings_file.parent / f"{settings['name']}.tfstate"

    def require_committed_sources(self):
        # Terraform reads the edge and grant files from disk; the images are built from the commit.
        changes = self.run(["git", "-C", str(ROOT), "status", "--porcelain", "--untracked-files=no"])
        if changes:
            raise InstallError(f"Commit or stash the changes of the checkout first:\n{changes}")

    def prepare_subscription(self):
        subscription = self.settings["subscription_id"]
        try:
            self.run(["az", "account", "set", "--subscription", subscription])
            active = self.run(["az", "account", "show", "--query", "id", "--output", "tsv"])
        except CommandError as error:
            raise InstallError(f"Sign in with 'az login' first. {error.detail}") from None
        if active.lower() != subscription.lower():
            raise InstallError("The Azure CLI is not using the subscription of the settings.")
        print("Registering resource providers...")
        for namespace in PROVIDERS:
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
        commit = self.run(["git", "-C", str(ROOT), "rev-parse", "--short=12", "HEAD"])
        digests = {}
        with tempfile.TemporaryDirectory() as directory:
            contexts = None
            for key, image in IMAGES.items():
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
            self.run(["az", "acr", "build", "--registry", registry["name"], "--image", reference,
                      "--file", dockerfile, *target, "."], cwd=context, capture=False)

    def run_job(self, resource_group, job):
        name = f"{self.settings['name']}-{job}"
        scope = ["--name", name, "--resource-group", resource_group]
        for attempt in range(1, 4):
            print(f"Running job {name}...")
            execution = self.run(["az", "containerapp", "job", "start", *scope, "--query", "name", "--output", "tsv"])
            for _ in range(180):
                status = self.run(["az", "containerapp", "job", "execution", "show", *scope, "--job-execution-name",
                                   execution, "--query", "properties.status", "--output", "tsv"])
                if status in ("Succeeded", "Failed", "Degraded", "Stopped"):
                    break
                self.sleep(10)
            if status == "Succeeded":
                return
            if attempt < 3:
                print(f"Job {name} ended as {status}; new permissions can take minutes. Retrying...")
                self.sleep(90)
        raise InstallError(
            f"Job {name} did not succeed; the applications were not changed. "
            f"Read its log with: az containerapp job logs show --name {name} --resource-group {resource_group} "
            f"--container {job}. Then run the installer again.")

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

    def install(self):
        self.load_settings()
        self.require_committed_sources()
        name, location = self.settings["name"], self.settings["location"]
        if not self.assume_yes and not self.confirm(f"This creates or updates billable resources for '{name}' in {location} "
                            f"(subscription {self.settings['subscription_id']}); see docs/azure-install.md."):
            raise InstallError("Nothing was changed.")
        self.prepare_subscription()
        self.terraform("init", "-input=false")
        previous = self.outputs().get("deployment") or {}
        images, release = previous.get("images"), previous.get("app_release")

        print("Creating the network, database, vault, storage and registry...")
        outputs = self.apply(images, release)
        resource_group = outputs["resource_group_name"]
        self.ensure_initial_password(outputs["vault_id"])

        images = self.build_images(outputs["registry"])
        # The applications keep their images and secret versions until the database is ready.
        self.apply(images, release)
        for job in JOBS:
            self.run_job(resource_group, job)

        versions = {}
        for secret in SECRETS:
            metadata = self.secret(outputs["vault_id"], secret)
            if metadata is None:
                raise InstallError(f"The seed job did not create the secret {secret}.")
            versions[secret] = metadata["properties"]["secretUriWithVersion"].rstrip("/").split("/")[-1]

        print("Deploying the portal, the API and the workers...")
        outputs = self.apply(images, {"images": images, "secret_versions": versions})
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


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("settings", type=Path, help="JSON file with the Terraform variables of the installation")
    parser.add_argument("--yes", action="store_true", help="do not ask before creating or updating resources")
    parser.add_argument("--local-build", action="store_true",
                        help="build with the local Docker instead of the registry build service")
    args = parser.parse_args(argv)
    try:
        Installer(args.settings, local_build=args.local_build, assume_yes=args.yes).install()
    except InstallError as error:
        print(error, file=sys.stderr)
        return 1
    except (EOFError, KeyboardInterrupt):
        print("Interrupted; run the installer again to continue.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
