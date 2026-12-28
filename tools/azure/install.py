#!/usr/bin/env python3
"""Install or update the whole Azure installation on Kubernetes (specification 007, ADR 0275).

    python3 tools/azure/install.py my-installation.json

Needs Terraform, the Azure CLI (signed in), kubectl, kubelogin, Helm and git. Images are built by the registry;
keys, database, schema and grants are handled by jobs in the cluster. Safe to run again after a failure and to
apply a newer commit. See docs/azure-install.md.
"""
import argparse
import copy
import dataclasses
import fnmatch
import getpass
import ipaddress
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
TERRAFORM = ROOT / "infra" / "azure" / "aks"
CHART = ROOT / "deploy" / "helm" / "rystem-mail"
PRESETS = Path(__file__).resolve().parent / "presets"
NAMESPACE = "rystem"
RELEASE = "rystem"
PROVIDERS = ("Microsoft.ContainerRegistry", "Microsoft.ContainerService", "Microsoft.DBforPostgreSQL",
             "Microsoft.Insights", "Microsoft.KeyVault", "Microsoft.ManagedIdentity", "Microsoft.Network",
             "Microsoft.OperationalInsights", "Microsoft.Storage")
# What Contributor lacks is roleAssignments/write; a subscription without it fails halfway through.
REQUIRED_ACTIONS = ("Microsoft.Resources/subscriptions/resourceGroups/write",
                    "Microsoft.Authorization/roleAssignments/write")
TIERS = {"B": "Burstable", "GP": "GeneralPurpose", "MO": "MemoryOptimized"}
# Default max_connections of Flexible Server by size; other sizes need database.max_connections.
MAX_CONNECTIONS = {"B_Standard_B1ms": 50, "B_Standard_B2s": 429, "B_Standard_B2ms": 859,
                   "GP_Standard_D2ds_v5": 859, "GP_Standard_D4ds_v5": 1718, "GP_Standard_D8ds_v5": 3437,
                   "GP_Standard_D2s_v3": 859, "GP_Standard_D4s_v3": 1718}
# Same names as infra/azure/aks, the chart and deploy/database/roles (contract test).
CAPABILITIES = {
    "Postgres": "rystem_auth", "PostgresTenant": "rystem_tenant", "PostgresApiKeyIngress": "rystem_api_key_ingress",
    "PostgresApiKeyAuthentication": "rystem_api_key_auth", "PostgresApiKeySendAuthorization": "rystem_api_key_send",
    "PostgresEmailOutbox": "rystem_outbox_enqueue", "PostgresOutboxStatus": "rystem_outbox_status",
    "PostgresDnsWorker": "rystem_dns_worker", "PostgresOutboxRetention": "rystem_outbox_retention",
    "PostgresOutboxWorker": "rystem_outbox_worker", "PostgresDkimSigning": "rystem_signing",
    "PostgresFeedbackCorrelation": "rystem_feedback_correlation", "PostgresRecipientBounce": "rystem_bounce_feedback",
    "PostgresDnsProvisioning": "rystem_dns_provisioning", "PostgresMx": "rystem_mx",
    "PostgresDelivery": "rystem_delivery", "PostgresMailAccess": "rystem_mail_access",
    "PostgresMailAuth": "rystem_mail_auth", "PostgresMailSubmit": "rystem_mail_submit",
    "PostgresMailMaintenance": "rystem_mail_maintenance", "PostgresMailUser": "rystem_mail_user",
    "PostgresMarketplace": "rystem_marketplace", "PostgresWebhookDispatch": "rystem_webhook_dispatch",
    "PostgresEmailUpload": "rystem_email_upload", "PostgresContentRetention": "rystem_content_retention",
}
# Encrypts stored mail and attachments; exists only with one of them.
CONTENT_SECRET = "content-encryption-key"
SECRETS = ("backend-ca", "backend-pfx", "backend-pfx-password", "dkim-wrapping-key", "dns-credential-key",
           "relay-credential-key", "webhook-secret-key")
PASSWORD_SECRET = "initial-admin-password"
# Selling through the Licensing Hub: keys the operator brings, never generated here and never in the settings file.
# Name in the vault: (environment variable, minimum length, prompt).
MARKETPLACE_SECRETS = {
    "marketplace-hub-api-key": ("RYSTEM_MARKETPLACE_HUB_API_KEY", 16,
                                "API key the Licensing Hub issued for this installation"),
    "marketplace-webhook-key": ("RYSTEM_MARKETPLACE_WEBHOOK_KEY", 32,
                                "Key the hub sends with every webhook (you choose it)"),
    "marketplace-signing-secret": ("RYSTEM_MARKETPLACE_SIGNING_SECRET", 32,
                                   "Secret the hub signs webhooks with (you choose it)"),
    "marketplace-entra-client-secret": ("RYSTEM_MARKETPLACE_ENTRA_CLIENT_SECRET", 8,
                                        "Client secret of the app registration customers sign in with"),
}
# The value of the header an rspamd elsewhere asks for: a secret of the cluster, not of the vault, and the question
# asked for it.
FILTER_SECRET = "content-filter-header"
FILTER_SECRET_QUESTION = ("RYSTEM_CONTENT_FILTER_SECRET", 1, "Value of the header your rspamd asks for")
SECRET_API = "?api-version=2023-07-01"
CERT_MANAGER_CHART = "oci://quay.io/jetstack/charts/cert-manager"
CERT_MANAGER_VERSION = "v1.22.0"
# Image index digests of that release.
CERT_MANAGER_DIGESTS = {
    "controller": "sha256:cf1702d844d598bb53e8a4dd4effe4f841b3794859283f82fb8f450dd0e46802",
    "webhook": "sha256:22153db422d5069ee492b77d62891e4b8b9ab9dd11f18eaee0ff24d4af89ee5b",
    "cainjector": "sha256:bdadc8b553f396f148ad62586b573f8faf47a1e4fc4891114374e1ac387aa7ca",
    "acmesolver": "sha256:e2ee200a9dbff9adc03965c64177513412deae42f7a5b838f75567b58c5b9cbb",
    "startupapicheck": "sha256:311055fc234654f6a1fa2d2ab3056e4e50c78bd5bad8874122da53ff19cb151b",
}
# Installed here, not as the AKS add-on: KEDA before 2.20 adds up the figures of every service of the namespace
# (kedacore/keda#7641), and the add-on of Kubernetes 1.36 is 2.19.
KEDA_CHART = "keda"
KEDA_REPOSITORY = "https://kedacore.github.io/charts"
KEDA_VERSION = "2.21.2"
# Image index digests of that release.
KEDA_DIGESTS = {
    "keda": "sha256:23a924c8e5af169e337d6dd2615428b568e7512aeafb09cf292805ddd623a9f0",
    "metricsApiServer": "sha256:312450410c89ef0e0aa0d3f93457f6ffa474d34931da2050d45e4ff63fe7c3ca",
    "webhooks": "sha256:6cdf87de6a64d0822bc575d6a630d77256ebc5ec64a8e4de3b3d021192ab8804",
}
LETS_ENCRYPT = "https://acme-v02.api.letsencrypt.org/directory"
SERVICES = ("portal", "api", "user", "dispatch", "dns", "retention", "mx", "imap", "submission", "delivery", "clamav",
            "rspamd", "webhooks")
SERVICE_KEYS = {"autoscaling": "autoscaling", "min_replicas": "minReplicas", "max_replicas": "maxReplicas",
                "cpu_target": "cpuTarget", "connections_target": "connectionsTarget",
                "backlog_target": "backlogTarget", "storage": "storage", "storage_class": "storageClass"}
HOSTS = {"portal": "portal", "api": "api", "user": "user", "mx": "mx", "imap": "imap", "submission": "smtp",
         "egress": "out"}
HOST = re.compile(r"(?=.{1,253}\Z)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.){2,}[a-z]([a-z0-9-]{0,61}[a-z0-9])?")


def _shape(*keys):
    return {key: None for key in keys}


# Every setting an operator may give; anything else is refused.
SHAPE = {
    **_shape("subscription_id", "location", "name", "preset", "operator_ip_ranges", "portal_ip_ranges", "domain",
             "dns_zone_id", "acme_email", "acme_server", "high_availability", "email_templates", "spf_include",
             "dns_providers", "dns_provisioning_zone_ids", "log_daily_quota_gb", "tags"),
    "hostnames": _shape(*HOSTS),
    "mail": _shape("enabled", "direct_delivery", "egress_check_url"),
    "content_filter": _shape("enabled", "url", "secret_header", "reject_score", "refuse_when_unavailable",
                             "overrides"),
    "marketplace": _shape("enabled", "hub_url", "entra_client_id", "webhook_key_header", "email_tag"),
    "webhooks": _shape("enabled"),
    "attachments": _shape("enabled", "accept"),
    "cluster": {**_shape("kubernetes_version", "sku_tier", "zones"),
                "system_pool": _shape("vm_size", "min_count", "max_count", "os_disk_size_gb"),
                "user_pool": _shape("vm_size", "min_count", "max_count", "os_disk_size_gb")},
    "database": _shape("sku", "storage_mb", "high_availability", "max_connections", "pool_size"),
    "services": {name: _shape(*SERVICE_KEYS) for name in SERVICES},
    "resources": {name: _shape("requests", "limits") for name in (*SERVICES, "edge", "unbound", "job")},
}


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
    "seed": _image("seed", "infra/azure/images/seed.Dockerfile",
                   {name: f"tools/azure/{name}" for name in ("seed_secrets.py", "pod_secrets.py",
                                                             "workload_identity.py")}),
    "mailhost": _image("mailhost", "deploy/Dockerfile", {".": "."}, "mailhost"),
    "clamav": _image("clamav", "infra/azure/images/clamav.Dockerfile", {}),
    "rspamd": _image("rspamd", "infra/azure/images/rspamd.Dockerfile",
                     {name: f"deploy/rspamd/{name}" for name in ("local.d", "lua.local.d", "disabled-modules",
                                                                 "rspamd.conf.local.override")}),
}
# Built only for an installation with mail; the scanner also for one with attachments.
MAIL_IMAGES = ("mailhost", "clamav")
CHART_IMAGES = {"application": "application", "mailhost": "mailhost", "portal_edge": "portalEdge",
                "api_edge": "apiEdge", "resolver": "resolver", "database": "database", "seed": "tools",
                "clamav": "clamav", "rspamd": "rspamd"}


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


def ask_key(name):
    variable, _, prompt = MARKETPLACE_SECRETS.get(name) or FILTER_SECRET_QUESTION
    value = os.environ.get(variable)
    return value if value is not None else getpass.getpass(f"{prompt} ({variable}): ")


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


# Settings --------------------------------------------------------------------------------------------------

def merge(base, extra):
    result = copy.deepcopy(base)
    for key, value in extra.items():
        if isinstance(value, dict) and isinstance(result.get(key), dict):
            result[key] = merge(result[key], value)
        else:
            result[key] = copy.deepcopy(value)
    return result


def _unknown(value, shape, path=""):
    if not isinstance(value, dict):
        raise InstallError(f"{path.rstrip('.') or 'The settings'} is an object; see docs/azure-install.md.")
    for key, item in value.items():
        if key not in shape:
            raise InstallError(f"Unknown setting {path}{key}. See docs/azure-install.md.")
        if shape[key] is not None and item is not None:
            _unknown(item, shape[key], f"{path}{key}.")


# The same rule as infra/azure/aks: private and loopback ranges never reach the public side.
PRIVATE = tuple(ipaddress.ip_network(item) for item in ("0.0.0.0/8", "10.0.0.0/8", "127.0.0.0/8", "172.16.0.0/12",
                                                        "192.168.0.0/16"))


def _public_ranges(value):
    try:
        networks = [ipaddress.ip_network(item, strict=True) for item in value]
    except (ValueError, TypeError):
        return False
    return all(n.version == 4 and n.prefixlen >= 16 and not any(n.subnet_of(p) for p in PRIVATE) for n in networks)


def hostnames(settings):
    mail = settings["mail"]
    names = ["portal", "api", *(["user", "mx", "imap", "submission"] if mail["enabled"] else []),
             *(["egress"] if mail["direct_delivery"] else [])]
    given = settings.get("hostnames") or {}
    domain = settings.get("domain")
    result = {}
    for name in names:
        host = given.get(name) or (f"{HOSTS[name]}.{domain}" if domain else None)
        if not host or not HOST.fullmatch(host):
            raise InstallError(f"Set domain (for names such as portal.<domain>) or hostnames.{name}.")
        result[name] = host
    return result


def filter_installed(settings):
    """Whether rspamd runs in the cluster."""
    content = settings["content_filter"]
    return content["enabled"] and not content["url"]


def _content_filter(given):
    content = merge({"enabled": True, "url": None, "secret_header": None, "reject_score": 15,
                     "refuse_when_unavailable": False, "overrides": {}}, given or {})
    for key in ("enabled", "refuse_when_unavailable"):
        if not isinstance(content[key], bool):
            raise InstallError(f"content_filter.{key} is true or false, without quotes.")
    if content["url"]:
        if not re.fullmatch(r"https://[A-Za-z0-9.-]+(:443)?/?", str(content["url"])):
            raise InstallError("content_filter.url is the public HTTPS address (port 443) of an rspamd you run.")
        if not content["enabled"]:
            raise InstallError("content_filter.url needs content_filter.enabled.")
    header = content["secret_header"]
    if header is not None:
        if not content["url"]:
            raise InstallError("content_filter.secret_header is for an rspamd you run: set content_filter.url.")
        if not isinstance(header, str) or not re.fullmatch(r"[A-Za-z0-9!#$%&'*+.^_`|~-]+", header) or re.fullmatch(
                r"(?i)user|host|connection|expect|transfer-encoding|content-.*", header):
            raise InstallError("content_filter.secret_header is the name of the header your rspamd asks for, such "
                               "as Password.")
    score = content["reject_score"]
    if isinstance(score, bool) or not isinstance(score, (int, float)) or not 1 <= score <= 1000:
        raise InstallError("content_filter.reject_score is a number from 1 to 1000; 15 by default.")
    files = content["overrides"]
    if not isinstance(files, dict) or not all(
            re.fullmatch(r"[a-z0-9_.-]+\.(conf|inc|map)", name) and isinstance(text, str)
            for name, text in files.items()):
        raise InstallError("content_filter.overrides maps rspamd file names (such as spf.conf) to their text.")
    return content


def load_settings(path):
    try:
        given = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise InstallError(f"Cannot read {path}: {error}") from None
    _unknown(given, SHAPE)
    preset = given.get("preset") or "economy"
    if preset not in ("economy", "high-availability"):
        raise InstallError("preset is economy or high-availability.")
    settings = merge(json.loads((PRESETS / f"{preset}.json").read_text(encoding="utf-8")), given)
    settings["preset"] = preset
    settings["mail"] = merge({"enabled": False, "direct_delivery": False, "egress_check_url": None},
                             given.get("mail") or {})
    settings["marketplace"] = merge({"enabled": False, "hub_url": None, "entra_client_id": None,
                                     "webhook_key_header": "X-API-Key", "email_tag": "email_sent"},
                                    given.get("marketplace") or {})
    settings["webhooks"] = merge({"enabled": True}, given.get("webhooks") or {})
    settings["attachments"] = merge({"enabled": False, "accept": True}, given.get("attachments") or {})
    settings["content_filter"] = _content_filter(given.get("content_filter"))

    for key in ("subscription_id", "location", "name", "operator_ip_ranges", "acme_email", "dns_zone_id"):
        if not settings.get(key):
            raise InstallError(f"The settings need {key}; see docs/azure-install.md.")
    if not re.fullmatch(r"[a-z][a-z0-9-]{1,18}[a-z0-9]", str(settings["name"])) or "--" in settings["name"]:
        raise InstallError("name is 3 to 20 lowercase letters, digits and single hyphens.")
    if not re.fullmatch(r"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", str(settings["acme_email"])):
        raise InstallError("acme_email is the address the certificate authority may write to.")
    if not re.fullmatch(r"/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\.Network/dnsZones/"
                        r"[a-z0-9._-]+", str(settings["dns_zone_id"])):
        raise InstallError("dns_zone_id is the resource ID of a public Azure DNS zone.")
    for key in ("operator_ip_ranges", "portal_ip_ranges"):
        ranges = settings.get(key)
        if ranges and (not isinstance(ranges, list) or len(ranges) > 20 or not _public_ranges(ranges)):
            raise InstallError(f"{key} lists up to 20 public IPv4 ranges such as 203.0.113.10/32, at most /16.")
    for key, value in (("high_availability", settings["high_availability"]),
                       ("email_templates", settings.get("email_templates", False)),
                       ("mail.enabled", settings["mail"]["enabled"]),
                       ("mail.direct_delivery", settings["mail"]["direct_delivery"]),
                       ("marketplace.enabled", settings["marketplace"]["enabled"]),
                       ("webhooks.enabled", settings["webhooks"]["enabled"]),
                       ("attachments.enabled", settings["attachments"]["enabled"]),
                       ("attachments.accept", settings["attachments"]["accept"])):
        if not isinstance(value, bool):
            raise InstallError(f"{key} is true or false, without quotes.")
    mail = settings["mail"]
    if mail["direct_delivery"]:
        if not mail["enabled"]:
            raise InstallError("mail.direct_delivery needs mail.enabled.")
        if not re.fullmatch(r"https://[A-Za-z0-9._~:/?&=%-]+", str(mail["egress_check_url"])):
            raise InstallError("Direct delivery needs mail.egress_check_url, an HTTPS service that answers with the "
                               "address it sees.")
    market = settings["marketplace"]
    if market["enabled"]:
        if not re.fullmatch(r"https://[A-Za-z0-9.-]+(:443)?(/[A-Za-z0-9._~/-]*)?", str(market["hub_url"])):
            raise InstallError("Selling needs marketplace.hub_url, the public HTTPS address of the Licensing Hub.")
        if not re.fullmatch(r"[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", str(market["entra_client_id"])):
            raise InstallError("Selling needs marketplace.entra_client_id, the application ID of the app "
                               "registration customers sign in with.")
        if not re.fullmatch(r"[A-Za-z0-9-]{1,100}", str(market["webhook_key_header"])):
            raise InstallError("marketplace.webhook_key_header is a header name.")
        if not re.fullmatch(r"[A-Za-z0-9._-]{1,100}", str(market["email_tag"])):
            raise InstallError("marketplace.email_tag is the consumption tag of the hub for sent e-mail.")
    for name, service in settings["services"].items():
        low, high = service.get("min_replicas"), service.get("max_replicas")
        if not all(isinstance(v, int) and not isinstance(v, bool) for v in (low, high)) or not 1 <= low <= high <= 100:
            raise InstallError(f"services.{name} needs 1 <= min_replicas <= max_replicas <= 100.")
    database = settings["database"]
    if not database.get("max_connections") and database["sku"] not in MAX_CONNECTIONS:
        raise InstallError(f"Set database.max_connections for {database['sku']}: its default is not known here.")
    hostnames(settings)
    return settings


def terraform_variables(settings, existing_secrets, reverse_dns):
    cluster, database = settings["cluster"], settings["database"]
    variables = {
        "subscription_id": settings["subscription_id"], "location": settings["location"], "name": settings["name"],
        "operator_ip_ranges": settings["operator_ip_ranges"], "dns_zone_id": settings["dns_zone_id"],
        "kubernetes_version": cluster["kubernetes_version"], "sku_tier": cluster["sku_tier"],
        "zones": cluster["zones"], "system_pool": cluster["system_pool"], "user_pool": cluster.get("user_pool"),
        "postgres_sku": database["sku"], "postgres_storage_mb": database["storage_mb"],
        "postgres_high_availability": database["high_availability"],
        "postgres_max_connections": database.get("max_connections"),
        "mail": settings["mail"]["enabled"], "direct_delivery": settings["mail"]["direct_delivery"],
        "marketplace": settings["marketplace"]["enabled"],
        "webhooks": settings["webhooks"]["enabled"],
        "attachments": settings["attachments"]["enabled"],
        "hostnames": hostnames(settings), "dns_providers": settings.get("dns_providers") or [],
        "dns_provisioning_zone_ids": settings.get("dns_provisioning_zone_ids") or [],
        "log_daily_quota_gb": settings.get("log_daily_quota_gb"), "tags": settings.get("tags") or {},
        "existing_secrets": sorted(existing_secrets), "reverse_dns": reverse_dns,
    }
    return variables


def own_destinations(settings, outputs):
    """What of the installation the chart cannot know and no webhook may lead to: its public addresses, the name
    mail leaves from, and the API server, which lets the address of the pods in."""
    egress = hostnames(settings).get("egress")
    return [*sorted(outputs["addresses"].values()), *([egress] if egress else []), outputs["cluster"]["fqdn"]]


def chart_values(settings, outputs, registry, digests, own=()):
    mail, database, market = settings["mail"], settings["database"], settings["marketplace"]
    providers = set(settings.get("dns_providers") or [])
    if settings.get("dns_provisioning_zone_ids"):
        providers.add("azure_dns")
    services = {name: {SERVICE_KEYS[key]: value for key, value in service.items()}
                for name, service in settings["services"].items()}
    values = {
        "images": {"registry": registry,
                   **{CHART_IMAGES[key]: {"digest": digest} for key, digest in digests.items()}},
        "hostnames": {name: host for name, host in hostnames(settings).items() if name != "egress"},
        "portal": {"allowedRanges": settings.get("portal_ip_ranges") or []},
        "database": {"poolSize": database["pool_size"],
                     "maxConnections": database.get("max_connections") or MAX_CONNECTIONS[database["sku"]]},
        "mail": {"enabled": mail["enabled"], "directDelivery": mail["direct_delivery"],
                 "egressCheckUrl": mail["egress_check_url"] or ""},
        "marketplace": {"enabled": market["enabled"], "hubUrl": market["hub_url"] or "",
                        "webhookKeyHeader": market["webhook_key_header"],
                        "entraClientId": market["entra_client_id"] or "", "emailTag": market["email_tag"]},
        "webhooks": {"enabled": settings["webhooks"]["enabled"], "refusedDestinations": list(own)},
        "attachments": dict(settings["attachments"]),
        "features": {"emailTemplates": settings.get("email_templates", False),
                     "spfInclude": settings.get("spf_include") or "", "dnsProviders": sorted(providers)},
        "certificates": {"issuer": {"email": settings["acme_email"],
                                    "server": settings.get("acme_server") or LETS_ENCRYPT}},
        "highAvailability": settings["high_availability"],
        "services": services,
        "contentFilter": {"enabled": settings["content_filter"]["enabled"],
                          "url": settings["content_filter"]["url"] or "",
                          "rejectScore": settings["content_filter"]["reject_score"],
                          "refuseWhenUnavailable": settings["content_filter"]["refuse_when_unavailable"],
                          "overrides": settings["content_filter"]["overrides"]},
    }
    if header := settings["content_filter"]["secret_header"]:
        values["contentFilter"]["secretHeader"] = {"name": header, "secret": FILTER_SECRET, "key": "value"}
    if settings.get("resources"):
        values["resources"] = settings["resources"]
    return merge(outputs, values)


def placeholder_outputs(settings):
    """Stands in for the Azure values, so the chart can check the settings before anything is created."""
    zero = "00000000-0000-4000-8000-000000000000"
    names = ["portal", "api", "user", "mail"]
    return {
        "azure": {
            "tenantId": zero, "keyVaultName": "pending-vault", "keyVaultUri": "https://pending.vault.azure.net/",
            "storageAccount": "pending", "dataProtectionKeyVersion": "0" * 32, "adminName": "pending",
            "loadBalancer": {"resourceGroup": "pending", "publicIpNames": {name: "pending" for name in names}},
            "identities": {"capabilities": {name: zero for name in CAPABILITIES}, "principals": {},
                           "owner": zero, "admin": zero, "seed": zero, "content": zero, "keyring": zero, "dns": zero,
                           "secrets": {name: zero for name in (*names, "dispatch", "delivery", "webhooks")}},
        },
        "database": {"host": "pending.postgres.database.azure.com"},
        "certificates": {"issuer": {"acmeClientId": zero, "dnsZone": {
            "subscriptionId": zero, "resourceGroup": "pending", "name": "pending.example"}}},
    }


def database_changes(old, new):
    """Whether the database jobs of this release may change what the running applications rely on."""
    def relevant(values):
        images = values.get("images") or {}
        return ([(images.get(name) or {}).get("digest") for name in ("application", "mailhost", "database")],
                (values.get("features") or {}).get("emailTemplates"), (values.get("mail") or {}).get("enabled"),
                (values.get("mail") or {}).get("directDelivery"))
    return relevant(old) != relevant(new)


class Installer:
    def __init__(self, settings, run=execute, password=ask_password, confirm=ask_confirmation, sleep=time.sleep,
                 probe=reachable, stage=stage_contexts, local_build=False, assume_yes=False, which=shutil.which,
                 resolve=resolve_ipv4, remove_mail=False, key=ask_key, remove_attachments=False):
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
        self.remove_mail = remove_mail
        self.remove_attachments = remove_attachments
        self.key = key

    # Commands ------------------------------------------------------------------------------------------------

    def terraform(self, *args, capture=False):
        return self.run(["terraform", f"-chdir={TERRAFORM}", *args], capture=capture)

    def outputs(self):
        if not self.state.is_file():
            return {}
        raw = self.terraform("output", "-json", f"-state={self.state}", capture=True)
        return {name: item["value"] for name, item in json.loads(raw or "{}").items()}

    def apply(self, existing_secrets, reverse_dns):
        with tempfile.TemporaryDirectory() as directory:
            variables = Path(directory) / "installation.tfvars.json"
            variables.write_text(json.dumps(terraform_variables(self.settings, existing_secrets, reverse_dns)),
                                 encoding="utf-8")
            for attempt in (1, 2):
                try:
                    self.terraform("apply", "-input=false", "-auto-approve", f"-state={self.state}",
                                   f"-var-file={variables}")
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

    def kubectl(self, *args, capture=True):
        return self.run(["kubectl", "--kubeconfig", str(self.kubeconfig), *args], capture=capture)

    def helm(self, *args, capture=True):
        return self.run(["helm", *args, "--kubeconfig", str(self.kubeconfig)], capture=capture)

    def with_values(self, values, action):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "values.json"
            path.write_text(json.dumps(values), encoding="utf-8")
            return action(path)

    # Checks --------------------------------------------------------------------------------------------------

    def require_tools(self):
        needed = ["git", "az", "terraform", "kubectl", "kubelogin", "helm", *(["docker"] if self.local_build else [])]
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

    def require_committed_sources(self):
        # Terraform and the chart read deploy/ from disk; the images are built from the commit.
        changes = self.run(["git", "-C", str(ROOT), "status", "--porcelain", "--untracked-files=no"])
        if changes:
            raise InstallError(f"Commit or stash the changes of the checkout first:\n{changes}")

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
        name = self.settings["name"]
        for group in (f"{name}-rg", f"{name}-addresses-rg", f"{name}-aks-nodes-rg"):
            if self.run(["az", "group", "exists", "--name", group]) == "true":
                raise InstallError(
                    f"The resource group {group} exists but {self.state} does not. Restore that state file (an "
                    "installation cannot be updated without it), choose another name, or delete the group if it "
                    "holds nothing you need.")

    def check_database_offer(self):
        """New subscriptions are often refused PostgreSQL in some regions."""
        location, sku = self.settings["location"], self.settings["database"]["sku"]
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
            raise InstallError(f"PostgreSQL {sku} is not offered in {location}; set database.sku or location.")
        if "17" not in versions:
            raise InstallError(f"PostgreSQL 17 is not offered in {location}; choose another location.")

    def check_chart(self):
        """The chart refuses settings that cannot work, such as more connections than the database offers."""
        values = chart_values(self.settings, placeholder_outputs(self.settings), "pending.azurecr.io",
                              {key: "sha256:" + "0" * 64 for key in IMAGES})
        try:
            self.with_values(values, lambda path: self.run(
                ["helm", "template", RELEASE, str(CHART), "--namespace", NAMESPACE, "--values", str(path)]))
        except CommandError as error:
            raise InstallError(f"These settings cannot be installed. {error.detail}") from None

    # Secrets and images --------------------------------------------------------------------------------------

    def secret_exists(self, vault_id, name):
        """Read through the management API, which never returns the value."""
        url = f"https://management.azure.com{vault_id}/secrets/{name}{SECRET_API}"
        try:
            self.run(["az", "rest", "--method", "get", "--url", url])
            return True
        except CommandError as error:
            if "NotFound" in error.detail or "Not Found" in error.detail:
                return False
            raise

    def existing_secrets(self, vault_id):
        names = (*SECRETS, CONTENT_SECRET, PASSWORD_SECRET, *MARKETPLACE_SECRETS)
        return [name for name in names if self.secret_exists(vault_id, name)]

    def ensure_initial_password(self, vault_id):
        if self.secret_exists(vault_id, PASSWORD_SECRET):
            return
        value = self.password()
        if not 20 <= len(value) <= 128 or not value.strip():
            raise InstallError("The initial password needs 20 to 128 characters.")
        self.write_secret(vault_id, PASSWORD_SECRET, value)

    def ensure_filter_secret(self):
        """The value of the header an rspamd elsewhere asks for, kept in a secret of the cluster. Asked when there
        is none yet; the environment variable replaces it. Returns whether it was written."""
        if not self.settings["content_filter"]["secret_header"]:
            return False
        if not os.environ.get(FILTER_SECRET_QUESTION[0]) and self.kubectl(
                "-n", NAMESPACE, "get", "secret", FILTER_SECRET, "--ignore-not-found", "--output", "name"):
            return False
        value = self.key(FILTER_SECRET)
        if not 1 <= len(value) <= 512 or value != value.strip() or not all(" " <= c <= "~" for c in value):
            raise InstallError(f"{FILTER_SECRET} needs 1 to 512 printable ASCII characters, without spaces around.")
        document = {"apiVersion": "v1", "kind": "Secret", "type": "Opaque",
                    "metadata": {"name": FILTER_SECRET, "namespace": NAMESPACE}, "stringData": {"value": value}}
        # Server side, so that the object keeps no second copy of the value.
        self.with_values(document, lambda path: self.kubectl("apply", "--server-side", "-n", NAMESPACE, "-f",
                                                             str(path)))
        return True

    def ensure_marketplace_keys(self, vault_id):
        if not self.settings["marketplace"]["enabled"]:
            return
        for name, (_, minimum, _) in MARKETPLACE_SECRETS.items():
            if self.secret_exists(vault_id, name):
                continue
            value = self.key(name)
            if not minimum <= len(value) <= 512 or not all("!" <= character <= "~" for character in value):
                raise InstallError(f"{name} needs {minimum} to 512 characters without spaces.")
            self.write_secret(vault_id, name, value)

    def write_secret(self, vault_id, name, value):
        url = f"https://management.azure.com{vault_id}/secrets/{name}{SECRET_API}"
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
                if key in MAIL_IMAGES and not self.settings["mail"]["enabled"] and not (
                        key == "clamav" and self.settings["attachments"]["enabled"]):
                    continue
                if key == "rspamd" and not filter_installed(self.settings):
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

    # Cluster -------------------------------------------------------------------------------------------------

    def connect(self, cluster):
        """A kubeconfig of this installation only; it holds no credential, kubelogin uses the Azure CLI sign-in."""
        self.run(["az", "aks", "get-credentials", "--resource-group", cluster["resource_group"], "--name",
                  cluster["name"], "--file", str(self.kubeconfig), "--overwrite-existing", "--output", "none"])
        self.run(["kubelogin", "convert-kubeconfig", "--login", "azurecli", "--kubeconfig", str(self.kubeconfig)])
        for attempt in range(40):
            try:
                self.kubectl("get", "namespace", "default")
                return
            except CommandError as error:
                if attempt == 39:
                    raise InstallError(f"The cluster does not accept this account yet. {error.detail} Run the "
                                       "installer again from an address in operator_ip_ranges.") from None
                self.sleep(15)

    def release_mail_addresses(self, cluster):
        """The load balancer holds the addresses of the mail services; Terraform cannot delete them until then."""
        print("Closing the public ports of mail...")
        self.connect(cluster)
        self.kubectl("-n", NAMESPACE, "delete", "service", "user", "mx", "imap", "submission", "--ignore-not-found",
                     "--wait=true", "--timeout=10m")

    def prepare_namespace(self):
        document = {"apiVersion": "v1", "kind": "Namespace", "metadata": {"name": NAMESPACE, "labels": {
            # The cluster itself refuses pods that would run as root or with privileges.
            "pod-security.kubernetes.io/enforce": "restricted"}}}
        self.with_values(document, lambda path: self.kubectl("apply", "-f", str(path)))

    def install_cert_manager(self):
        values = {"crds": {"enabled": True}, "podLabels": {"azure.workload.identity/use": "true"},
                  "image": {"digest": CERT_MANAGER_DIGESTS["controller"]},
                  **{name: {"image": {"digest": CERT_MANAGER_DIGESTS[name]}}
                     for name in ("webhook", "cainjector", "acmesolver", "startupapicheck")}}
        print("Installing cert-manager...")
        self.with_values(values, lambda path: self.helm(
            "upgrade", "--install", "cert-manager", CERT_MANAGER_CHART, "--version", CERT_MANAGER_VERSION,
            "--namespace", "cert-manager", "--create-namespace", "--values", str(path), "--wait", "--timeout", "10m"))

    def install_keda(self):
        values = {"image": {name: {"tag": f"{KEDA_VERSION}@{digest}"} for name, digest in KEDA_DIGESTS.items()}}
        print("Installing KEDA...")
        self.with_values(values, lambda path: self.helm(
            "upgrade", "--install", "keda", KEDA_CHART, "--repo", KEDA_REPOSITORY, "--version", KEDA_VERSION,
            "--namespace", "keda", "--create-namespace", "--values", str(path), "--wait", "--timeout", "10m"))

    def run_seed_job(self, values):
        """Creates the missing keys before the releases that need their grants."""
        manifest = self.with_values(values, lambda path: self.run(
            ["helm", "template", RELEASE, str(CHART), "--namespace", NAMESPACE, "--values", str(path),
             "--show-only", "templates/jobs.yaml", "--set", "jobs.only=seed"]))
        print("Creating the runtime secrets...")
        self.kubectl("-n", NAMESPACE, "delete", "job", "seed", "--ignore-not-found", "--wait=true")
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "seed.yaml"
            path.write_text(manifest, encoding="utf-8")
            self.kubectl("-n", NAMESPACE, "apply", "-f", str(path))
        try:
            self.kubectl("-n", NAMESPACE, "wait", "--for=condition=complete", "job/seed", "--timeout=20m")
        except CommandError:
            raise InstallError(
                "The seed job did not finish; the applications were not changed. Read its log with "
                f"kubectl --kubeconfig {self.kubeconfig} -n {NAMESPACE} logs job/seed, then run the installer "
                "again.") from None

    def history(self):
        try:
            return json.loads(self.helm("history", RELEASE, "--namespace", NAMESPACE, "--output", "json"))
        except CommandError as error:
            if "not found" in error.detail.lower():
                return []
            raise

    def release_values(self):
        """The values of the last release, or None before the first successful one."""
        history = self.history()
        if history and history[-1].get("status", "").startswith("pending-"):
            self.clear_unfinished(history)
            history = self.history()
        # Helm may mark an earlier failed attempt superseded: only a deployed revision is a working release.
        if not any(item.get("status") == "deployed" for item in history):
            return None
        return json.loads(self.helm("get", "values", RELEASE, "--namespace", NAMESPACE, "--output", "json"))

    def clear_unfinished(self, history):
        """Helm keeps a release locked when the process that was changing it was stopped."""
        finished = [item["revision"] for item in history if item.get("status") == "deployed"]
        print("An earlier run was interrupted while releasing; clearing its unfinished release...")
        if finished:
            self.helm("rollback", RELEASE, str(finished[-1]), "--namespace", NAMESPACE)
        else:
            self.helm("uninstall", RELEASE, "--namespace", NAMESPACE, "--wait")

    def upgrade(self, values):
        try:
            self.with_values(values, lambda path: self.helm(
                "upgrade", "--install", RELEASE, str(CHART), "--namespace", NAMESPACE, "--values", str(path),
                "--wait", "--timeout", "30m"))
        except CommandError as error:
            raise InstallError(
                f"The release did not become ready. {error.detail} Look at the pods and job logs with "
                f"kubectl --kubeconfig {self.kubeconfig} -n {NAMESPACE} get pods, then run the installer again.") \
                from None

    def deploy(self, values):
        current = self.release_values()
        if current is None:
            portal = values["services"]["portal"]
            if portal["autoscaling"] or portal["minReplicas"] > 1:
                print("Starting the applications with one portal replica, which creates the shared key ring...")
                self.upgrade(merge(values, {"services": {"portal": {
                    "autoscaling": False, "minReplicas": 1, "maxReplicas": 1}}}))
        elif database_changes(current, values):
            print("Stopping the applications while the database is updated; senders retry their mail...")
            self.upgrade(merge(values, {"maintenance": True, "jobs": {"enabled": False}}))
            self.kubectl("-n", NAMESPACE, "wait", "--for=delete", "pod", "--selector", "rystem/database=true",
                         "--timeout=10m")
        print("Releasing...")
        self.upgrade(values)
        return current is not None

    # Names ---------------------------------------------------------------------------------------------------

    def publish_records(self, outputs):
        """Records Terraform could not create: names outside the DNS zone, and their certificate challenges."""
        zone = self.settings["dns_zone_id"].rsplit("/", 1)[1]
        addresses = outputs["addresses"]
        address = {"portal": "portal", "api": "api", "user": "user", "mx": "mail", "imap": "mail",
                   "submission": "mail", "egress": "egress"}
        lines = []
        for name, host in hostnames(self.settings).items():
            if host.endswith(f".{zone}"):
                continue
            record = f"  {host}  A  {addresses[address[name]]}"
            if record not in lines:
                lines.append(record)
            if name != "egress":
                challenge = f"  _acme-challenge.{host}  CNAME  {host.replace('.', '-')}.{zone}"
                if challenge not in lines:
                    lines.append(challenge)
        if not lines:
            return True
        print("\nCreate these DNS records where the names are hosted:\n" + "\n".join(lines) + "\n"
              "CAA records, if any, must allow letsencrypt.org.")
        if self.assume_yes or self.confirm("Are these records published?"):
            return True
        print("The applications are not released yet. Publish the records and run the installer again.")
        return False

    def summary(self, outputs, hosts):
        addresses = outputs["addresses"]
        ranges = self.settings.get("portal_ip_ranges")
        print(f"\nPortal ({'only from ' + ', '.join(ranges) if ranges else 'public'}): https://{hosts['portal']}\n"
              f"Public API: https://{hosts['api']}\n"
              "Sign in as 'admin' with the initial password, change it and enroll the second factor.\n"
              f"Outbound connections of the cluster come from {addresses['egress']}.\n"
              f"Keep {self.state.name} private and backed up: it describes the installation.")
        market = self.settings["marketplace"]
        if market["enabled"]:
            print(f"\nMarketplace: register in the Licensing Hub the webhook https://{hosts['api']}/api/marketplace/webhook "
                  f"(key header {market['webhook_key_header']}, the key and signing secret you gave here), and in the "
                  f"app registration the redirect URI https://{hosts['portal']}/api/admin/auth/entra/callback. "
                  "See docs/marketplace.md.")
        if not self.settings["mail"]["enabled"]:
            if self.settings["attachments"]["enabled"]:
                print("\nBack up the content encryption key of the key vault: without it stored attachments cannot "
                      "be read.")
            return
        print(f"\nMail server {hosts['mx']} ({addresses['mail']}), IMAP {hosts['imap']}:993, "
              f"SMTP {hosts['submission']}:465 or 587. Page of mail users: https://{hosts['user']}\n"
              "Add your receiving domains in the portal; it shows the MX and other records of each.\n"
              "Back up the content encryption key of the key vault: without it stored mail cannot be read.")
        if self.settings["mail"]["direct_delivery"]:
            print(f"Direct delivery: in 'Platform delivery' add a sending address with public address "
                  f"{addresses['egress']}, local address 0.0.0.0 and EHLO name {hosts['egress']}, and publish\n"
                  f"  v=spf1 ip4:{addresses['egress']} -all\nunder the SPF record name you enter there.\n"
                  "Azure allows outbound port 25 only for some subscription types, and behind a NAT gateway this "
                  "is not confirmed by Microsoft; see docs/azure-install.md.")

    # Installation --------------------------------------------------------------------------------------------

    def install(self):
        self.settings = load_settings(self.settings_file)
        name, location = self.settings["name"], self.settings["location"]
        self.state = self.settings_file.parent / f"{name}.tfstate"
        self.kubeconfig = self.settings_file.parent / f"{name}.kubeconfig"
        self.require_tools()
        self.require_committed_sources()
        # Everything that only reads comes before the question and before any change.
        self.sign_in()
        self.check_permissions()
        self.check_resource_groups()
        self.check_chart()
        if not self.assume_yes and not self.confirm(
                f"This creates or updates billable resources for '{name}' in {location} "
                f"(subscription {self.settings['subscription_id']}); see docs/azure-install.md."):
            raise InstallError("Nothing was changed.")
        print("Registering resource providers...")
        for namespace in PROVIDERS:
            self.run(["az", "provider", "register", "--namespace", namespace, "--wait"])
        self.check_database_offer()
        self.terraform("init", "-input=false")
        previous = self.outputs()
        deployment = previous.get("deployment") or {}
        mail = self.settings["mail"]
        if deployment.get("mail") and not mail["enabled"] and not self.remove_mail:
            raise InstallError(
                "This installation runs mail and the settings switch it off. Put mail back, or pass --remove-mail to "
                "remove the mail hosts and their public address. Remove the MX records first; stored mail and its "
                "key stay.")
        if deployment.get("attachments") and not self.settings["attachments"]["enabled"] and not self.remove_attachments:
            raise InstallError(
                "This installation takes attachments and the settings switch them off. Set attachments.accept to "
                "false instead: no new file is taken, queued messages leave and stored files are removed. Once no "
                "message with files is waiting, pass --remove-attachments; the content and its key stay.")
        reverse_dns = bool(deployment.get("reverse_dns")) and mail["direct_delivery"]
        existing = self.existing_secrets(previous["vault_id"]) if previous.get("vault_id") else []
        if deployment.get("mail") and not mail["enabled"]:
            self.release_mail_addresses(previous["cluster"])

        print("Creating the network, cluster, database, vault, storage and registry...")
        outputs = self.apply(existing, reverse_dns)
        self.ensure_initial_password(outputs["vault_id"])
        self.ensure_marketplace_keys(outputs["vault_id"])
        digests = self.build_images(outputs["registry"])
        self.connect(outputs["cluster"])
        self.prepare_namespace()
        self.install_cert_manager()
        self.install_keda()
        values = chart_values(self.settings, outputs["helm_values"], outputs["registry"]["login_server"], digests,
                              own_destinations(self.settings, outputs))
        self.run_seed_job(values)
        existing = self.existing_secrets(outputs["vault_id"])
        missing = sorted(set(SECRETS) - set(existing))
        if missing:
            raise InstallError(f"The seed job did not create the secrets {', '.join(missing)}.")
        outputs = self.apply(existing, reverse_dns)

        if not self.publish_records(outputs):
            return
        renewed = self.ensure_filter_secret()
        if self.deploy(values) and renewed:
            print("Restarting the pods that send the new secret...")
            self.kubectl("-n", NAMESPACE, "rollout", "restart", "deployment/portal", "deployment/api",
                         *(["deployment/submission"] if mail["enabled"] else []))

        hosts = hostnames(self.settings)
        if mail["direct_delivery"] and not reverse_dns:
            # Azure accepts a reverse name only once it resolves to the address.
            if outputs["addresses"]["egress"] in self.resolve(hosts["egress"]):
                print(f"Setting the reverse DNS of {outputs['addresses']['egress']} to {hosts['egress']}...")
                try:
                    self.apply(existing, True)
                except InstallError:
                    print("Reverse DNS is not set yet; Azure may not see the record. Run the installer again later.")
            else:
                print(f"Reverse DNS is set on a later run, once {hosts['egress']} resolves to the address.")

        document = f"https://{hosts['api']}/api/email/openapi.json"
        for _ in range(30):
            if self.probe(document):
                print("The public API answers.")
                break
            self.sleep(20)
        else:
            print(f"The public API does not answer yet at {document}; DNS records and certificates can take a while.")
        self.summary(outputs, hosts)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("settings", type=Path, help="JSON file with the settings of the installation")
    parser.add_argument("--yes", action="store_true", help="do not ask before creating or updating resources")
    parser.add_argument("--local-build", action="store_true",
                        help="build with the local Docker instead of the registry build service")
    parser.add_argument("--remove-mail", action="store_true",
                        help="remove the mail hosts of this installation (with mail switched off in the settings)")
    parser.add_argument("--remove-attachments", action="store_true",
                        help="remove the scanner and storage access for attachments (with them switched off in the settings)")
    args = parser.parse_args(argv)
    try:
        Installer(args.settings, local_build=args.local_build, assume_yes=args.yes,
                  remove_mail=args.remove_mail, remove_attachments=args.remove_attachments).install()
    except InstallError as error:
        print(error, file=sys.stderr)
        return 1
    except (EOFError, KeyboardInterrupt):
        print("Interrupted; run the installer again to continue.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
