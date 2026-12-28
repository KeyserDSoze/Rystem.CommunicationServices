"""Offline tests of the one-command installer of the AKS installation; Azure, Terraform, Helm and the cluster
are simulated. The values it generates are also rendered with the real chart when Helm is installed."""
import contextlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import unittest.mock

import install

ROOT = Path(__file__).resolve().parents[2]
HELM = os.environ.get("HELM") or shutil.which("helm")
SUBSCRIPTION = "11111111-1111-4111-8111-111111111111"
VAULT_ID = f"/subscriptions/{SUBSCRIPTION}/resourceGroups/mail-rg/providers/Microsoft.KeyVault/vaults/mail-kv"
ZONE = f"/subscriptions/{SUBSCRIPTION}/resourceGroups/dns-rg/providers/Microsoft.Network/dnsZones/example.com"
PASSWORD = "correct-horse-battery-staple-unique"
OWNER = [{"actions": ["*"], "notActions": []}]
CONTRIBUTOR = {"actions": ["*"], "notActions": ["Microsoft.Authorization/*/Delete", "Microsoft.Authorization/*/Write",
                                                 "Microsoft.Authorization/elevateAccess/Action"]}
BASE_IMAGES = {"application", "portal_edge", "api_edge", "resolver", "database", "seed", "rspamd"}
MARKETPLACE = {"enabled": True, "hub_url": "https://hub.example.net",
               "entra_client_id": "aaaaaaaa-0000-4000-8000-000000000009"}
KEYS = {"marketplace-hub-api-key": "agic_live_" + "h" * 30, "marketplace-webhook-key": "w" * 40,
        "marketplace-signing-secret": "s" * 44, "marketplace-entra-client-secret": "c~" * 18}


def guid(number):
    return f"aaaaaaaa-0000-4000-8000-{number:012d}"


def capability(sku="Standard_B2s", restricted="Disabled", reason=None):
    return [{"reason": reason, "supportedFeatures": [{"name": "OfferRestricted", "status": restricted}],
             "supportedServerEditions": [] if restricted == "Enabled" else [
                 {"name": "Burstable", "supportedServerSkus": [{"name": sku}]},
                 {"name": "GeneralPurpose", "supportedServerSkus": [{"name": "Standard_D2ds_v5"}]}],
             "supportedServerVersions": [] if restricted == "Enabled" else [{"name": "17"}]}]


def helm_outputs(mail=False, direct=False):
    addresses = ["portal", "api", *(["user", "mail"] if mail else [])]
    return {
        "azure": {
            "tenantId": guid(1), "keyVaultName": "mail-kv", "keyVaultUri": "https://mail-kv.vault.azure.net/",
            "storageAccount": "mailstorage", "dataProtectionContainer": "dataprotection",
            "contentContainer": "mail-content", "dataProtectionKeyVersion": "c" * 32, "adminName": "mail-admin",
            "loadBalancer": {"resourceGroup": "mail-addresses-rg",
                             "publicIpNames": {name: f"mail-{name}" for name in addresses}},
            "identities": {
                "capabilities": {name: guid(100 + index) for index, name in enumerate(install.CAPABILITIES)},
                "principals": {role: guid(200 + index) for index, role in enumerate(
                    ["rystem_owner", *install.CAPABILITIES.values()])},
                "owner": guid(2), "admin": guid(3), "seed": guid(4), "keyring": guid(6),
                "content": guid(5) if mail else "", "dns": "",
                "secrets": {name: guid(20 + index) for index, name in enumerate(
                    ["portal", "api", "dispatch", "webhooks", *(["user", "mail"] if mail else []),
                     *(["delivery"] if direct else [])])},
            },
        },
        "database": {"host": "mail-pg.postgres.database.azure.com"},
        "network": {"databaseCidr": "10.60.4.0/24", "endpointsCidr": "10.60.5.0/24"},
        "certificates": {"issuer": {"acmeClientId": guid(8), "dnsZone": {
            "subscriptionId": SUBSCRIPTION, "resourceGroup": "dns-rg", "name": "example.com"}}},
    }


class Cloud:
    """Records every command and keeps just enough state to answer like Azure, Terraform and the cluster."""

    def __init__(self):
        self.calls = []
        self.exposed = False
        self.events = []
        self.secrets = set()
        self.images = {}
        self.applies = []
        self.deployment = None
        self.releases = []
        self.revisions = []
        self.password_bodies = []
        self.body_files = []
        self.changes = ""
        self.permissions = OWNER
        self.groups = set()
        self.postgres = capability()
        self.template_error = None
        self.apply_errors = []
        self.job_failure = False
        self.mail = False
        self.direct = False
        self.attachments = False
        self.cluster_secrets = {}
        self.secret_writes = 0

    def __call__(self, args, cwd=None, capture=True):
        self.calls.append(list(args))
        line = " ".join(args)
        if args[0] == "git":
            return "abc123abc123" if "rev-parse" in args else self.changes
        if args[0] == "terraform":
            return self.terraform(args)
        if args[0] == "helm":
            return self.helm(args)
        if args[0] == "kubectl":
            return self.kubectl(args)
        if args[0] == "kubelogin":
            return ""
        if line.startswith("az account show"):
            return SUBSCRIPTION
        if line.startswith("az rest") and "Microsoft.Authorization/permissions" in line:
            return json.dumps({"value": self.permissions})
        if line.startswith("az rest"):
            return self.rest(args)
        if line.startswith("az group exists"):
            return "true" if args[args.index("--name") + 1] in self.groups else "false"
        if line.startswith("az postgres flexible-server list-skus"):
            return json.dumps(self.postgres)
        if line.startswith("az acr repository show"):
            image = args[args.index("--image") + 1]
            if image not in self.images:
                raise install.CommandError("az", "manifest unknown: not found")
            return self.images[image]
        if line.startswith("az acr build"):
            self.push(args[args.index("--image") + 1])
            return ""
        if line.startswith("docker push"):
            self.push(args[-1].split("/", 1)[1])
        return ""

    def push(self, reference):
        self.images[reference] = "sha256:" + f"{len(self.images) + 1:064x}"

    def terraform(self, args):
        if "version" in args:
            return json.dumps({"terraform_version": "1.12.2"})
        if "output" in args:
            outputs = {
                "cluster": {"name": "mail-aks", "resource_group": "mail-rg",
                            "fqdn": "mail-aks-1a2b.hcp.westeurope.azmk8s.io"},
                "registry": {"name": "mailacr", "login_server": "mailacr.azurecr.io"},
                "vault_id": VAULT_ID,
                "addresses": {"portal": "203.0.113.1", "api": "203.0.113.2", "egress": "203.0.113.9",
                              **({"user": "203.0.113.3", "mail": "203.0.113.4"} if self.mail else {})},
                "helm_values": helm_outputs(self.mail, self.direct),
                "deployment": self.deployment,
            }
            return json.dumps({name: {"value": value} for name, value in outputs.items()})
        if "apply" in args:
            if self.apply_errors and self.apply_errors.pop(0):
                raise install.CommandError("terraform", "")
            variables = json.loads(Path(next(a for a in args if a.startswith("-var-file=")).split("=", 1)[1])
                                   .read_text(encoding="utf-8"))
            # Azure refuses to delete a public address the load balancer still holds.
            if self.exposed and not variables.get("mail"):
                raise install.CommandError("terraform", "PublicIPAddressCannotBeDeleted")
            self.applies.append(variables)
            self.events.append("apply")
            self.mail, self.direct = variables.get("mail", False), variables.get("direct_delivery", False)
            self.attachments = variables.get("attachments", False)
            self.deployment = {"mail": self.mail, "direct_delivery": self.direct, "attachments": self.attachments,
                               "reverse_dns": variables.get("reverse_dns", False)}
            state = next(a for a in args if a.startswith("-state=")).split("=", 1)[1]
            Path(state).write_text("{}", encoding="utf-8")
        return ""

    def helm(self, args):
        if args[1] == "template" and "--show-only" not in args:
            self.events.append("check")
            if self.template_error:
                raise install.CommandError("helm", self.template_error)
            return ""
        if args[1] == "template":
            return "kind: Job"
        if args[1] == "history":
            if not self.revisions:
                raise install.CommandError("helm", "Error: release: not found")
            return json.dumps([{"revision": index + 1, "status": status}
                               for index, status in enumerate(self.revisions)])
        if args[1] == "uninstall":
            self.revisions = []
            self.events.append("uninstall")
        if args[1] == "rollback":
            self.revisions.append("deployed")
            self.events.append(f"rollback {args[3]}")
        if args[1:3] == ["get", "values"]:
            return json.dumps(self.releases[-1])
        if args[1] == "upgrade":
            chart = next(item for item in args[3:] if not item.startswith("-"))
            values = json.loads(Path(args[args.index("--values") + 1]).read_text(encoding="utf-8"))
            if "cert-manager" in chart:
                self.events.append("cert-manager")
                self.cert_manager = values
                return ""
            if "keda" in chart:
                self.events.append("keda")
                self.keda = values
                return ""
            self.releases.append(values)
            self.exposed = bool((values.get("mail") or {}).get("enabled"))
            self.revisions.append("deployed")
            self.events.append("maintenance" if values.get("maintenance") else "release")
        return ""

    def kubectl(self, args):
        if "delete" in args and "service" in args:
            self.events.append("release addresses")
            self.exposed = False
        if "get" in args and "secret" in args:
            name = args[args.index("secret") + 1]
            return f"secret/{name}" if name in self.cluster_secrets else ""
        if "rollout" in args:
            self.events.append("restart " + " ".join(a for a in args if a.startswith("deployment/")))
        if "apply" in args:
            text = Path(args[args.index("-f") + 1]).read_text(encoding="utf-8")
            if '"Secret"' in text:
                document = json.loads(text)
                self.cluster_secrets[document["metadata"]["name"]] = document["stringData"]["value"]
                self.secret_writes += 1
                self.events.append("secret")
            if "kind: Job" in text:
                self.events.append("seed")
                self.secrets.update(install.SECRETS)
                if self.mail or self.attachments:
                    self.secrets.add(install.CONTENT_SECRET)
        if "wait" in args and "job/seed" in args and self.job_failure:
            raise install.CommandError("kubectl", "timed out waiting for the condition")
        return ""

    def rest(self, args):
        url = args[args.index("--url") + 1]
        name = url.split("/secrets/")[1].split("?")[0]
        if args[args.index("--method") + 1] == "put":
            path = Path(args[args.index("--body") + 1][1:])
            self.body_files.append(path)
            self.password_bodies.append(json.loads(path.read_text(encoding="utf-8")))
            self.secrets.add(name)
            return ""
        if name not in self.secrets:
            raise install.CommandError("az", "Not Found({\"error\":{\"code\":\"SecretNotFound\"}})")
        return "{}"


def stage_nothing(commit, directory):
    contexts = {}
    for key in install.IMAGES:
        contexts[key] = Path(directory) / key
        contexts[key].mkdir()
    return contexts


class Installation(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)
        self.settings = self.folder / "mail.json"
        self.cloud = Cloud()
        self.write_settings()

    def write_settings(self, **extra):
        self.settings.write_text(json.dumps({
            "subscription_id": SUBSCRIPTION, "location": "westeurope", "name": "mail",
            "operator_ip_ranges": ["203.0.113.10/32"], "domain": "example.com", "dns_zone_id": ZONE,
            "acme_email": "operations@example.com", **extra}), encoding="utf-8")

    def installer(self, **options):
        self.asked = []
        addresses = options.pop("addresses", {})

        def password():
            self.asked.append("password")
            return PASSWORD

        answer = options.pop("answer", True)

        def key(name):
            self.asked.append(name)
            return KEYS[name]

        def confirm(text):
            self.asked.append(text)
            return answer
        return install.Installer(
            self.settings, run=self.cloud, password=options.pop("password", password),
            confirm=options.pop("confirm", confirm), sleep=lambda seconds: None, probe=lambda url: True,
            key=options.pop("key", key),
            stage=stage_nothing, resolve=lambda name: addresses.get(name, set()),
            which=options.pop("which", lambda name: f"/usr/bin/{name}"), **options)

    def install(self, **options):
        output = io.StringIO()
        installer = self.installer(**options)
        with contextlib.redirect_stdout(output):
            installer.install()
        return output.getvalue()

    def commands(self, *prefix):
        return [call for call in self.cloud.calls if call[:len(prefix)] == list(prefix)]


class Settings(Installation):
    def test_the_economy_preset_is_the_default_and_every_field_can_be_overridden(self):
        settings = install.load_settings(self.settings)
        self.assertEqual({"vm_size": "Standard_D4as_v5", "min_count": 1, "max_count": 2},
                         settings["cluster"]["system_pool"])
        self.assertEqual("B_Standard_B2s", settings["database"]["sku"])
        self.assertEqual({"autoscaling": True, "min_replicas": 1, "max_replicas": 3}, settings["services"]["api"])
        self.write_settings(services={"api": {"max_replicas": 4}}, cluster={"system_pool": {"max_count": 3}})
        settings = install.load_settings(self.settings)
        self.assertEqual({"autoscaling": True, "min_replicas": 1, "max_replicas": 4}, settings["services"]["api"])
        self.assertEqual({"vm_size": "Standard_D4as_v5", "min_count": 1, "max_count": 3},
                         settings["cluster"]["system_pool"])

    def test_the_high_availability_preset_keeps_two_of_everything_across_zones(self):
        self.write_settings(preset="high-availability")
        settings = install.load_settings(self.settings)
        self.assertEqual("Standard", settings["cluster"]["sku_tier"])
        self.assertEqual(["1", "2", "3"], settings["cluster"]["zones"])
        self.assertTrue(settings["database"]["high_availability"])
        self.assertTrue(settings["high_availability"])
        for name, service in settings["services"].items():
            self.assertGreaterEqual(service["min_replicas"], 2, name)

    def test_unknown_or_missing_settings_are_refused(self):
        for extra, expected in (({"mail_server": {}}, "mail_server"), ({"preset": "large"}, "preset"),
                                ({"services": {"api": {"replicas": 2}}}, "replicas"),
                                ({"services": {"smtp": {}}}, "smtp"),
                                ({"cluster": {"system_pool": {"size": "x"}}}, "size"),
                                ({"mail": {"enabled": True, "direct_delivery": True}}, "egress_check_url"),
                                ({"mail": {"direct_delivery": True}}, "mail.enabled"),
                                ({"mail": {"enabled": "yes"}}, "enabled"),
                                ({"email_templates": "false"}, "email_templates"),
                                ({"acme_email": ""}, "acme_email"), ({"dns_zone_id": "zone"}, "dns_zone_id"),
                                ({"portal_ip_ranges": ["10.0.0.0/8"]}, "portal_ip_ranges"),
                                ({"domain": None}, "domain"),
                                ({"database": {"sku": "B_Standard_B8ms"}}, "max_connections")):
            with self.subTest(extra=extra):
                self.write_settings(**extra)
                with self.assertRaisesRegex(install.InstallError, expected):
                    install.load_settings(self.settings)

    def test_host_names_come_from_the_domain_and_can_be_chosen(self):
        self.write_settings(mail={"enabled": True}, hostnames={"api": "send.example.org"})
        hosts = install.hostnames(install.load_settings(self.settings))
        self.assertEqual({"portal": "portal.example.com", "api": "send.example.org", "user": "user.example.com",
                          "mx": "mx.example.com", "imap": "imap.example.com", "submission": "smtp.example.com"}, hosts)

    def test_the_chart_values_follow_the_settings(self):
        self.write_settings(mail={"enabled": True}, portal_ip_ranges=["198.51.100.7/32"], email_templates=True,
                            services={"imap": {"max_replicas": 5, "connections_target": 200}})
        settings = install.load_settings(self.settings)
        digests = {key: "sha256:" + "a" * 64 for key in install.IMAGES}
        values = install.chart_values(settings, helm_outputs(mail=True), "mailacr.azurecr.io", digests)
        self.assertEqual(["198.51.100.7/32"], values["portal"]["allowedRanges"])
        self.assertEqual({"autoscaling": True, "minReplicas": 1, "maxReplicas": 5, "connectionsTarget": 200},
                         values["services"]["imap"])
        self.assertEqual({"enabled": True, "directDelivery": False, "egressCheckUrl": ""}, values["mail"])
        self.assertTrue(values["features"]["emailTemplates"])
        self.assertEqual(429, values["database"]["maxConnections"])
        self.assertEqual("sha256:" + "a" * 64, values["images"]["portalEdge"]["digest"])
        self.assertEqual("operations@example.com", values["certificates"]["issuer"]["email"])


class ContentFilterSettings(Installation):
    """Judging outgoing mail for spam and abuse (specification 015): on unless the settings say otherwise."""

    def chart(self, **extra):
        self.write_settings(**extra)
        settings = install.load_settings(self.settings)
        return install.chart_values(settings, helm_outputs(), "mailacr.azurecr.io",
                                    {key: "sha256:" + "a" * 64 for key in install.IMAGES})

    def test_the_filter_runs_unless_the_settings_say_otherwise(self):
        values = self.chart()
        self.assertEqual({"enabled": True, "url": "", "rejectScore": 15, "refuseWhenUnavailable": False,
                          "overrides": {}}, values["contentFilter"])
        self.assertEqual({"autoscaling": True, "minReplicas": 1, "maxReplicas": 2}, values["services"]["rspamd"])
        self.assertEqual("sha256:" + "a" * 64, values["images"]["rspamd"]["digest"])

    def test_every_choice_about_the_filter_reaches_the_chart(self):
        values = self.chart(content_filter={"url": "https://filter.example.net", "reject_score": 9.5,
                                            "refuse_when_unavailable": True,
                                            "overrides": {"spf.conf": "enabled = true;"}},
                            services={"rspamd": {"max_replicas": 4}})
        self.assertEqual({"enabled": True, "url": "https://filter.example.net", "rejectScore": 9.5,
                          "refuseWhenUnavailable": True, "overrides": {"spf.conf": "enabled = true;"}},
                         values["contentFilter"])
        self.assertEqual(4, values["services"]["rspamd"]["maxReplicas"])
        self.assertFalse(self.chart(content_filter={"enabled": False})["contentFilter"]["enabled"])

    ELSEWHERE = {"url": "https://filter.example.net", "secret_header": "Password"}
    SECRET = "s3cret of the rspamd controller"

    def test_the_secret_of_an_rspamd_elsewhere_is_asked_once_and_kept_in_the_cluster(self):
        self.write_settings(content_filter=self.ELSEWHERE)

        def key(name):
            self.asked.append(name)
            return self.SECRET

        with unittest.mock.patch.dict(os.environ, {}, clear=True):
            output = self.install(key=key)

        self.assertEqual({"content-filter-header": self.SECRET}, self.cloud.cluster_secrets)
        self.assertIn("content-filter-header", self.asked)
        self.assertEqual({"name": "Password", "secret": "content-filter-header", "key": "value"},
                         self.cloud.releases[-1]["contentFilter"]["secretHeader"])
        # Never in the values, the output or a command line, and applied without keeping a copy on the object.
        self.assertNotIn(self.SECRET, json.dumps(self.cloud.releases) + output + json.dumps(self.cloud.calls))
        written, = [call for call in self.commands("kubectl") if "--server-side" in call]
        self.assertIn("rystem", written)
        self.assertLess(self.cloud.events.index("secret"), self.cloud.events.index("release"))

        self.asked, self.cloud.events = [], []
        with unittest.mock.patch.dict(os.environ, {}, clear=True):
            self.install(key=key)
        self.assertNotIn("content-filter-header", self.asked)
        self.assertEqual(1, self.cloud.secret_writes)
        self.assertFalse([event for event in self.cloud.events if event.startswith("restart")])

    def test_a_new_secret_of_an_rspamd_elsewhere_restarts_the_pods_that_send_it(self):
        self.write_settings(content_filter=self.ELSEWHERE)
        self.install(key=lambda name: self.SECRET)
        self.cloud.events = []

        with unittest.mock.patch.dict(os.environ, {"RYSTEM_CONTENT_FILTER_SECRET": "another one"}):
            self.install(key=install.ask_key)

        self.assertEqual({"content-filter-header": "another one"}, self.cloud.cluster_secrets)
        self.assertEqual("restart deployment/portal deployment/api", self.cloud.events[-1])

    def test_a_secret_that_cannot_be_a_header_stops_before_the_release(self):
        self.write_settings(content_filter=self.ELSEWHERE)
        for value in ("", "two\nlines", " padded", "perch\u00e9", "x" * 513):
            with self.subTest(value=value), self.assertRaisesRegex(install.InstallError, "content-filter-header"):
                self.install(key=lambda name: value)
        self.assertEqual({}, self.cloud.cluster_secrets)
        self.assertEqual([], self.cloud.releases)

    def test_the_secret_comes_from_its_environment_variable_or_is_typed_without_echo(self):
        with unittest.mock.patch.dict(os.environ, {"RYSTEM_CONTENT_FILTER_SECRET": "s3cret"}):
            self.assertEqual("s3cret", install.ask_key("content-filter-header"))
        with unittest.mock.patch.dict(os.environ, {}, clear=True), \
                unittest.mock.patch.object(install.getpass, "getpass", return_value="typed") as typed:
            self.assertEqual("typed", install.ask_key("content-filter-header"))
        self.assertIn("RYSTEM_CONTENT_FILTER_SECRET", typed.call_args[0][0])

    def test_impossible_settings_of_the_filter_are_refused(self):
        for given, expected in (({"enable": True}, "content_filter.enable"), ({"enabled": "no"}, "enabled"),
                                ({"secret_header": "Password"}, "content_filter.secret_header"),
                                ({"url": "https://filter.example.net", "secret_header": "User"}, "secret_header"),
                                ({"url": "https://filter.example.net", "secret_header": "a b"}, "secret_header"),
                                ({"url": "https://filter.example.net", "secret_header": 5}, "secret_header"),
                                ({"url": "http://filter.example.net"}, "content_filter.url"),
                                ({"url": "https://filter.example.net:8443"}, "content_filter.url"),
                                ({"enabled": False, "url": "https://filter.example.net"}, "content_filter.enabled"),
                                ({"reject_score": 0}, "reject_score"), ({"reject_score": True}, "reject_score"),
                                ({"refuse_when_unavailable": "false"}, "refuse_when_unavailable"),
                                ({"overrides": {"../x": "y"}}, "overrides"),
                                ({"overrides": {"actions.conf": 1}}, "overrides")):
            with self.subTest(given=given):
                self.write_settings(content_filter=given)
                with self.assertRaisesRegex(install.InstallError, expected):
                    install.load_settings(self.settings)

    def test_the_image_is_built_only_when_the_filter_runs_in_the_cluster(self):
        def built():
            return any("rystem/rspamd" in " ".join(c) for c in self.commands("az", "acr", "build"))

        for given in ({"enabled": False}, {"url": "https://filter.example.net"}):
            with self.subTest(given=given):
                self.write_settings(content_filter=given)
                self.install()
                self.assertFalse(built())
                self.assertNotIn("rspamd", self.cloud.releases[-1]["images"])
        self.write_settings()
        self.install()
        self.assertTrue(built())
        self.assertIn("digest", self.cloud.releases[-1]["images"]["rspamd"])


class WebhookSettings(Installation):
    def settings_and_values(self):
        settings = install.load_settings(self.settings)
        return settings, install.chart_values(settings, helm_outputs(), "mailacr.azurecr.io", {})

    def test_webhooks_are_sent_unless_the_settings_say_otherwise(self):
        settings, values = self.settings_and_values()
        self.assertTrue(install.terraform_variables(settings, [], False)["webhooks"])
        self.assertEqual({"enabled": True, "refusedDestinations": []}, values["webhooks"])
        self.assertEqual({"autoscaling": True, "minReplicas": 1, "maxReplicas": 2}, values["services"]["webhooks"])
        self.write_settings(webhooks={"enabled": False})
        settings, values = self.settings_and_values()
        self.assertFalse(install.terraform_variables(settings, [], False)["webhooks"])
        self.assertEqual({"enabled": False, "refusedDestinations": []}, values["webhooks"])

    def test_the_setting_is_a_switch_and_holds_no_key(self):
        for given, expected in (({"enabled": "no"}, "webhooks.enabled"), ({"secret_key": "x" * 44}, "Unknown")):
            self.write_settings(webhooks=given)
            with self.assertRaisesRegex(install.InstallError, expected):
                install.load_settings(self.settings)

    def test_the_key_of_the_signing_secrets_is_created_with_the_other_keys_and_then_granted(self):
        output = self.install()
        first, second = self.cloud.applies
        self.assertNotIn("webhook-secret-key", first["existing_secrets"])
        self.assertIn("webhook-secret-key", second["existing_secrets"])
        self.assertTrue(second["webhooks"])
        self.assertNotIn("webhook-secret-key", self.asked)
        self.assertTrue(self.cloud.releases[-1]["webhooks"]["enabled"], output)

    def test_no_webhook_may_lead_to_the_installation_itself(self):
        # The names under hostnames are the chart's own; the addresses, the egress name and the API server, which
        # lets the address of the pods in, only the installer knows.
        api_server = "mail-aks-1a2b.hcp.westeurope.azmk8s.io"
        self.install()
        self.assertEqual(["203.0.113.1", "203.0.113.2", "203.0.113.9", api_server],
                         self.cloud.releases[-1]["webhooks"]["refusedDestinations"])
        self.write_settings(mail={"enabled": True, "direct_delivery": True, "egress_check_url": "https://ip.example"})
        self.install()
        self.assertEqual(["203.0.113.1", "203.0.113.2", "203.0.113.3", "203.0.113.4", "203.0.113.9",
                          "out.example.com", api_server],
                         self.cloud.releases[-1]["webhooks"]["refusedDestinations"])


class SellingSettings(Installation):
    def refused(self, expected, **marketplace):
        self.write_settings(marketplace=marketplace)
        with self.assertRaisesRegex(install.InstallError, expected):
            install.load_settings(self.settings)

    def test_nothing_is_sold_unless_the_settings_say_so(self):
        settings = install.load_settings(self.settings)
        self.assertFalse(settings["marketplace"]["enabled"])
        self.assertFalse(install.terraform_variables(settings, [], False)["marketplace"])
        values = install.chart_values(settings, helm_outputs(), "mailacr.azurecr.io", {})
        self.assertEqual({"enabled": False, "hubUrl": "", "webhookKeyHeader": "X-API-Key", "entraClientId": "",
                          "emailTag": "email_sent"},
                         values["marketplace"])

    def test_selling_needs_the_hub_and_the_app_registration(self):
        self.refused("marketplace.enabled", enabled="true")
        self.refused("marketplace.hub_url", enabled=True)
        for url in ("http://hub.example.net", "https://hub.example.net:8443", "https://key@hub.example.net",
                    "https://hub.example.net/?a=1", "hub.example.net"):
            self.refused("marketplace.hub_url", **{**MARKETPLACE, "hub_url": url})
        self.refused("marketplace.entra_client_id", **{**MARKETPLACE, "entra_client_id": "mail"})
        self.refused("marketplace.webhook_key_header", **{**MARKETPLACE, "webhook_key_header": "X Key"})
        self.refused("marketplace.email_tag", **{**MARKETPLACE, "email_tag": "two words"})
        # No secret belongs in the settings file.
        self.refused("Unknown", **{**MARKETPLACE, "hub_api_key": "x" * 32})

    def test_the_chart_and_terraform_follow_the_settings(self):
        self.write_settings(marketplace=MARKETPLACE)
        settings = install.load_settings(self.settings)
        self.assertTrue(install.terraform_variables(settings, [], False)["marketplace"])
        values = install.chart_values(settings, helm_outputs(), "mailacr.azurecr.io", {})
        self.assertEqual({"enabled": True, "hubUrl": "https://hub.example.net", "webhookKeyHeader": "X-API-Key",
                          "entraClientId": MARKETPLACE["entra_client_id"], "emailTag": "email_sent"},
                         values["marketplace"])
        self.write_settings(marketplace={**MARKETPLACE, "email_tag": "mail.sent"})
        values = install.chart_values(install.load_settings(self.settings), helm_outputs(), "mailacr.azurecr.io", {})
        self.assertEqual("mail.sent", values["marketplace"]["emailTag"])

    def test_a_key_comes_from_its_environment_variable_or_is_typed_without_echo(self):
        with unittest.mock.patch.dict(os.environ, {"RYSTEM_MARKETPLACE_SIGNING_SECRET": "s" * 40}):
            self.assertEqual("s" * 40, install.ask_key("marketplace-signing-secret"))
        with unittest.mock.patch.dict(os.environ, {}, clear=True), \
                unittest.mock.patch.object(install.getpass, "getpass", return_value="typed") as typed:
            self.assertEqual("typed", install.ask_key("marketplace-hub-api-key"))
        self.assertIn("RYSTEM_MARKETPLACE_HUB_API_KEY", typed.call_args[0][0])


class SellingInstallation(Installation):
    def test_the_keys_are_asked_once_and_written_from_private_files(self):
        self.write_settings(marketplace=MARKETPLACE)
        output = self.install()
        written = [body["properties"]["value"] for body in self.cloud.password_bodies]
        self.assertEqual([PASSWORD, *KEYS.values()], written)
        for value in KEYS.values():
            self.assertNotIn(value, output)
            self.assertFalse(any(value in part for call in self.cloud.calls for part in call))
        self.assertFalse(any(path.exists() for path in self.cloud.body_files))
        # Terraform can let the roles read them only once they exist.
        self.assertLessEqual(set(KEYS), set(self.cloud.applies[-1]["existing_secrets"]))
        self.assertTrue(self.cloud.releases[-1]["marketplace"]["enabled"])
        self.assertIn("https://api.example.com/api/marketplace/webhook", output)
        self.assertIn("https://portal.example.com/api/admin/auth/entra/callback", output)

        del self.cloud.password_bodies[:]
        self.install()
        self.assertEqual([], self.cloud.password_bodies)
        self.assertNotIn("marketplace-webhook-key", self.asked)

    def test_a_weak_key_stops_before_any_image(self):
        self.write_settings(marketplace=MARKETPLACE)
        for name, value in (("marketplace-hub-api-key", "short"), ("marketplace-webhook-key", "w" * 31),
                            ("marketplace-signing-secret", "with a space " + "s" * 40),
                            ("marketplace-entra-client-secret", "")):
            with self.subTest(name=name):
                self.cloud.secrets.difference_update(KEYS)
                with self.assertRaisesRegex(install.InstallError, name):
                    self.install(key=lambda asked: value if asked == name else KEYS[asked])
                self.assertEqual([], self.commands("az", "acr", "build"))

    def test_without_the_marketplace_no_key_is_asked(self):
        output = self.install()
        self.assertFalse(set(KEYS) & set(self.asked))
        self.assertNotIn("/api/marketplace/webhook", output)


class AttachmentSettings(Installation):
    """Files sent with the public API (specification 001): off unless the settings say otherwise."""

    def test_nothing_of_attachments_is_installed_unless_asked(self):
        settings = install.load_settings(self.settings)
        self.assertEqual({"enabled": False, "accept": True}, settings["attachments"])
        self.assertFalse(install.terraform_variables(settings, [], False)["attachments"])
        values = install.chart_values(settings, helm_outputs(), "mailacr.azurecr.io", {})
        self.assertEqual({"enabled": False, "accept": True}, values["attachments"])
        self.install()
        self.assertFalse(any("clamav" in image for image in self.cloud.images))

    def test_the_chart_and_terraform_follow_the_settings(self):
        self.write_settings(attachments={"enabled": True, "accept": False})
        settings = install.load_settings(self.settings)
        self.assertTrue(install.terraform_variables(settings, [], False)["attachments"])
        values = install.chart_values(settings, helm_outputs(), "mailacr.azurecr.io", {})
        self.assertEqual({"enabled": True, "accept": False}, values["attachments"])
        for given, expected in (({"enabled": "yes"}, "attachments.enabled"), ({"accept": 1}, "attachments.accept"),
                                ({"maximum": 1}, "Unknown")):
            self.write_settings(attachments=given)
            with self.assertRaisesRegex(install.InstallError, expected):
                install.load_settings(self.settings)

    def test_the_scanner_and_the_content_key_come_with_them_without_mail(self):
        self.write_settings(attachments={"enabled": True})
        output = self.install()
        self.assertTrue(any("clamav" in image for image in self.cloud.images))
        self.assertFalse(any("mailhost" in image for image in self.cloud.images))
        self.assertIn(install.CONTENT_SECRET, self.cloud.applies[-1]["existing_secrets"])
        self.assertIn("content encryption key", output)

    def test_they_are_removed_only_when_the_operator_says_so(self):
        self.write_settings(attachments={"enabled": True})
        self.install()
        self.write_settings()
        applies = len(self.cloud.applies)
        with self.assertRaisesRegex(install.InstallError, "attachments.accept"):
            self.install()
        self.assertEqual(applies, len(self.cloud.applies))
        self.install(remove_attachments=True)
        self.assertFalse(self.cloud.applies[-1]["attachments"])


@unittest.skipUnless(os.environ.get("REQUIRE_HELM") == "1" or HELM, "needs helm")
class ChartAcceptsTheValues(Installation):
    def test_both_presets_with_and_without_mail_render_and_fit_their_database(self):
        for preset in ("economy", "high-availability"):
            for mail, direct, sells in ((False, False, False), (True, False, False), (True, True, False),
                                        (False, False, True), (True, True, True)):
                with self.subTest(preset=preset, mail=mail, direct=direct, marketplace=sells):
                    self.write_settings(preset=preset, mail={"enabled": mail, "direct_delivery": direct,
                                                             "egress_check_url": "https://ip.example.net"},
                                        **({"marketplace": MARKETPLACE} if sells else {}),
                                        **({"attachments": {"enabled": True}} if sells or not mail else {}),
                                        # The filter is on by default; one case runs without it.
                                        **({} if mail or sells else {"content_filter": {"enabled": False}}))
                    settings = install.load_settings(self.settings)
                    values = install.chart_values(settings, helm_outputs(mail, direct), "mailacr.azurecr.io",
                                                  {key: "sha256:" + "a" * 64 for key in install.IMAGES})
                    path = self.folder / "values.json"
                    path.write_text(json.dumps(values), encoding="utf-8")
                    result = subprocess.run([HELM, "template", "rystem", str(install.CHART), "-n", "rystem",
                                             "-f", str(path)], capture_output=True, text=True)
                    self.assertEqual(0, result.returncode, result.stderr)


class InstallerTests(Installation):
    def test_first_installation_checks_builds_seeds_and_then_releases(self):
        output = self.install()
        self.assertEqual(["check", "apply", "cert-manager", "keda", "seed", "apply", "release", "release"], self.cloud.events)
        first, second = self.cloud.applies
        self.assertEqual([], first["existing_secrets"])
        self.assertEqual(set(install.SECRETS) | {install.PASSWORD_SECRET}, set(second["existing_secrets"]))
        self.assertEqual("1.36", second["kubernetes_version"])
        self.assertEqual({"portal": "portal.example.com", "api": "api.example.com"}, second["hostnames"])
        # One portal replica initializes the shared key ring before the autoscaler may add more.
        initial, final = self.cloud.releases
        self.assertEqual({"autoscaling": False, "minReplicas": 1, "maxReplicas": 1}, initial["services"]["portal"])
        self.assertEqual({"autoscaling": True, "minReplicas": 1, "maxReplicas": 2}, final["services"]["portal"])
        self.assertEqual("mailacr.azurecr.io", final["images"]["registry"])
        self.assertIn("https://portal.example.com", output)
        self.assertEqual(len(BASE_IMAGES), len(self.commands("az", "acr", "build")))

    def test_the_cluster_is_reached_with_the_signed_in_account_and_a_private_kubeconfig(self):
        self.install()
        credentials = self.commands("az", "aks", "get-credentials")[0]
        kubeconfig = str(self.folder / "mail.kubeconfig")
        self.assertIn(kubeconfig, credentials)
        self.assertIn(["kubelogin", "convert-kubeconfig", "--login", "azurecli", "--kubeconfig", kubeconfig],
                      self.cloud.calls)
        for call in self.cloud.calls:
            if call[0] in ("kubectl", "helm") and call[1] not in ("template", "version"):
                self.assertIn(kubeconfig, call, call)

    def test_cert_manager_is_pinned_and_may_use_its_workload_identity(self):
        self.install()
        upgrade = next(call for call in self.commands("helm", "upgrade") if any("cert-manager" in p for p in call))
        self.assertIn(install.CERT_MANAGER_VERSION, upgrade)
        values = self.cloud.cert_manager
        self.assertEqual("true", values["podLabels"]["azure.workload.identity/use"])
        self.assertTrue(values["crds"]["enabled"])
        for section in (values["image"], values["webhook"]["image"], values["cainjector"]["image"]):
            self.assertRegex(section["digest"], r"^sha256:[0-9a-f]{64}$")

    def test_keda_is_a_fixed_release_pinned_by_digest(self):
        # KEDA before 2.20 adds up the figures of every service of the namespace (kedacore/keda#7641).
        self.install()
        upgrade = next(call for call in self.commands("helm", "upgrade") if "keda" in call)
        version = upgrade[upgrade.index("--version") + 1]
        self.assertGreaterEqual(tuple(int(part) for part in version.split(".")), (2, 20))
        self.assertEqual("keda", upgrade[upgrade.index("--namespace") + 1])
        images = self.cloud.keda["image"]
        for component in ("keda", "metricsApiServer", "webhooks"):
            self.assertRegex(images[component]["tag"], rf"^{version}@sha256:[0-9a-f]{{64}}$")

    def test_a_new_version_stops_the_applications_before_the_database_changes(self):
        self.install()
        self.cloud.events.clear()
        self.cloud.images.clear()
        self.cloud.push("padding")
        self.install()
        self.assertEqual(["check", "apply", "cert-manager", "keda", "seed", "apply", "maintenance", "release"],
                         self.cloud.events)
        stop = self.cloud.releases[-2]
        self.assertFalse(stop["jobs"]["enabled"])
        waits = [call for call in self.commands("kubectl") if "wait" in call and "--for=delete" in call]
        self.assertTrue(waits)

    def test_the_same_version_is_applied_without_stopping(self):
        self.install()
        self.cloud.events.clear()
        output = self.install()
        self.assertEqual(["check", "apply", "cert-manager", "keda", "seed", "apply", "release"], self.cloud.events)
        self.assertEqual([], [a for a in self.asked if a == "password"])
        self.assertNotIn(PASSWORD, output)
        self.assertEqual(len(BASE_IMAGES), len(self.commands("az", "acr", "build")))

    def test_switching_templates_on_stops_the_applications_for_the_grants(self):
        self.install()
        self.cloud.events.clear()
        self.write_settings(email_templates=True)
        self.install()
        self.assertIn("maintenance", self.cloud.events)

    def test_adding_mail_builds_the_mail_images_and_removing_it_needs_a_flag(self):
        self.install()
        self.write_settings(mail={"enabled": True})
        self.install()
        self.assertTrue(self.cloud.releases[-1]["mail"]["enabled"])
        self.assertIn(install.CONTENT_SECRET, self.cloud.applies[-1]["existing_secrets"])
        self.assertTrue(any("rystem/mailhost" in " ".join(c) for c in self.commands("az", "acr", "build")))
        self.write_settings()
        applies = len(self.cloud.applies)
        with self.assertRaisesRegex(install.InstallError, "--remove-mail"):
            self.install()
        self.assertEqual(applies, len(self.cloud.applies))
        self.cloud.events.clear()
        self.install(remove_mail=True)
        self.assertFalse(self.cloud.releases[-1]["mail"]["enabled"])
        events = self.cloud.events
        self.assertLess(events.index("release addresses"), events.index("apply"))
        delete = next(call for call in self.commands("kubectl") if "service" in call and "delete" in call)
        for name in ("user", "mx", "imap", "submission"):
            self.assertIn(name, delete)
        self.assertNotIn("portal", delete)
        self.assertIn("--wait=true", delete)

    def test_limits_that_do_not_fit_are_refused_before_anything_is_created(self):
        self.cloud.template_error = "The replica limits may need 900 database connections"
        with self.assertRaisesRegex(install.InstallError, "900 database connections"):
            self.install()
        self.assertEqual([], self.cloud.applies)
        self.assertEqual([], self.commands("az", "provider", "register"))

    def test_records_of_names_outside_the_zone_are_asked_for_before_the_release(self):
        self.write_settings(hostnames={"api": "api.other.test"})
        output = self.install()
        self.assertIn("_acme-challenge.api.other.test  CNAME  api-other-test.example.com", output)
        self.assertIn("api.other.test  A  203.0.113.2", output)
        self.assertIn("release", self.cloud.events)
        self.cloud.events.clear()
        output = self.install(confirm=lambda text: "records" not in text)
        self.assertNotIn("release", self.cloud.events)
        self.assertIn("run the installer again", output)

    def test_the_reverse_name_is_set_only_once_it_resolves(self):
        self.write_settings(mail={"enabled": True, "direct_delivery": True, "egress_check_url": "https://ip.example"})
        output = self.install()
        self.assertFalse(self.cloud.applies[-1]["reverse_dns"])
        self.assertIn("out.example.com", output)
        self.assertIn("v=spf1 ip4:203.0.113.9 -all", output)
        self.assertIn("port 25", output)
        self.install(addresses={"out.example.com": {"203.0.113.9"}})
        self.assertTrue(self.cloud.applies[-1]["reverse_dns"])
        self.install()
        self.assertTrue(self.cloud.applies[-1]["reverse_dns"], "a reverse name already accepted stays")

    def test_a_failing_seed_job_leaves_the_running_release(self):
        self.cloud.job_failure = True
        with self.assertRaisesRegex(install.InstallError, "kubectl .*logs job/seed"):
            self.install()
        self.assertNotIn("release", self.cloud.events)

    def test_a_release_left_unfinished_by_an_interrupted_run_is_cleared(self):
        # Helm refuses to touch a release that another operation seems to hold.
        self.cloud.revisions = ["pending-install"]
        output = self.install()
        self.assertEqual(["uninstall", "release", "release"], self.cloud.events[-3:])
        self.assertIn("interrupted", output)
        self.cloud.events.clear()
        self.cloud.revisions = ["deployed", "pending-upgrade"]
        self.install()
        self.assertEqual(["rollback 1", "release"], self.cloud.events[-2:])

    def test_failed_first_releases_are_still_a_first_installation(self):
        # Helm marks an earlier failed attempt superseded; nothing has worked yet, so one portal replica goes first.
        self.cloud.revisions = ["superseded", "failed"]
        self.install()
        self.assertEqual(["release", "release"], self.cloud.events[-2:])

    def test_the_initial_password_is_written_once_from_a_private_file(self):
        output = self.install()
        self.assertEqual([{"properties": {"value": PASSWORD}}], self.cloud.password_bodies)
        self.assertFalse(any(PASSWORD in part for call in self.cloud.calls for part in call))
        self.assertNotIn(PASSWORD, output)
        self.assertFalse(self.cloud.body_files[0].exists())

    def test_weak_initial_password_stops_before_any_image(self):
        with self.assertRaises(install.InstallError):
            self.install(password=lambda: "short")
        self.assertEqual([], self.commands("az", "acr", "build"))

    def test_a_modified_checkout_is_refused_before_anything_changes(self):
        self.cloud.changes = " M deploy/database/roles/rystem_tenant.sql"
        with self.assertRaisesRegex(install.InstallError, "Commit or stash"):
            self.install()
        self.assertEqual([], self.cloud.applies)

    def test_declining_creates_nothing(self):
        with self.assertRaises(install.InstallError):
            self.install(answer=False)
        self.assertEqual([], self.cloud.applies)

    def test_local_build_pushes_with_docker(self):
        self.install(local_build=True)
        self.assertEqual([], self.commands("az", "acr", "build"))
        self.assertEqual(len(BASE_IMAGES), len(self.commands("docker", "push")))

    def test_checks_that_only_read_come_first(self):
        for name, setup, expected in (
                ("permissions", lambda: setattr(self.cloud, "permissions", [CONTRIBUTOR]), "roleAssignments"),
                ("group", lambda: self.cloud.groups.add("mail-rg"), "mail-rg"),
                ("database", lambda: setattr(self.cloud, "postgres", capability(restricted="Enabled")), "PostgreSQL")):
            with self.subTest(name):
                self.cloud = Cloud()
                setup()
                with self.assertRaisesRegex(install.InstallError, expected):
                    self.install()
                self.assertEqual([], self.cloud.applies)

    def test_missing_tools_are_reported(self):
        with self.assertRaisesRegex(install.InstallError, "kubelogin"):
            self.install(which=lambda name: None if name == "kubelogin" else f"/usr/bin/{name}")

    def test_terraform_is_retried_once(self):
        self.cloud.apply_errors = [True]
        self.install()
        self.assertEqual(2, len(self.cloud.applies))

    def test_every_variable_the_installer_passes_is_declared(self):
        self.write_settings(mail={"enabled": True, "direct_delivery": True, "egress_check_url": "https://ip.example"},
                            preset="high-availability")
        self.install()
        declared = install.declared_variables()
        for variables in self.cloud.applies:
            self.assertEqual(set(), set(variables) - declared)


class Packaging(unittest.TestCase):
    def test_images_and_their_context_files_exist(self):
        for key, image in install.IMAGES.items():
            self.assertTrue((ROOT / image.dockerfile).is_file(), key)
            for source in image.files.values():
                self.assertTrue((ROOT / source).exists(), f"{key}: {source}")

    def test_capabilities_match_terraform_chart_and_role_files(self):
        import re
        identities = (ROOT / "infra/azure/aks/identities.tf").read_text(encoding="utf-8")
        terraform = dict(re.findall(r'^\s*(Postgres\w*)\s*=\s*"(rystem_\w+)"', identities, re.M))
        chart = (ROOT / "deploy/helm/rystem-mail/templates/_helpers.tpl").read_text(encoding="utf-8")
        helpers = dict(re.findall(r'^(Postgres\w*): (rystem_\w+)$', chart, re.M))
        self.assertEqual(install.CAPABILITIES, terraform)
        self.assertEqual(install.CAPABILITIES, helpers)
        roles = {path.stem for path in (ROOT / "deploy/database/roles").glob("*.sql")}
        self.assertEqual(set(install.CAPABILITIES.values()), roles)


if __name__ == "__main__":
    unittest.main()
