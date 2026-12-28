"""Contract tests of deploy/helm/rystem-mail: what `helm template` renders for an installation."""
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest

try:
    import yaml
except ImportError:  # pragma: no cover - reported by the skip below
    yaml = None

ROOT = Path(__file__).resolve().parents[2]
CHART = ROOT / "deploy" / "helm" / "rystem-mail"
HELM = os.environ.get("HELM") or shutil.which("helm")
REQUIRED = os.environ.get("REQUIRE_HELM") == "1"
ROLE_FILES = sorted(path.stem for path in (ROOT / "deploy" / "database" / "roles").glob("*.sql"))


def guid(number):
    return f"aaaaaaaa-0000-4000-8000-{number:012d}"


# Capability name -> database role, the same table as the chart and Terraform.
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
IDS = {name: guid(number) for number, name in enumerate(CAPABILITIES, 100)}
IMAGES = ("application", "mailhost", "portalEdge", "apiEdge", "resolver", "database", "tools", "clamav", "rspamd")
WEB = {"portal", "api", "dispatch", "dns", "retention"}
MAIL = {"user", "mx", "imap", "submission"}


MARKETPLACE = {"enabled": True, "hubUrl": "https://hub.example.net", "entraClientId": guid(9)}


def selling(**overrides):
    return values(**{"marketplace": MARKETPLACE, **overrides})


def webhooked(**overrides):
    return values(**{"webhooks": {"enabled": True}, **overrides})


def attaching(**overrides):
    return values(**{"attachments": {"enabled": True}, **overrides})


def values(mail=False, direct=False, **overrides):
    document = {
        "images": {"registry": "mailacr.azurecr.io",
                   **{name: {"digest": "sha256:" + f"{index:x}" * 64} for index, name in enumerate(IMAGES, 1)}},
        "hostnames": {"portal": "portal.example.com", "api": "api.example.com", "user": "user.example.com",
                      "mx": "mx.example.com", "imap": "imap.example.com", "submission": "smtp.example.com"},
        "azure": {
            "tenantId": guid(1), "keyVaultName": "mail-kv", "keyVaultUri": "https://mail-kv.vault.azure.net/",
            "storageAccount": "mailstorage", "dataProtectionKeyVersion": "c" * 32, "adminName": "mail-admin",
            "loadBalancer": {"resourceGroup": "mail-rg", "publicIpNames": {
                "portal": "mail-portal", "api": "mail-api", "user": "mail-user", "mail": "mail-mail"}},
            "identities": {
                "capabilities": IDS, "principals": {"rystem_owner": guid(50),
                                                    **{role: IDS[name] for name, role in CAPABILITIES.items()}},
                "owner": guid(2), "admin": guid(3), "seed": guid(4), "content": guid(5), "keyring": guid(6),
                "dns": guid(7),
                "secrets": {name: guid(number) for number, name in
                            enumerate(("portal", "api", "user", "dispatch", "mail", "delivery", "webhooks"), 20)},
            },
        },
        "database": {"host": "mail-pg.postgres.database.azure.com"},
        "certificates": {"issuer": {"email": "operations@example.com", "acmeClientId": guid(8), "dnsZone": {
            "subscriptionId": guid(9), "resourceGroup": "dns-rg", "name": "example.com"}}},
        "mail": {"enabled": mail or direct, "directDelivery": direct,
                 "egressCheckUrl": "https://ip.example.net" if direct else ""},
    }
    return merge(document, overrides)


def merge(base, extra):
    result = dict(base)
    for key, value in extra.items():
        result[key] = merge(result[key], value) if isinstance(value, dict) and isinstance(result.get(key), dict) else value
    return result


@unittest.skipUnless(REQUIRED or (HELM and yaml), "needs helm and PyYAML")
class ChartTest(unittest.TestCase):
    cache = {}

    def helm(self, document, *arguments):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "values.json"
            path.write_text(json.dumps(document), encoding="utf-8")
            return subprocess.run([HELM, "template", "rystem", str(CHART), "--namespace", "rystem",
                                   "--values", str(path), *arguments], capture_output=True, text=True)

    def render(self, document=None, *arguments):
        document = values() if document is None else document
        key = json.dumps([document, arguments], sort_keys=True)
        if key not in self.cache:
            result = self.helm(document, *arguments)
            self.assertEqual(0, result.returncode, result.stderr)
            self.cache[key] = [item for item in yaml.safe_load_all(result.stdout) if item]
        return self.cache[key]

    def refused(self, document, expected):
        result = self.helm(document)
        self.assertNotEqual(0, result.returncode, "the chart accepted the settings")
        self.assertRegex(result.stderr, expected)

    def of(self, objects, kind):
        return {item["metadata"]["name"]: item for item in objects if item["kind"] == kind}

    def workloads(self, objects):
        """Every pod template by name: deployments, stateful sets and jobs."""
        found = {}
        for item in objects:
            if item["kind"] in ("Deployment", "StatefulSet", "Job"):
                found[item["metadata"]["name"]] = item["spec"]["template"]
        return found

    def containers(self, template):
        return {c["name"]: c for c in template["spec"].get("initContainers", []) + template["spec"]["containers"]}

    def env(self, container):
        return {item["name"]: item.get("value") for item in container.get("env", [])}


class Composition(ChartTest):
    def test_without_mail_only_the_portal_the_api_and_the_workers_run(self):
        objects = self.render()
        self.assertEqual(WEB, set(self.of(objects, "Deployment")))
        self.assertEqual({}, self.of(objects, "StatefulSet"))
        self.assertEqual({"portal", "api"}, {name for name, service in self.of(objects, "Service").items()
                                             if service["spec"]["type"] == "LoadBalancer"})

    def test_mail_adds_the_listeners_the_user_page_and_the_scanner(self):
        objects = self.render(values(mail=True))
        self.assertEqual(WEB | MAIL, set(self.of(objects, "Deployment")))
        self.assertEqual({"clamav"}, set(self.of(objects, "StatefulSet")))

    def test_direct_delivery_adds_the_delivery_role(self):
        objects = self.render(values(direct=True))
        self.assertIn("delivery", self.of(objects, "Deployment"))
        env = self.env(self.containers(self.workloads(objects)["delivery"])["application"])
        self.assertEqual("true", env["EmailDelivery__TranslatedEgress"])
        self.assertEqual("direct", env["EmailDelivery__Kinds"])
        self.assertEqual("https://ip.example.net", env["EmailDelivery__EgressCheckUrl"])
        self.assertEqual("http://0.0.0.0:8081", env["ASPNETCORE_URLS"])
        for absent in ("EmailDelivery__LocalAddresses", "EmailDelivery__NodeName"):
            self.assertNotIn(absent, env)

    def test_missing_settings_are_refused(self):
        for document, expected in (
                (values(images={"application": {"digest": ""}}), "images.application.digest"),
                (values(images={"application": {"digest": "latest"}}), "images.application.digest"),
                (values(hostnames={"portal": ""}), "hostnames.portal"),
                (values(mail=True, hostnames={"mx": ""}), "hostnames.mx"),
                (merge(values(direct=True), {"mail": {"egressCheckUrl": ""}}), "egressCheckUrl")):
            self.refused(document, expected)

    def test_mistyped_and_impossible_values_are_refused_by_the_schema(self):
        for arguments in (("--set", "services.api.maxReplica=3"), ("--set", "services.api.minReplicas=0"),
                          ("--set", "services.webmail.maxReplicas=3"), ("--set", "portal.allowedRange[0]=203.0.113.1/32"),
                          ("--set", "mail.enable=true"), ("--set-string", "highAvailability=yes"),
                          ("--set-string", "maintenance=false"), ("--set", "database.poolSize=0"),
                          ("--set", "resource.api.limits.memory=2Gi")):
            with self.subTest(arguments=arguments):
                result = self.helm(values(), *arguments)
                self.assertNotEqual(0, result.returncode, "the chart accepted the setting")
                self.assertRegex(result.stderr, "schema")

    def test_every_image_is_selected_by_digest(self):
        for objects in (self.render(values(direct=True)),):
            for name, template in self.workloads(objects).items():
                for container in self.containers(template).values():
                    self.assertRegex(container["image"], r"^mailacr\.azurecr\.io/rystem/[a-z-]+@sha256:[0-9a-f]{64}$",
                                     name)


class Security(ChartTest):
    def setUp(self):
        self.objects = self.render(values(direct=True))
        self.pods = self.workloads(self.objects)

    def test_no_container_is_privileged_or_runs_as_root(self):
        for name, template in self.pods.items():
            spec = template["spec"]
            self.assertIs(True, spec["securityContext"]["runAsNonRoot"], name)
            self.assertEqual("RuntimeDefault", spec["securityContext"]["seccompProfile"]["type"], name)
            self.assertIs(False, spec["automountServiceAccountToken"], name)
            for container in self.containers(template).values():
                context = container["securityContext"]
                self.assertIs(False, context["allowPrivilegeEscalation"], name)
                self.assertEqual(["ALL"], context["capabilities"]["drop"], name)
                self.assertIs(True, context["readOnlyRootFilesystem"], name)
                self.assertNotIn("privileged", context, name)

    def test_every_container_has_requests_and_a_memory_limit(self):
        for name, template in self.pods.items():
            for container in self.containers(template).values():
                self.assertIn("memory", container["resources"]["requests"], f"{name}/{container['name']}")
                self.assertIn("cpu", container["resources"]["requests"], f"{name}/{container['name']}")
                self.assertIn("memory", container["resources"]["limits"], f"{name}/{container['name']}")

    def test_the_dispatcher_has_room_for_the_stored_messages_it_sends_at_once(self):
        # Eight messages of 10 MiB in progress add some 350 MiB, and as much again before the memory is collected.
        container = self.containers(self.pods["dispatch"])["application"]
        self.assertEqual("1536Mi", container["resources"]["limits"]["memory"])

    def test_secrets_are_read_from_the_vault_into_memory_and_never_stored_in_the_cluster(self):
        self.assertEqual({}, self.of(self.objects, "Secret"))
        for name, template in self.pods.items():
            text = json.dumps(template)
            self.assertNotIn("secretKeyRef", text, name)
            for volume in template["spec"].get("volumes", []):
                if volume["name"] == "secrets":
                    self.assertEqual("Memory", volume["emptyDir"]["medium"], name)
        api = self.containers(self.pods["api"])
        reader = api["secrets"]
        self.assertEqual(["python", "/pod_secrets.py"], reader["command"])
        self.assertEqual(guid(21), self.env(reader)["AZURE_CLIENT_ID"])
        wanted = json.loads(self.env(reader)["SECRETS"])
        self.assertEqual({"BackendTls__PfxBase64": "backend-pfx", "BackendTls__Password": "backend-pfx-password"},
                         wanted["env"])
        self.assertEqual({"backend-ca": "backend-ca"}, wanted["files"])
        self.assertIn(". /run/secrets/env", " ".join(api["application"]["command"]))

    def test_each_workload_reads_only_its_own_secrets(self):
        expected = {
            "portal": {"backend-pfx", "backend-pfx-password", "backend-ca", "dkim-wrapping-key", "relay-credential-key",
                       "content-encryption-key"},
            "api": {"backend-pfx", "backend-pfx-password", "backend-ca"},
            "user": {"backend-pfx", "backend-pfx-password", "backend-ca", "content-encryption-key"},
            "dispatch": {"dkim-wrapping-key", "relay-credential-key", "content-encryption-key"},
            "mx": {"content-encryption-key"}, "imap": {"content-encryption-key"},
            "submission": {"content-encryption-key"},
            "delivery": {"content-encryption-key", "dkim-wrapping-key"},
        }
        for name, secrets in expected.items():
            wanted = json.loads(self.env(self.containers(self.pods[name])["secrets"])["SECRETS"])
            self.assertEqual(secrets, set(wanted["env"].values()) | set(wanted["files"].values()), name)
        for name in ("dns", "retention", "clamav"):
            self.assertNotIn("secrets", self.containers(self.pods[name]), name)

    def test_each_capability_connects_with_its_own_identity_and_a_bounded_pool(self):
        env = self.env(self.containers(self.pods["api"])["application"])
        connections = {key.split("__")[1] for key in env if key.startswith("ConnectionStrings__")}
        self.assertEqual({"Postgres", "PostgresTenant", "PostgresApiKeyIngress", "PostgresApiKeyAuthentication",
                          "PostgresApiKeySendAuthorization", "PostgresEmailOutbox", "PostgresOutboxStatus"},
                         connections)
        for capability in connections:
            connection = env[f"ConnectionStrings__{capability}"]
            self.assertIn(f"Username={CAPABILITIES[capability]};", connection)
            self.assertIn("SSL Mode=VerifyFull;Maximum Pool Size=3", connection)
            self.assertEqual(IDS[capability], env[f"DatabaseAuthentication__ManagedIdentityClientIds__{capability}"])
        self.assertEqual("WorkloadIdentity", env["AzureIdentity__Mode"])

    def test_every_application_process_is_told_which_resolver_to_use(self):
        # The application refuses to start in production without one, also where it resolves nothing.
        pods = self.workloads(self.render(values(mail=True, direct=True)))
        for name in ("portal", "api", "user", "dispatch", "dns", "retention", "mx", "delivery"):
            env = self.env(self.containers(pods[name])["application"])
            self.assertEqual("127.0.0.1", env.get("EmailDns__ResolverAddress"), name)
            self.assertEqual("5353", env.get("EmailDns__ResolverPort"), name)

    def test_pods_that_use_azure_are_marked_for_workload_identity_with_their_own_account(self):
        accounts = set(self.of(self.objects, "ServiceAccount"))
        for name, template in self.pods.items():
            if name == "clamav":
                self.assertNotIn("azure.workload.identity/use", template["metadata"]["labels"])
                continue
            self.assertEqual(name, template["spec"]["serviceAccountName"])
            self.assertIn(name, accounts)
            self.assertEqual("true", template["metadata"]["labels"]["azure.workload.identity/use"], name)


class Network(ChartTest):
    def setUp(self):
        self.objects = self.render(values(direct=True))
        self.policies = self.of(self.objects, "NetworkPolicy")

    def rules(self, direction):
        for name, policy in self.policies.items():
            for rule in policy["spec"].get(direction, []):
                yield name, policy, rule

    def test_everything_is_denied_unless_allowed(self):
        deny = self.policies["default-deny"]["spec"]
        self.assertEqual({}, deny["podSelector"])
        self.assertEqual(["Ingress", "Egress"], deny["policyTypes"])
        self.assertNotIn("ingress", deny)
        self.assertNotIn("egress", deny)

    def test_only_direct_delivery_may_reach_port_25(self):
        reaching = {name for name, _, rule in self.rules("egress")
                    if not rule.get("ports") and any("ipBlock" in peer for peer in rule.get("to", []))
                    or any(port["port"] == 25 for port in rule.get("ports", []))}
        self.assertEqual({"delivery"}, reaching)
        self.assertNotIn("delivery", self.of(self.render(values(mail=True)), "NetworkPolicy"))

    def test_rules_that_open_the_internet_exclude_private_and_metadata_addresses(self):
        for name, _, rule in self.rules("egress"):
            for peer in rule.get("to", []):
                block = peer.get("ipBlock")
                if block and block["cidr"] == "0.0.0.0/0":
                    self.assertIn("169.254.0.0/16", block["except"], name)
                    self.assertIn("10.0.0.0/8", block["except"], name)
                    self.assertIn("168.63.129.16/32", block["except"], name)

    def test_only_the_autoscaler_reads_the_scaling_metrics(self):
        for name, role in (("mx", 8081), ("imap", 8081), ("submission", 8081), ("delivery", 8081), ("dispatch", 8080)):
            rules = [rule for rule in self.policies[name]["spec"].get("ingress", [])
                     if any(port["port"] == role for port in rule["ports"])]
            self.assertEqual(1, len(rules), name)
            peer = rules[0]["from"][0]
            # The installer's own KEDA; the AKS add-on version adds up the figures of other services.
            self.assertEqual({"kubernetes.io/metadata.name": "keda"}, peer["namespaceSelector"]["matchLabels"])
            self.assertEqual({"app": "keda-operator"}, peer["podSelector"]["matchLabels"])

    def test_public_services_keep_the_client_address_and_a_fixed_public_address(self):
        services = self.of(self.objects, "Service")
        public = {name: service for name, service in services.items() if service["spec"]["type"] == "LoadBalancer"}
        self.assertEqual({"portal", "api", "user", "mx", "imap", "submission"}, set(public))
        for name, service in public.items():
            self.assertEqual("Local", service["spec"]["externalTrafficPolicy"], name)
            annotations = service["metadata"]["annotations"]
            self.assertEqual("mail-rg", annotations["service.beta.kubernetes.io/azure-load-balancer-resource-group"])
            expected = "mail-mail" if name in ("mx", "imap", "submission") else f"mail-{name}"
            self.assertEqual(expected, annotations["service.beta.kubernetes.io/azure-pip-name"], name)
        ports = {name: sorted((p["port"], p["targetPort"]) for p in service["spec"]["ports"])
                 for name, service in public.items()}
        self.assertEqual([(443, 9443)], ports["portal"])
        self.assertEqual([(25, 2525)], ports["mx"])
        self.assertEqual([(993, 9930)], ports["imap"])
        self.assertEqual([(465, 4650), (587, 5870)], ports["submission"])
        self.assertEqual("30", public["imap"]["metadata"]["annotations"]
                         ["service.beta.kubernetes.io/azure-load-balancer-tcp-idle-timeout"])

    def test_the_portal_is_public_unless_ranges_are_given(self):
        portal = self.of(self.objects, "Service")["portal"]
        self.assertNotIn("loadBalancerSourceRanges", portal["spec"])
        document = values(portal={"allowedRanges": ["203.0.113.7/32"]})
        objects = self.render(document)
        self.assertEqual(["203.0.113.7/32"], self.of(objects, "Service")["portal"]["spec"]["loadBalancerSourceRanges"])
        conf = self.of(objects, "ConfigMap")["portal-edge"]["data"]["nginx.conf"]
        self.assertIn("allow 203.0.113.7/32;", conf)
        self.assertIn("deny all;", conf)


class Edge(ChartTest):
    def setUp(self):
        self.maps = self.of(self.render(values(mail=True)), "ConfigMap")

    def test_the_reviewed_nginx_files_terminate_tls_and_reload_renewed_certificates(self):
        for name, host in (("portal", "portal.example.com"), ("api", "api.example.com"), ("user", "user.example.com")):
            conf = self.maps[f"{name}-edge"]["data"]["nginx.conf"]
            self.assertIn(f"server_name {host};", conf)
            self.assertIn(f"proxy_set_header Host {host};", conf)
            self.assertIn("listen 9443 ssl default_server;", conf)
            # A variable path with a cache is read again, so a renewed certificate needs no restart.
            self.assertIn("ssl_certificate $tls_directory/tls.crt;", conf)
            self.assertIn("ssl_certificate_key $tls_directory/tls.key;", conf)
            self.assertIn("ssl_certificate_cache max=4 inactive=1h valid=60s;", conf)
            self.assertIn("proxy_pass https://127.0.0.1:8443;", conf)
            self.assertIn("proxy_ssl_trusted_certificate /run/secrets/backend-ca;", conf)
            self.assertIn("proxy_set_header X-Forwarded-For $remote_addr;", conf)
            self.assertNotIn("set_real_ip_from", conf)
            self.assertNotIn("example.test", conf)
            self.assertNotIn("application:8443", conf)
            self.assertNotIn("deny all;", conf)
            # One ConfigMap holds everything: no included file is left behind.
            self.assertNotIn("-proxy.conf;", conf)
        api = self.maps["api-edge"]["data"]["nginx.conf"]
        self.assertIn("location = /api/email/uploads {", api)
        self.assertIn("proxy_request_buffering off;", api)


class Scaling(ChartTest):
    def scaled(self, objects):
        return {item["spec"]["scaleTargetRef"]["name"]: item for item in objects if item["kind"] == "ScaledObject"}

    def test_cpu_services_use_the_horizontal_autoscaler_within_their_limits(self):
        objects = self.render(values(mail=True))
        autoscalers = self.of(objects, "HorizontalPodAutoscaler")
        self.assertEqual({"portal", "api", "user"}, set(autoscalers))
        self.assertEqual((1, 3), (autoscalers["api"]["spec"]["minReplicas"], autoscalers["api"]["spec"]["maxReplicas"]))
        self.assertEqual(70, autoscalers["api"]["spec"]["metrics"][0]["resource"]["target"]["averageUtilization"])
        self.assertNotIn("replicas", self.of(objects, "Deployment")["api"]["spec"])
        self.assertEqual(1, self.of(objects, "Deployment")["dns"]["spec"]["replicas"])

    def test_connections_are_added_up_over_the_replicas_and_backlogs_are_not(self):
        objects = self.scaled(self.render(values(direct=True)))
        self.assertEqual({"mx", "imap", "submission", "delivery", "dispatch"}, set(objects))
        for role in ("mx", "imap", "submission"):
            trigger = objects[role]["spec"]["triggers"][0]
            self.assertEqual("metrics-api", trigger["type"])
            metadata = trigger["metadata"]
            self.assertEqual(f"http://{role}-metrics.rystem.svc.cluster.local:8081/metrics/scaling", metadata["url"])
            self.assertEqual("rystem_connections_open", metadata["valueLocation"])
            self.assertEqual("prometheus", metadata["format"])
            self.assertEqual("true", metadata["aggregateFromKubeServiceEndpoints"])
            self.assertEqual("sum", metadata["aggregationType"])
        for role, port in (("delivery", 8081), ("dispatch", 8080)):
            metadata = objects[role]["spec"]["triggers"][0]["metadata"]
            self.assertEqual("rystem_delivery_backlog", metadata["valueLocation"])
            self.assertEqual(f"http://{role}-metrics.rystem.svc.cluster.local:{port}/metrics/scaling", metadata["url"])
            self.assertNotIn("aggregateFromKubeServiceEndpoints", metadata)

    def test_autoscaling_off_keeps_the_minimum(self):
        document = values(mail=True, services={"api": {"autoscaling": False, "minReplicas": 2},
                                               "imap": {"autoscaling": False, "minReplicas": 1}})
        objects = self.render(document)
        self.assertEqual(2, self.of(objects, "Deployment")["api"]["spec"]["replicas"])
        self.assertNotIn("api", self.of(objects, "HorizontalPodAutoscaler"))
        self.assertNotIn("imap", self.scaled(objects))

    def test_a_database_change_stops_everything_that_uses_it(self):
        objects = self.render(values(direct=True, maintenance=True))
        for name, deployment in self.of(objects, "Deployment").items():
            self.assertEqual(0, deployment["spec"]["replicas"], name)
        self.assertEqual({}, self.of(objects, "HorizontalPodAutoscaler"))
        self.assertEqual({}, self.scaled(objects))
        self.assertEqual(1, self.of(objects, "StatefulSet")["clamav"]["spec"]["replicas"])

    def test_every_service_reports_that_it_lives_and_that_it_is_ready(self):
        objects = self.render(values(direct=True))
        templates = {name: template for name, template in self.workloads(objects).items()
                     if name in {*self.of(objects, "Deployment"), *self.of(objects, "StatefulSet")}}
        for name, template in templates.items():
            with self.subTest(workload=name):
                containers = template["spec"]["containers"]
                ready = [c["readinessProbe"] for c in containers if "readinessProbe" in c]
                self.assertTrue(ready)
                self.assertTrue(all("livenessProbe" in c for c in containers if "readinessProbe" in c))
                paths = {probe["httpGet"]["path"] for probe in ready if "httpGet" in probe}
                if name in ("mx", "imap", "submission", "delivery"):
                    self.assertEqual({"/health/ready"}, paths)
                elif name != "clamav":
                    self.assertEqual({"/api/ready"}, paths)

    def test_removal_waits_for_the_drain_of_each_role(self):
        pods = self.workloads(self.render(values(direct=True)))
        # preStop sleep, drain time and thirty seconds (docs/scaling.md).
        for name, drain in (("mx", 120), ("imap", 30), ("submission", 30), ("delivery", 120), ("dispatch", 120)):
            self.assertEqual(5 + drain + 30, pods[name]["spec"]["terminationGracePeriodSeconds"], name)
        for name in ("mx", "imap", "submission", "portal"):
            first = next(iter(c for c in pods[name]["spec"]["containers"] if c["name"] == "application"))
            self.assertEqual(5, first["lifecycle"]["preStop"]["sleep"]["seconds"], name)

    def test_replicas_are_spread_and_protected_when_highly_available(self):
        objects = self.render(values(mail=True, highAvailability=True, services={"api": {"minReplicas": 2}}))
        constraints = self.of(objects, "Deployment")["api"]["spec"]["template"]["spec"]["topologySpreadConstraints"]
        self.assertEqual({"topology.kubernetes.io/zone", "kubernetes.io/hostname"},
                         {item["topologyKey"] for item in constraints})
        budgets = self.of(objects, "PodDisruptionBudget")
        self.assertEqual(1, budgets["api"]["spec"]["maxUnavailable"])
        single = self.render(values(mail=True))
        self.assertNotIn("topologySpreadConstraints",
                         self.of(single, "Deployment")["api"]["spec"]["template"]["spec"])


class ConnectionBudget(ChartTest):
    def test_the_replica_limits_must_fit_the_database(self):
        # A burstable B1ms offers 50 connections.
        self.refused(values(database={"maxConnections": 50}), "connections.*max_connections")
        self.refused(values(mail=True, services={"api": {"maxReplicas": 40}}), "api")
        self.render(values(direct=True))

    def test_the_budget_counts_maximum_replicas_one_surge_and_every_pool(self):
        document = values(database={"maxConnections": 10000}, services={
            "api": {"maxReplicas": 9}})
        notes = self.render(document)
        budget = self.of(notes, "ConfigMap")["connection-budget"]["data"]
        # 9 replicas and one more during an update, 7 capabilities of 3 connections.
        self.assertEqual("210", budget["api"])
        imap = self.of(self.render(values(mail=True, database={"maxConnections": 10000})), "ConfigMap")
        # 2 replicas and one more; two pools and the notification connection.
        self.assertEqual("21", imap["connection-budget"]["data"]["imap"])


class Jobs(ChartTest):
    def test_keys_database_and_grants_run_in_order_before_the_new_version(self):
        objects = self.render(values(mail=True))
        jobs = self.of(objects, "Job")
        self.assertEqual({"seed", "db-prepare", "db-migrate", "db-grant"}, set(jobs))
        weights = {name: int(job["metadata"]["annotations"]["helm.sh/hook-weight"]) for name, job in jobs.items()}
        self.assertEqual(["seed", "db-prepare", "db-migrate", "db-grant"], sorted(weights, key=weights.get))
        for job in jobs.values():
            self.assertEqual("pre-install,pre-upgrade", job["metadata"]["annotations"]["helm.sh/hook"])
        for name, account in self.of(objects, "ServiceAccount").items():
            if name in jobs:
                self.assertLess(int(account["metadata"]["annotations"]["helm.sh/hook-weight"]), min(weights.values()))
        owner = self.env(self.containers(jobs["db-migrate"]["spec"]["template"])["application"])
        self.assertEqual("true", owner["Administration__InitializeOnly"])
        self.assertIn("Username=rystem_owner", owner["ConnectionStrings__Postgres"])

    def test_the_seed_job_can_be_run_on_its_own(self):
        objects = self.render(values(mail=True), "--show-only", "templates/jobs.yaml", "--set", "jobs.only=seed")
        self.assertEqual({"seed"}, set(self.of(objects, "Job")))
        self.assertEqual({"seed"}, set(self.of(objects, "ServiceAccount")))
        env = self.env(self.containers(self.of(objects, "Job")["seed"]["spec"]["template"])["seed"])
        self.assertEqual("create", env["CONTENT_ENCRYPTION_KEY"])
        self.assertEqual("application.internal", env["BACKEND_TLS_HOST"])

    def grants(self, document):
        return self.of(self.render(document), "ConfigMap")["database-grants"]["data"]["grants.sql"]

    def test_grants_are_the_reviewed_role_files(self):
        sql = self.grants(values())
        for role in ROLE_FILES:
            self.assertIn(f"REVOKE ALL ON ALL TABLES IN SCHEMA rystem FROM {role};", sql)
            body = (ROOT / "deploy" / "database" / "roles" / f"{role}.sql").read_text().strip()
            self.assertIn(body, sql)
        self.assertEqual(set(CAPABILITIES.values()), set(ROLE_FILES))
        templates = (ROOT / "deploy/database/optional/email_templates.sql").read_text().strip()
        mailboxes = (ROOT / "deploy/database/optional/mx_mailboxes.sql").read_text().strip()
        self.assertNotIn(templates, sql)
        self.assertNotIn(mailboxes, sql)
        sql = self.grants(values(mail=True, features={"emailTemplates": True}))
        self.assertIn(templates, sql)
        self.assertIn(mailboxes, sql)


class ContentFilter(ChartTest):
    """Judging outgoing mail for spam and abuse (specification 015): off in the chart unless asked."""

    FILTER = {"enabled": True}
    ELSEWHERE = "https://filter.example.net"

    def filtering(self, mail=True, **overrides):
        return values(mail=mail, contentFilter={**self.FILTER, **overrides.pop("contentFilter", {})}, **overrides)

    def settings_of(self, objects):
        """What each workload is told about the filter."""
        found = {}
        for name, template in self.workloads(objects).items():
            env = {key: value for container in self.containers(template).values()
                   for key, value in self.env(container).items() if key.startswith("ContentFilter__")}
            if env:
                found[name] = env
        return found

    def test_content_is_not_judged_unless_asked(self):
        objects = self.render(values(direct=True))
        self.assertEqual({}, self.settings_of(objects))
        for kind in ("Deployment", "Service", "ConfigMap", "PodDisruptionBudget", "NetworkPolicy"):
            self.assertFalse([name for name in self.of(objects, kind) if name.startswith("rspamd")], kind)

    def test_the_filter_is_installed_and_only_the_pods_that_accept_mail_ask_it(self):
        objects = self.render(self.filtering(direct=True))
        self.assertIn("rspamd", self.of(objects, "Deployment"))
        service = self.of(objects, "Service")["rspamd"]["spec"]
        self.assertEqual("ClusterIP", service["type"])
        self.assertEqual([(11333, 11333)], [(p["port"], p["targetPort"]) for p in service["ports"]])
        expected = {"ContentFilter__Rspamd__Url": "http://rspamd:11333", "ContentFilter__Rspamd__TimeoutSeconds": "5",
                    "ContentFilter__RefuseWhenUnavailable": "false"}
        self.assertEqual({name: expected for name in ("portal", "api", "submission")}, self.settings_of(objects))
        without_mail = self.render(self.filtering(mail=False))
        self.assertEqual({"portal", "api"}, set(self.settings_of(without_mail)))
        self.assertIn("rspamd", self.of(without_mail, "Deployment"))

    def test_what_happens_when_the_filter_cannot_answer_is_a_setting(self):
        objects = self.render(self.filtering(contentFilter={"refuseWhenUnavailable": True, "timeoutSeconds": 10}))
        for name, env in self.settings_of(objects).items():
            self.assertEqual("true", env["ContentFilter__RefuseWhenUnavailable"], name)
            self.assertEqual("10", env["ContentFilter__Rspamd__TimeoutSeconds"], name)

    def test_the_filter_runs_without_privileges_and_holds_nothing(self):
        objects = self.render(self.filtering())
        template = self.workloads(objects)["rspamd"]
        spec = template["spec"]
        self.assertIs(False, spec["automountServiceAccountToken"])
        self.assertIs(True, spec["securityContext"]["runAsNonRoot"])
        self.assertNotIn("azure.workload.identity/use", template["metadata"]["labels"])
        self.assertNotIn("rystem/database", self.of(objects, "Deployment")["rspamd"]["metadata"]["labels"])
        self.assertNotIn("initContainers", spec)
        container = self.containers(template)["rspamd"]
        self.assertRegex(container["image"], r"^mailacr\.azurecr\.io/rystem/rspamd@sha256:[0-9a-f]{64}$")
        context = container["securityContext"]
        self.assertEqual((11333, True, False, ["ALL"]), (context["runAsUser"], context["readOnlyRootFilesystem"],
                                                         context["allowPrivilegeEscalation"],
                                                         context["capabilities"]["drop"]))
        for probe in ("startupProbe", "readinessProbe", "livenessProbe"):
            self.assertEqual("/ping", container[probe]["httpGet"]["path"], probe)
        self.assertIn("memory", container["resources"]["requests"])
        self.assertIn("cpu", container["resources"]["requests"])
        # The largest messages, several at once, were measured at more than 512Mi.
        self.assertEqual("1536Mi", container["resources"]["limits"]["memory"])
        mounts = {mount["mountPath"]: mount for mount in container["volumeMounts"]}
        self.assertLessEqual({"/tmp", "/var/lib/rspamd", "/var/run/rspamd", "/etc/rspamd/override.d"}, set(mounts))
        self.assertTrue(mounts["/etc/rspamd/override.d"]["readOnly"])
        for volume in spec["volumes"]:
            self.assertTrue("emptyDir" in volume or "configMap" in volume, volume["name"])

    def test_only_the_pods_that_accept_mail_reach_the_filter_and_it_reaches_nothing(self):
        policies = self.of(self.render(self.filtering(direct=True)), "NetworkPolicy")
        own = policies["rspamd"]["spec"]
        self.assertEqual(["Ingress", "Egress"], own["policyTypes"])
        self.assertEqual([], own["egress"])
        rule, = own["ingress"]
        self.assertEqual({"portal", "api", "submission"},
                         {peer["podSelector"]["matchLabels"]["app.kubernetes.io/name"] for peer in rule["from"]})
        self.assertEqual([11333], [port["port"] for port in rule["ports"]])
        reaching = {name for name, policy in policies.items() for rule in policy["spec"].get("egress", [])
                    for port in rule.get("ports", []) if port["port"] == 11333}
        self.assertEqual({"portal", "api", "submission"}, reaching)

    def test_the_filter_scales_on_cpu_and_may_be_taken_away_one_replica_at_a_time(self):
        objects = self.render(self.filtering())
        autoscaler = self.of(objects, "HorizontalPodAutoscaler")["rspamd"]["spec"]
        self.assertEqual("Deployment", autoscaler["scaleTargetRef"]["kind"])
        self.assertEqual((1, 2), (autoscaler["minReplicas"], autoscaler["maxReplicas"]))
        self.assertNotIn("replicas", self.of(objects, "Deployment")["rspamd"]["spec"])
        self.assertEqual(1, self.of(objects, "PodDisruptionBudget")["rspamd"]["spec"]["maxUnavailable"])
        fixed = self.render(self.filtering(services={"rspamd": {"autoscaling": False, "minReplicas": 2}}))
        self.assertEqual(2, self.of(fixed, "Deployment")["rspamd"]["spec"]["replicas"])
        self.assertNotIn("rspamd", self.of(fixed, "HorizontalPodAutoscaler"))

    def test_a_database_change_leaves_the_filter_running(self):
        objects = self.render(self.filtering(maintenance=True))
        self.assertEqual(1, self.of(objects, "Deployment")["rspamd"]["spec"]["replicas"])
        self.assertEqual(0, self.of(objects, "Deployment")["api"]["spec"]["replicas"])

    def test_the_score_and_the_operator_s_own_files_reach_the_filter(self):
        def files(**settings):
            objects = self.render(self.filtering(contentFilter=settings))
            annotation = self.workloads(objects)["rspamd"]["metadata"]["annotations"]["rystem/config"]
            return self.of(objects, "ConfigMap")["rspamd-overrides"]["data"], annotation

        data, first = files()
        self.assertEqual({"actions.conf": "reject = 15;\n"}, data)
        data, second = files(rejectScore=9.5, overrides={"spf.conf": "enabled = true;\n"})
        self.assertEqual({"actions.conf": "reject = 9.5;\n", "spf.conf": "enabled = true;\n"}, data)
        # Changed files replace the pods.
        self.assertNotEqual(first, second)
        data, _ = files(overrides={"actions.conf": "reject = 20;\n"})
        self.assertEqual({"actions.conf": "reject = 20;\n"}, data)

    def test_an_rspamd_elsewhere_installs_nothing(self):
        objects = self.render(self.filtering(contentFilter={"url": self.ELSEWHERE}))
        self.assertNotIn("rspamd", self.of(objects, "Deployment"))
        self.assertNotIn("rspamd", self.of(objects, "NetworkPolicy"))
        self.assertEqual({self.ELSEWHERE},
                         {env["ContentFilter__Rspamd__Url"] for env in self.settings_of(objects).values()})

    def test_a_header_the_filter_elsewhere_asks_for_comes_from_a_kubernetes_secret(self):
        header = {"name": "Password", "secret": "content-filter-header"}
        objects = self.render(self.filtering(direct=True,
                                             contentFilter={"url": self.ELSEWHERE, "secretHeader": header}))
        asking = self.settings_of(objects)
        self.assertEqual({"portal", "api", "submission"}, set(asking))
        for name in asking:
            entries = {item["name"]: item for item in
                       self.containers(self.workloads(objects)[name])["application"]["env"]}
            self.assertEqual("Password", entries["ContentFilter__Rspamd__SecretHeader__Name"]["value"], name)
            self.assertEqual({"name": "ContentFilter__Rspamd__SecretHeader__Value",
                              "valueFrom": {"secretKeyRef": {"name": "content-filter-header", "key": "value"}}},
                             entries["ContentFilter__Rspamd__SecretHeader__Value"], name)
        without = self.render(self.filtering(direct=True, contentFilter={"url": self.ELSEWHERE}))
        for env in self.settings_of(without).values():
            self.assertFalse([key for key in env if "SecretHeader" in key])

    def test_impossible_settings_of_the_filter_are_refused(self):
        self.refused(values(contentFilter={"url": self.ELSEWHERE}), "contentFilter.enabled")
        header = {"name": "Password", "secret": "content-filter-header"}
        # A secret is for an rspamd elsewhere only, and both its names are needed.
        self.refused(self.filtering(contentFilter={"secretHeader": header}), "contentFilter.url")
        for half in ({"name": "Password"}, {"secret": "content-filter-header"}):
            self.refused(self.filtering(contentFilter={"url": self.ELSEWHERE, "secretHeader": half}),
                         "secretHeader")
        for name in ("User", "host", "Content-Type", "Pass word", "a:b"):
            with self.subTest(header=name):
                self.refused(self.filtering(contentFilter={"url": self.ELSEWHERE,
                                                           "secretHeader": {**header, "name": name}}), "schema")
        self.refused(self.filtering(contentFilter={"url": self.ELSEWHERE,
                                                   "secretHeader": {**header, "value": "s3cret"}}), "schema")
        for settings in ({"url": "http://filter.example.net"}, {"url": "https://filter.example.net:8443"},
                         {"rejectScore": 0}, {"timeoutSeconds": 16}, {"enabled": "yes"}, {"reject": 5},
                         {"overrides": {"actions.conf": 1}}, {"overrides": {"../x": "y"}}):
            with self.subTest(settings=settings):
                self.refused(self.filtering(contentFilter=settings), "schema")


class Marketplace(ChartTest):
    """Selling through the Licensing Hub (specification 013): off by default, each role holds only its own part."""

    def settings(self, objects, name):
        template = self.workloads(objects)[name]
        env = self.env(self.containers(template)["application"])
        reader = self.containers(template).get("secrets")
        secrets = json.loads(self.env(reader)["SECRETS"])["env"] if reader else {}
        return ({key: value for key, value in env.items() if key.startswith("Marketplace__")},
                {key: value for key, value in secrets.items() if key.startswith("Marketplace__")},
                "ConnectionStrings__PostgresMarketplace" in env)

    def test_an_installation_does_not_sell_unless_asked(self):
        for document in (values(), values(mail=True, direct=True), values(marketplace={"enabled": False})):
            objects = self.render(document)
            for name, template in self.workloads(objects).items():
                if name.startswith("db-") or name == "seed":
                    continue
                text = json.dumps(template)
                self.assertNotIn("Marketplace", text, name)
                self.assertNotIn("marketplace", text, name)

    def test_each_role_gets_only_its_own_settings_secrets_and_connection(self):
        objects = self.render(selling(mail=True, direct=True))
        self.assertEqual(({"Marketplace__Enabled": "true", "Marketplace__WebhookKeyHeader": "X-API-Key"},
                          {"Marketplace__WebhookKey": "marketplace-webhook-key",
                           "Marketplace__SigningSecret": "marketplace-signing-secret"}, True),
                         self.settings(objects, "api"))
        self.assertEqual(({"Marketplace__Enabled": "true", "Marketplace__HubUrl": "https://hub.example.net",
                           "Marketplace__Tags__Email": "email_sent"},
                          {"Marketplace__HubApiKey": "marketplace-hub-api-key"}, True),
                         self.settings(objects, "dispatch"))
        self.assertEqual(({"Marketplace__Enabled": "true", "Marketplace__PortalUrl": "https://portal.example.com",
                           "Marketplace__Entra__ClientId": guid(9), "Marketplace__Tags__Email": "email_sent"},
                          {"Marketplace__Entra__ClientSecret": "marketplace-entra-client-secret"}, False),
                         self.settings(objects, "portal"))
        for name in ("user", "dns", "retention", "mx", "imap", "submission", "delivery"):
            self.assertEqual(({}, {}, False), self.settings(objects, name), name)
        env = self.env(self.containers(self.workloads(objects)["api"])["application"])
        self.assertIn("Username=rystem_marketplace;", env["ConnectionStrings__PostgresMarketplace"])
        self.assertEqual(IDS["PostgresMarketplace"],
                         env["DatabaseAuthentication__ManagedIdentityClientIds__PostgresMarketplace"])

    def test_the_tag_of_sent_email_is_the_same_for_the_workers_and_the_portal(self):
        objects = self.render(selling(marketplace={**MARKETPLACE, "emailTag": "mail.sent"}))
        self.assertEqual(["mail.sent", "mail.sent", None],
                         [self.settings(objects, name)[0].get("Marketplace__Tags__Email")
                          for name in ("dispatch", "portal", "api")])
        self.refused(values(marketplace={**MARKETPLACE, "emailTag": "two words"}), "emailTag")

    def test_no_secret_of_the_marketplace_is_in_a_value_of_the_release(self):
        for document in (selling(marketplace={**MARKETPLACE, "hubApiKey": "x" * 32}),
                         selling(marketplace={**MARKETPLACE, "webhookKey": "x" * 32})):
            self.refused(document, "schema")

    def test_the_hub_is_public_https_and_the_app_registration_is_named(self):
        for change, expected in ((dict(hubUrl=""), "marketplace.hubUrl"),
                                 (dict(hubUrl="http://hub.example.net"), "hubUrl"),
                                 (dict(hubUrl="https://hub.example.net:8443"), "hubUrl"),
                                 (dict(hubUrl="https://user@hub.example.net"), "hubUrl"),
                                 (dict(entraClientId=""), "marketplace.entraClientId"),
                                 (dict(entraClientId="mail"), "entraClientId"),
                                 (dict(webhookKeyHeader="X Key"), "webhookKeyHeader")):
            with self.subTest(change=change):
                self.refused(values(marketplace={**MARKETPLACE, **change}), expected)

    def test_the_workers_and_the_sign_in_may_reach_their_services(self):
        policies = self.of(self.render(selling()), "NetworkPolicy")
        for name in ("dispatch", "portal"):
            open_https = [rule for rule in policies[name]["spec"]["egress"]
                          if any(peer.get("ipBlock", {}).get("cidr") == "0.0.0.0/0" for peer in rule.get("to", []))
                          and {"protocol": "TCP", "port": 443} in rule.get("ports", [])]
            self.assertEqual(1, len(open_https), name)

    def test_the_webhook_is_served_by_the_public_edge_only(self):
        configs = self.of(self.render(selling()), "ConfigMap")
        self.assertIn("/api/marketplace/webhook", configs["api-edge"]["data"]["nginx.conf"])
        self.assertNotIn("/api/marketplace/webhook", configs["portal-edge"]["data"]["nginx.conf"])

    def test_the_extra_connections_are_budgeted(self):
        document = selling(database={"maxConnections": 10000}, services={"api": {"maxReplicas": 9}})
        budget = self.of(self.render(document), "ConfigMap")["connection-budget"]["data"]
        # 9 replicas and one more, 8 capabilities of 3 connections.
        self.assertEqual("240", budget["api"])
        # 2 replicas and one more, 5 capabilities.
        self.assertEqual("45", budget["dispatch"])
        self.render(selling(mail=True, direct=True))


class Webhooks(ChartTest):
    """Signed webhooks to customers' applications (specification 003)."""

    KEY = {"MailEvents__SecretKey": "webhook-secret-key"}

    def settings(self, objects, name):
        template = self.workloads(objects)[name]
        env = self.env(self.containers(template)["application"])
        reader = self.containers(template).get("secrets")
        secrets = json.loads(self.env(reader)["SECRETS"])["env"] if reader else {}
        return ({key: value for key, value in env.items() if key.startswith("MailEvents__")},
                {key: value for key, value in secrets.items() if key.startswith("MailEvents__")},
                "ConnectionStrings__PostgresWebhookDispatch" in env)

    def internet_ports(self, policy):
        return sorted(port["port"] for rule in policy["spec"]["egress"]
                      if any(peer.get("ipBlock", {}).get("cidr") == "0.0.0.0/0" for peer in rule.get("to", []))
                      for port in rule.get("ports", []))

    def test_an_installation_sends_no_webhooks_unless_asked(self):
        for document in (values(), values(mail=True, direct=True), values(webhooks={"enabled": False})):
            objects = self.render(document)
            self.assertNotIn("webhooks", self.of(objects, "Deployment"))
            self.assertNotIn("webhooks", self.of(objects, "NetworkPolicy"))
            for name, template in self.workloads(objects).items():
                if name.startswith("db-") or name == "seed":
                    continue
                self.assertNotIn("MailEvents", json.dumps(template), name)

    def test_the_portal_administers_and_one_worker_sends_each_with_its_own_part(self):
        objects = self.render(webhooked(mail=True, direct=True))
        own = ("api.example.com,imap.example.com,mx.example.com,portal.example.com,smtp.example.com,"
               "user.example.com")
        self.assertEqual(({"MailEvents__WebhooksEnabled": "true", "MailEvents__SecretKeyId": "azure-1",
                           "MailEvents__RefusedDestinations": own}, self.KEY, False), self.settings(objects, "portal"))
        self.assertEqual(({"MailEvents__WebhookDispatchEnabled": "true", "MailEvents__SecretKeyId": "azure-1",
                           "MailEvents__RefusedDestinations": own}, self.KEY, True), self.settings(objects, "webhooks"))
        for name in ("api", "user", "dispatch", "dns", "retention", "mx", "imap", "submission", "delivery"):
            self.assertEqual(({}, {}, False), self.settings(objects, name), name)
        env = self.env(self.containers(self.workloads(objects)["webhooks"])["application"])
        self.assertEqual("Webhooks", env["HostRuntime__Profile"])
        self.assertEqual({"ConnectionStrings__Postgres", "ConnectionStrings__PostgresTenant",
                          "ConnectionStrings__PostgresWebhookDispatch"},
                         {name for name in env if name.startswith("ConnectionStrings__")})
        self.assertIn("Username=rystem_webhook_dispatch;", env["ConnectionStrings__PostgresWebhookDispatch"])
        self.assertNotIn("EmailDkim__Enabled", env)
        self.assertNotIn("edge", self.containers(self.workloads(objects)["webhooks"]))
        self.assertNotIn("webhooks", self.of(objects, "Service"))

    def test_the_sender_reaches_https_ports_of_public_addresses_only_and_nothing_reaches_it(self):
        policies = self.of(self.render(webhooked()), "NetworkPolicy")
        self.assertEqual([443, 8443], self.internet_ports(policies["webhooks"]))
        for rule in policies["webhooks"]["spec"]["egress"]:
            for peer in rule.get("to", []):
                if peer.get("ipBlock", {}).get("cidr") == "0.0.0.0/0":
                    self.assertIn("10.0.0.0/8", peer["ipBlock"]["except"])
                    self.assertIn("168.63.129.16/32", peer["ipBlock"]["except"])
        self.assertEqual([[{"protocol": "TCP", "port": 8080}]],
                         [rule["ports"] for rule in policies["webhooks"]["spec"]["ingress"]])
        for name, policy in policies.items():
            if name not in ("webhooks", "default-deny", "cluster-dns"):
                self.assertNotIn(8443, self.internet_ports(policy), name)

    def test_both_halves_refuse_the_names_and_addresses_of_the_installation(self):
        document = webhooked(mail=True, webhooks={"enabled": True, "refusedDestinations":
                                                  ["203.0.113.1", "cluster.example.azmk8s.io", "api.example.com"]})
        objects = self.render(document)
        expected = ",".join(sorted([
            "portal.example.com", "api.example.com", "user.example.com", "mx.example.com", "imap.example.com",
            "smtp.example.com", "203.0.113.1", "cluster.example.azmk8s.io"]))
        for name in ("portal", "webhooks"):
            env = self.env(self.containers(self.workloads(objects)[name])["application"])
            self.assertEqual(expected, env["MailEvents__RefusedDestinations"], name)

    def test_the_sender_scales_on_its_own_backlog(self):
        objects = self.render(webhooked())
        scaled = {item["spec"]["scaleTargetRef"]["name"]: item for item in objects if item["kind"] == "ScaledObject"}
        metadata = scaled["webhooks"]["spec"]["triggers"][0]["metadata"]
        self.assertEqual(("rystem_webhook_backlog", "200",
                          "http://webhooks-metrics.rystem.svc.cluster.local:8080/metrics/scaling"),
                         (metadata["valueLocation"], metadata["targetValue"], metadata["url"]))
        self.assertEqual("rystem_delivery_backlog",
                         scaled["dispatch"]["spec"]["triggers"][0]["metadata"]["valueLocation"])
        env = self.env(self.containers(self.workloads(objects)["webhooks"])["application"])
        self.assertEqual("true", env["Scaling__MetricsEnabled"])

    def test_the_connections_of_the_sender_are_budgeted(self):
        document = webhooked(database={"maxConnections": 10000}, services={"webhooks": {"maxReplicas": 9}})
        budget = self.of(self.render(document), "ConfigMap")["connection-budget"]["data"]
        # 9 replicas and one more, 3 capabilities of 3 connections.
        self.assertEqual("90", budget["webhooks"])


class Certificates(ChartTest):
    def test_certificates_are_issued_by_dns_challenge_for_every_public_name(self):
        objects = self.render(values(mail=True))
        issuer = self.of(objects, "Issuer")["rystem"]["spec"]["acme"]
        self.assertEqual("operations@example.com", issuer["email"])
        solver = issuer["solvers"][0]["dns01"]
        self.assertEqual("Follow", solver["cnameStrategy"])
        self.assertEqual("example.com", solver["azureDNS"]["hostedZoneName"])
        self.assertEqual(guid(8), solver["azureDNS"]["managedIdentity"]["clientID"])
        certificates = {name: item["spec"]["dnsNames"] for name, item in self.of(objects, "Certificate").items()}
        self.assertEqual({"portal": ["portal.example.com"], "api": ["api.example.com"], "user": ["user.example.com"],
                          "mail": ["mx.example.com", "imap.example.com", "smtp.example.com"]}, certificates)
        mx = self.containers(self.workloads(objects)["mx"])["application"]
        env = self.env(mx)
        self.assertEqual("/certificates/tls.crt", env["Certificates__Hosts__0__CertificatePath"])
        mounts = {mount["mountPath"]: mount for mount in mx["volumeMounts"]}
        # A sub path would freeze the file: renewed certificates arrive through the mounted folder.
        self.assertNotIn("subPath", mounts["/certificates"])

    def test_every_certificate_asks_to_be_a_server_certificate(self):
        # The listeners refuse one without it, and only some issuers add it on their own.
        for name, certificate in self.of(self.render(values(mail=True)), "Certificate").items():
            self.assertEqual({"digital signature", "key encipherment", "server auth"},
                             set(certificate["spec"].get("usages", [])), name)

    def test_another_issuer_may_be_used(self):
        objects = self.render(values(certificates={"issuer": {"create": False},
                                                   "issuerRef": {"name": "local", "kind": "ClusterIssuer"}}))
        self.assertEqual({}, self.of(objects, "Issuer"))
        self.assertEqual("ClusterIssuer", self.of(objects, "Certificate")["api"]["spec"]["issuerRef"]["kind"])


class Attachments(ChartTest):
    """Files sent with the public API (specification 001, user stories 2 and 4)."""

    def settings(self, objects, name):
        """What the workload is told about attachments, the secrets it reads and its database capabilities."""
        template = self.workloads(objects)[name]
        env = self.env(self.containers(template)["application"])
        reader = self.containers(template).get("secrets")
        secrets = json.loads(self.env(reader)["SECRETS"])["env"] if reader else {}
        prefixes = ("EmailAttachments__", "ContentStorage__", "ContentScanner__", "EmailOutbox__Spool")
        return ({key: value for key, value in env.items() if key.startswith(prefixes)},
                set(secrets.values()) & {"content-encryption-key"},
                {key.split("__")[1] for key in env if key.startswith("ConnectionStrings__")}
                & {"PostgresEmailUpload", "PostgresContentRetention"})

    STORAGE = {"ContentStorage__Mode": "AzureManagedIdentity",
               "ContentStorage__Azure__ContainerUri": "https://mailstorage.blob.core.windows.net/mail-content",
               "ContentStorage__Azure__ManagedIdentityClientId": guid(5)}
    ENCRYPTED = {**STORAGE, "ContentStorage__Encryption__ActiveKeyId": "k1"}
    SCANNER = {"ContentScanner__Clamd__Host": "clamav"}
    # As large as the volume it is on: a pod cannot read the size of an emptyDir.
    SPOOL = {"EmailOutbox__SpoolDirectory": "/spool", "EmailOutbox__SpoolSizeMiB": "2048"}
    KEY = {"content-encryption-key"}

    def test_an_installation_takes_no_files_unless_asked(self):
        for document in (values(), values(attachments={"enabled": False, "accept": True})):
            objects = self.render(document)
            self.assertEqual({}, self.of(objects, "StatefulSet"))
            for name in ("portal", "api", "dispatch", "retention"):
                self.assertEqual(({}, set(), set()), self.settings(objects, name), name)
        # Mail alone changes nothing of the public API.
        objects = self.render(values(mail=True))
        self.assertEqual(({}, set(), set()), self.settings(objects, "api"))
        self.assertEqual(({}, set(), set()), self.settings(objects, "retention"))

    def test_attachments_bring_storage_the_scanner_and_cleanup_without_mail(self):
        objects = self.render(attaching())
        self.assertEqual(WEB, set(self.of(objects, "Deployment")))
        self.assertEqual({"clamav"}, set(self.of(objects, "StatefulSet")))
        self.assertIn("clamav", self.of(objects, "Service"))
        self.assertIn("clamav", self.of(objects, "PodDisruptionBudget"))
        self.assertEqual(({"EmailAttachments__Enabled": "true", **self.ENCRYPTED, **self.SCANNER}, self.KEY,
                          {"PostgresEmailUpload"}), self.settings(objects, "api"))
        self.assertEqual(({**self.ENCRYPTED, **self.SCANNER, **self.SPOOL}, self.KEY, set()),
                         self.settings(objects, "dispatch"))
        # Cleanup only deletes: it is given the store and no key.
        self.assertEqual((self.STORAGE, set(), {"PostgresContentRetention"}), self.settings(objects, "retention"))
        # The portal shows whether attachments and a scanner are set; it neither scans nor stores.
        self.assertEqual(({"EmailAttachments__Enabled": "true", **self.SCANNER}, set(), set()),
                         self.settings(objects, "portal"))
        dispatch = self.workloads(objects)["dispatch"]
        self.assertIn({"name": "spool", "emptyDir": {"sizeLimit": "2Gi"}}, dispatch["spec"]["volumes"])
        self.assertIn({"name": "spool", "mountPath": "/spool"},
                      self.containers(dispatch)["application"]["volumeMounts"])
        seed = self.containers(self.workloads(objects)["seed"])["seed"]
        self.assertEqual("create", self.env(seed)["CONTENT_ENCRYPTION_KEY"])
        grants = self.of(objects, "ConfigMap")["database-grants"]["data"]["grants.sql"]
        self.assertIn("TO rystem_email_upload;", grants)
        self.assertIn("TO rystem_content_retention;", grants)

    def test_refusing_new_files_keeps_what_accepted_ones_need(self):
        accepting, refusing = self.render(attaching()), self.render(attaching(attachments={"enabled": True, "accept": False}))
        for name in ("api", "portal"):
            settings, secrets, capabilities = self.settings(accepting, name)
            self.assertEqual(({**settings, "EmailAttachments__Enabled": "false"}, secrets, capabilities),
                             self.settings(refusing, name), name)
        for name in ("dispatch", "retention"):
            self.assertEqual(self.settings(accepting, name), self.settings(refusing, name), name)
        self.assertIn("clamav", self.of(refusing, "StatefulSet"))

    def test_only_the_pods_that_scan_reach_the_scanner(self):
        for document, scanning in ((attaching(), {"api", "dispatch"}),
                                   (attaching(mail=True, direct=True),
                                    {"api", "dispatch", "delivery", "mx", "imap", "submission"})):
            policies = self.of(self.render(document), "NetworkPolicy")
            clamd = [{"protocol": "TCP", "port": 3310}]
            reaching = {name for name, policy in policies.items()
                        for rule in policy["spec"].get("egress", []) if rule.get("ports") == clamd}
            self.assertEqual(scanning, reaching)
            admitted = [rule for rule in policies["clamav"]["spec"]["ingress"] if rule["ports"] == clamd]
            self.assertEqual(scanning, {peer["podSelector"]["matchLabels"]["app.kubernetes.io/name"]
                                        for rule in admitted for peer in rule["from"]})

    def test_direct_delivery_spools_and_scans_as_the_dispatcher_does(self):
        objects = self.render(attaching(direct=True))
        settings, secrets, _ = self.settings(objects, "delivery")
        self.assertEqual(({**self.ENCRYPTED, **self.SCANNER, **self.SPOOL}, self.KEY), (settings, secrets))
        self.assertIn({"name": "spool", "emptyDir": {"sizeLimit": "2Gi"}},
                      self.workloads(objects)["delivery"]["spec"]["volumes"])

    def test_the_extra_connections_are_budgeted(self):
        services = {"api": {"maxReplicas": 9}}
        budget = self.of(self.render(attaching(database={"maxConnections": 10000}, services=services)),
                         "ConfigMap")["connection-budget"]["data"]
        # 9 replicas and one more, 8 capabilities of 3 connections.
        self.assertEqual("240", budget["api"])


class TerraformContract(ChartTest):
    """infra/azure/aks/federations.json: what Terraform lets each workload be and read."""

    def test_every_workload_uses_exactly_the_identities_and_secrets_terraform_grants(self):
        for builder, switched in ((values, set()), (selling, {"marketplace"}), (webhooked, {"webhooks"}),
                                  (attaching, {"attachments"})):
            with self.subTest(switched=switched):
                self.assert_identities_match(builder(direct=True, features={"dnsProviders": ["azure_dns"]}), switched)
        with self.subTest("attachments without mail"):
            self.assert_identities_match(attaching(), {"attachments"}, mail=False)

    def assert_identities_match(self, document, switched_on, mail=True):
        model = json.loads((ROOT / "infra/azure/aks/federations.json").read_text(encoding="utf-8"))
        ids = document["azure"]["identities"]
        names = {client: f"capability:{name}" for name, client in ids["capabilities"].items()}
        names.update({client: f"secrets:{name}" for name, client in ids["secrets"].items()})
        names.update({ids[name]: name for name in ("owner", "admin", "seed", "content", "keyring", "dns")})
        flags = ({"", "mail", "direct", "dns", "zones"} if mail else {""}) | switched_on

        def granted(groups):
            return {item for flag, items in groups.items() if flag in flags for item in items}

        pods = self.workloads(self.render(document))
        # A workload of a feature that is off has no identity at all.
        expected = {name for name, groups in model["federations"].items() if granted(groups)}
        self.assertEqual(set(pods) - {"clamav"}, expected)
        for name, template in pods.items():
            if name == "clamav":
                continue
            used, read = set(), {}
            for container in self.containers(template).values():
                env = self.env(container)
                used |= {names[value] for value in env.values() if value in names}
                if "SECRETS" in env:
                    wanted = json.loads(env["SECRETS"])
                    read[names[env["AZURE_CLIENT_ID"]]] = set(wanted["env"].values()) | set(wanted["files"].values())
            self.assertEqual(granted(model["federations"][name]), used, name)
            for reader, secrets in read.items():
                self.assertEqual(granted(model["secrets"][reader]), secrets, f"{name}/{reader}")


if __name__ == "__main__":
    unittest.main()
