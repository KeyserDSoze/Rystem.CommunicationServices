"""Static checks of the local stack: per-run secrets, loopback only, private files."""
import ipaddress
import json
import shutil
import socket
import stat
import subprocess
import tempfile
import unittest
from pathlib import Path

import stack


class Secrets(unittest.TestCase):
    def test_every_run_generates_its_own_secrets(self):
        first, second = stack.new_secrets(), stack.new_secrets()
        self.assertEqual(first.keys(), second.keys())
        for name in first:
            self.assertNotEqual(first[name], second[name], name)
            self.assertGreaterEqual(len(first[name]), 20, name)
        self.assertEqual(len(first), len(set(first.values())))

    def test_every_provisioned_role_has_a_password(self):
        names = stack.new_secrets()
        for role in ["rystem_owner", *(path.stem for path in (stack.ROOT / "deploy/database/roles").glob("*.sql"))]:
            self.assertIn(role.upper() + "_PASSWORD", names)


class Files(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)

    def test_the_state_folder_and_its_secrets_are_private(self):
        state = self.folder / "state"
        stack.create_state(state)
        stack.write_private(state / "env", "A=b\n")
        self.assertEqual(0o700, stat.S_IMODE(state.stat().st_mode))
        self.assertEqual(0o600, stat.S_IMODE((state / "env").stat().st_mode))

    def test_an_existing_state_folder_is_never_reused(self):
        (self.folder / "kept").write_text("x")
        with self.assertRaises(stack.StackError):
            stack.create_state(self.folder)
        self.assertEqual("x", (self.folder / "kept").read_text())

    def test_the_real_edge_configurations_are_renamed_and_nothing_else(self):
        for source, name in (("admin-nginx.conf", "admin.example.test"), ("nginx.conf", "mail.example.test"),
                             ("user-nginx.conf", "user.example.test")):
            original = (stack.ROOT / "deploy/nginx" / source).read_text()
            renamed = stack.rename_edge(original, name, "rystem.localhost")
            self.assertEqual(2, renamed.count("rystem.localhost"))
            self.assertEqual(original, renamed.replace("rystem.localhost", name))

    def test_an_unexpected_edge_configuration_is_refused(self):
        with self.assertRaises(stack.StackError):
            stack.rename_edge("server_name other.test;", "admin.example.test", "rystem.localhost")


class Choices(unittest.TestCase):
    def test_a_busy_port_is_not_chosen(self):
        with socket.socket() as busy:
            busy.bind(("127.0.0.1", 0))
            busy.listen()
            taken = busy.getsockname()[1]
            self.assertNotEqual(taken, stack.free_port(taken, set()))

    def test_ports_already_picked_are_not_chosen_again(self):
        first = stack.free_port(0, set())
        self.assertNotEqual(first, stack.free_port(first, {first}))

    def test_the_network_avoids_the_ones_in_use(self):
        chosen = stack.free_subnet(["10.213.0.0/24", "10.213.1.0/24", "172.17.0.0/16"])
        self.assertEqual("10.213.2", chosen)
        with self.assertRaises(stack.StackError):
            stack.free_subnet(["10.0.0.0/8"])


@unittest.skipUnless(shutil.which("docker"), "Docker is required to resolve the Compose file.")
class Compose(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        folder = tempfile.TemporaryDirectory()
        cls.addClassCleanup(folder.cleanup)
        cls.secrets = stack.new_secrets()
        environment = stack.environment(Path(folder.name), cls.secrets,
            {"admin": 9443, "api": 9444, "mail": 9445, "receiver": 9446, "imap": 9993, "smtps": 9465, "submission": 9587,
             "user": 9448, "idp": 9449, "hub": 9450, "hooks": 9451},
            "10.213.0", "rystem.localhost")
        env = Path(folder.name) / "env"
        env.write_text("".join(f"{key}={value}\n" for key, value in environment.items()))
        output = subprocess.run(["docker", "compose", "--env-file", str(env), "-f", str(stack.COMPOSE),
            "--profile", "tools", "config", "--format", "json"], capture_output=True, text=True)
        if output.returncode:
            raise AssertionError(output.stderr)
        configuration = json.loads(output.stdout)
        cls.services, cls.networks = configuration["services"], configuration["networks"]

    def test_an_address_docker_chooses_is_never_one_a_service_was_given(self):
        # A service that runs only now and then must find its address free.
        [ipam] = self.networks["stack"]["ipam"]["config"]
        chosen = ipaddress.ip_network(ipam["ip_range"])
        given = [service["networks"]["stack"]["ipv4_address"] for service in self.services.values()
                 if (service.get("networks", {}).get("stack") or {}).get("ipv4_address")]
        self.assertIn("10.213.0.17", given)
        self.assertEqual([], [address for address in given if ipaddress.ip_address(address) in chosen])

    def test_ports_are_published_on_loopback_only(self):
        published = {name: [port["host_ip"] for port in service.get("ports", [])] for name, service in self.services.items()}
        self.assertEqual({"admin-portal", "email-edge", "mailpit", "receiver", "imap", "submission", "user-edge", "idp", "hub",
                          "hooks"},
                         {name for name, ports in published.items() if ports})
        self.assertEqual({"127.0.0.1"}, {ip for ports in published.values() for ip in ports})

    def test_no_secret_is_written_in_the_file(self):
        text = stack.COMPOSE.read_text()
        for line in text.splitlines():
            if any(word in line.upper() for word in ("PASSWORD=", "PASSWORD:", "KEYBASE64:", "_AUTH:")):
                self.assertIn("${", line, line.strip())

    def test_the_application_runs_as_production_with_the_second_factor(self):
        settings = self.services["application"]["environment"]
        self.assertEqual("Production", settings["ASPNETCORE_ENVIRONMENT"])
        self.assertNotIn("Administration__RequireMfa", settings)
        self.assertNotIn("Administration__InitialPassword", settings)
        self.assertNotIn("Administration__AllowDevelopmentDefaults", settings)

    def test_relay_passwords_have_their_own_encryption_key(self):
        settings = self.services["application"]["environment"]
        self.assertTrue(settings["EmailDelivery__CredentialKeyId"])
        self.assertEqual(self.secrets["CREDENTIAL_KEY"], settings["EmailDelivery__CredentialKey"])
        self.assertNotEqual(settings["EmailDkim__WrappingKeyBase64"], settings["EmailDelivery__CredentialKey"])
        # The capture server is on the stack's private network.
        self.assertEqual("true", settings["EmailDelivery__AllowPrivatePlatformRelay"])

    def test_serving_processes_never_get_the_owner_or_administrator_password(self):
        for name in ("application", "admin-portal", "email-edge", "dns", "azure-dns-simulator", "mailpit", "verify",
                     "delivery", "receiver", "egress", "mx", "bouncer", "sender", "imap", "submission", "client",
                     "user-edge", "idp", "hub", "hooks"):
            values = json.dumps(self.services[name].get("environment", {}))
            for secret in ("RYSTEM_OWNER_PASSWORD", "POSTGRES_PASSWORD", "INITIAL_PASSWORD"):
                self.assertNotIn(self.secrets[secret], values, name)

    def test_long_running_services_are_hardened(self):
        for name in ("application", "admin-portal", "email-edge", "dns", "azure-dns-simulator", "verify", "delivery",
                     "egress", "mx", "bouncer", "sender", "imap", "submission", "client", "user-edge", "idp", "hub",
                     "webhooks", "hooks"):
            service = self.services[name]
            self.assertEqual(["ALL"], service["cap_drop"], name)
            self.assertTrue(service["read_only"], name)

    def test_webhooks_reach_a_lab_application_through_a_dispatcher_of_its_own(self):
        application = self.services["application"]["environment"]
        self.assertEqual(("true", self.secrets["WEBHOOK_KEY"]),
                         (application["MailEvents__WebhooksEnabled"], application["MailEvents__SecretKey"]))
        self.assertNotIn(application["MailEvents__SecretKey"],
                         (application["EmailDkim__WrappingKeyBase64"], application["EmailDelivery__CredentialKey"]))
        # The application, in Production, neither sends webhooks nor reaches private destinations.
        for name in ("MailEvents__WebhookDispatchEnabled", "MailEvents__LabAllowPrivateDestinations"):
            self.assertNotIn(name, application)
        dispatcher = self.services["webhooks"]
        settings = dispatcher["environment"]
        self.assertEqual(self.services["application"]["image"], dispatcher["image"])
        # Private destinations are a test-only setting that the host refuses in Production.
        self.assertEqual(("Testing", "true", "true"), (settings["ASPNETCORE_ENVIRONMENT"],
            settings["MailEvents__WebhookDispatchEnabled"], settings["MailEvents__LabAllowPrivateDestinations"]))
        for name in ("MailEvents__SecretKeyId", "MailEvents__SecretKey"):
            self.assertEqual(application[name], settings[name], name)
        self.assertNotIn("MailEvents__WebhooksEnabled", settings)
        self.assertIn("Username=rystem_webhook_dispatch;", settings["ConnectionStrings__PostgresWebhookDispatch"])
        self.assertEqual("/tls/ca.crt", settings["SSL_CERT_FILE"])
        self.assertFalse(dispatcher.get("ports"))
        # The lab application: only the dispatcher knows where its name leads, so the application accepts the name
        # as one it cannot check yet, and refuses every other private address.
        lab = self.services["hooks"]
        self.assertEqual("10.213.0.19", lab["networks"]["stack"]["ipv4_address"])
        self.assertFalse(lab["networks"]["stack"].get("aliases"))
        self.assertIn("hooks.rystem.test=10.213.0.19", [x.replace(":", "=", 1) for x in dispatcher["extra_hosts"]])
        self.assertFalse(self.services["application"].get("extra_hosts"))
        self.assertIn("/tools/verify-signature.py", [volume["target"] for volume in lab["volumes"]])
        self.assertFalse([key for key in lab.get("environment", {}) if "KEY" in key or "SECRET" in key])

    def test_the_delivery_host_delivers_only_to_the_local_receiver(self):
        delivery = self.services["delivery"]
        settings = delivery["environment"]
        self.assertEqual("mailhost", delivery["build"]["target"])
        # Private destinations are a test-only setting that the host refuses in Production.
        self.assertEqual("Testing", settings["ASPNETCORE_ENVIRONMENT"])
        self.assertEqual("true", settings["EmailDelivery__LabAllowPrivateDestinations"])
        self.assertEqual("direct", settings["EmailDelivery__Kinds"])
        self.assertEqual("10.213.0.13", settings["EmailDns__ResolverAddress"])
        self.assertEqual("10.213.0.14", settings["EmailDelivery__LocalAddresses"])
        self.assertFalse(delivery.get("ports"))
        self.assertIn("Username=rystem_delivery;", settings["ConnectionStrings__PostgresDelivery"])
        self.assertIn("Username=rystem_signing;", settings["ConnectionStrings__PostgresDkimSigning"])
        self.assertNotIn("ConnectionStrings__Postgres", settings)
        self.assertEqual("10.213.0.15", self.services["receiver"]["networks"]["stack"]["ipv4_address"])
        application = self.services["application"]["environment"]
        self.assertFalse([key for key in application if key.startswith("EmailDelivery__Lab")])

    def test_the_bounce_listener_runs_as_it_would_in_production_and_is_not_published(self):
        listener = self.services["mx"]
        settings = listener["environment"]
        self.assertEqual(self.services["delivery"]["image"], listener["image"])
        self.assertEqual("Production", settings["ASPNETCORE_ENVIRONMENT"])
        self.assertEqual(("mx", "true", "Full"),
                         (settings["MailHost__Role"], settings["Mx__Enabled"], settings["Mx__Mode"]))
        self.assertEqual("Mx", settings["Certificates__Hosts__0__Usages"])
        self.assertIn("Username=rystem_mx;", settings["ConnectionStrings__PostgresMx"])
        self.assertEqual(["ConnectionStrings__PostgresMx"], [key for key in settings if key.startswith("ConnectionStrings")])
        self.assertIn("--health-probe", listener["healthcheck"]["test"])
        self.assertFalse(listener.get("ports"))
        self.assertEqual("10.213.0.16", listener["networks"]["stack"]["ipv4_address"])
        self.assertEqual(["tools"], self.services["bouncer"]["profiles"])

    def test_mail_is_received_for_mailboxes_and_kept_encrypted(self):
        application, listener = self.services["application"], self.services["mx"]
        for service in (application, listener):
            settings = service["environment"]
            self.assertEqual(("Local", "/content", "true"), (settings["ContentStorage__Mode"],
                settings["ContentStorage__Local__Path"], settings["ContentStorage__Local__AllowInProduction"]))
            self.assertEqual(self.secrets["CONTENT_KEY"], settings["ContentStorage__Encryption__Keys__local"])
            self.assertIn("/content", [volume["target"] for volume in service["volumes"]])
        settings = application["environment"]
        self.assertEqual(("true", "true", "mx.rystem-e2e-bounce.org"), (settings["Mail__Enabled"],
            settings["Mail__MaintenanceEnabled"], settings["MailPlatform__MxHostName"]))
        self.assertIn("Username=rystem_mail_maintenance;", settings["ConnectionStrings__PostgresMailMaintenance"])
        self.assertEqual("10.213.0.13", listener["environment"]["EmailDns__ResolverAddress"])
        # No virus scanner runs here: the stack shows what happens without one.
        self.assertFalse([key for key in listener["environment"] if key.startswith("ContentScanner")])
        self.assertEqual("true", self.services["provision"]["environment"]["RYSTEM_INBOUND_MAIL"])
        self.assertEqual(["tools"], self.services["sender"]["profiles"])
        self.assertEqual("10.213.0.17", self.services["sender"]["networks"]["stack"]["ipv4_address"])

    def test_mail_programs_connect_over_tls_to_their_own_restricted_hosts(self):
        for name, role, usage, host in (("imap", "imap", "Imap", "imap.rystem-e2e-bounce.org"),
                                        ("submission", "submission", "Submission", "smtp.rystem-e2e-bounce.org")):
            service = self.services[name]
            settings = service["environment"]
            self.assertEqual(self.services["delivery"]["image"], service["image"], name)
            self.assertEqual(("Production", role, "true"), (settings["ASPNETCORE_ENVIRONMENT"],
                settings["MailHost__Role"], settings[usage + "__Enabled"]), name)
            self.assertEqual((usage, host), (settings["Certificates__Hosts__0__Usages"],
                settings["Certificates__Hosts__0__HostName"]), name)
            self.assertIn("Username=rystem_mail_auth;", settings["ConnectionStrings__PostgresMailAuth"], name)
            self.assertIn("--health-probe", service["healthcheck"]["test"], name)
            self.assertIn(host, service["networks"]["stack"]["aliases"], name)
        settings = self.services["imap"]["environment"]
        self.assertIn("Username=rystem_mail_access;", settings["ConnectionStrings__PostgresMailAccess"])
        submission = self.services["submission"]["environment"]
        self.assertIn("Username=rystem_mail_submit;", submission["ConnectionStrings__PostgresMailSubmit"])
        # Submission queues mail and reads no mailbox.
        self.assertNotIn("ConnectionStrings__PostgresMailAccess", submission)
        # The delivery host reads what was submitted to send it.
        delivery = self.services["delivery"]
        self.assertEqual(self.secrets["CONTENT_KEY"], delivery["environment"]["ContentStorage__Encryption__Keys__local"])
        self.assertIn("/content", [volume["target"] for volume in delivery["volumes"]])
        for name in ("RYSTEM_MAIL_AUTH_PASSWORD", "RYSTEM_MAIL_SUBMIT_PASSWORD"):
            self.assertEqual(self.secrets[name], self.services["provision"]["environment"][name])
        self.assertEqual({9930}, {port["target"] for port in self.services["imap"]["ports"]})
        self.assertEqual({4650, 5870}, {port["target"] for port in self.services["submission"]["ports"]})
        application = self.services["application"]["environment"]
        self.assertEqual(("imap.rystem-e2e-bounce.org", "smtp.rystem-e2e-bounce.org"),
                         (application["MailPlatform__ImapHostName"], application["MailPlatform__SubmissionHostName"]))
        self.assertEqual(["tools"], self.services["client"]["profiles"])

    def test_the_mail_settings_page_has_its_own_edge_and_restricted_role(self):
        edge = self.services["user-edge"]
        self.assertEqual([("10.213.0.18", ["/etc/nginx/nginx.conf", "/etc/nginx/user-proxy.conf"])],
                         [(edge["networks"]["stack"]["ipv4_address"],
                           [x["target"] for x in edge["volumes"] if x["target"].startswith("/etc/")])])
        application = self.services["application"]["environment"]
        self.assertEqual(("true", "https://my.rystem.localhost:9448", "10.213.0.18"), (application["MailUser__Enabled"],
            application["MailUser__PublicUrl"], application["MailUser__TrustedProxyAddress"]))
        self.assertIn("Username=rystem_mail_user;", application["ConnectionStrings__PostgresMailUser"])
        self.assertEqual(self.secrets["RYSTEM_MAIL_USER_PASSWORD"],
                         self.services["provision"]["environment"]["RYSTEM_MAIL_USER_PASSWORD"])

    def test_the_identity_provider_is_the_stack_s_own_and_named_to_the_platform(self):
        provider = self.services["idp"]
        self.assertIn("id.rystem-e2e-bounce.org", provider["networks"]["stack"]["aliases"])
        self.assertIn("https://id.rystem-e2e-bounce.org:8443", provider["command"])
        # A private address is reached only because the operator names it.
        for name in ("application", "imap", "submission"):
            settings = self.services[name]["environment"]
            self.assertEqual("id.rystem-e2e-bounce.org", settings["MailIdentity__AllowedPrivateHosts__0"], name)
        for name in ("imap", "submission"):
            self.assertEqual("/tls/ca.crt", self.services[name]["environment"]["SSL_CERT_FILE"], name)

    def test_every_role_is_provisioned_with_the_password_of_the_run(self):
        provision = self.services["provision"]["environment"]
        for role in (path.stem for path in (stack.ROOT / "deploy/database/roles").glob("*.sql")):
            name = role.upper() + "_PASSWORD"
            self.assertEqual(self.secrets[name], provision.get(name), name)

    def test_the_stack_sells_through_a_stand_in_hub_and_identity_provider(self):
        application, hub = self.services["application"]["environment"], self.services["hub"]
        self.assertEqual(("true", "https://hub.rystem-e2e-bounce.org:8443", "https://rystem.localhost:9443"),
                         (application["Marketplace__Enabled"], application["Marketplace__HubUrl"],
                          application["Marketplace__PortalUrl"]))
        self.assertIn("hub.rystem-e2e-bounce.org", hub["networks"]["stack"]["aliases"])
        for mine, theirs in (("Marketplace__HubApiKey", "HUB_API_KEY"), ("Marketplace__WebhookKey", "HUB_WEBHOOK_KEY"),
                             ("Marketplace__SigningSecret", "HUB_SIGNING_SECRET")):
            self.assertEqual(self.secrets[theirs], application[mine], mine)
            self.assertEqual(self.secrets[theirs], hub["environment"][theirs], theirs)
        self.assertIn("Username=rystem_marketplace;", application["ConnectionStrings__PostgresMarketplace"])
        # Webhooks arrive at the public edge, under its public name.
        self.assertIn("rystem.localhost", hub["command"])
        self.assertIn("email-edge", hub["command"])
        self.assertEqual("https://id.rystem-e2e-bounce.org:8443/{tenantid}/v2.0",
                         application["Marketplace__Entra__Issuer"])
        for name in ("Marketplace__Entra__AuthorizationEndpoint", "Marketplace__Entra__TokenEndpoint"):
            self.assertTrue(application[name].startswith("https://id.rystem-e2e-bounce.org:8443/organizations/"), name)
        self.assertEqual("id.rystem-e2e-bounce.org", application["Marketplace__Entra__AllowedPrivateHosts__0"])
        self.assertEqual(application["Marketplace__Entra__ClientSecret"],
                         self.services["idp"]["environment"]["ENTRA_CLIENT_SECRET"])

    def test_the_simulated_dns_provider_exists_only_in_this_stack(self):
        application = self.services["application"]
        self.assertEqual("true", application["build"]["args"]["SIMULATED_PROVIDERS"])
        self.assertEqual("http://azure-dns-simulator:8080",
                         application["environment"]["EmailDns__Provisioning__AzureDns__SimulatorUrl"])
        self.assertIn("ARG SIMULATED_PROVIDERS=false", (stack.ROOT / "deploy/Dockerfile").read_text())
        others = [path for path in (*(stack.ROOT / "deploy").rglob("*"), *(stack.ROOT / "infra").rglob("*.tf"))
                  if path.is_file() and path != stack.COMPOSE and path.name != "Dockerfile"]
        for path in others:
            text = path.read_text(errors="ignore")
            self.assertNotIn("SIMULATED_PROVIDERS", text, path)
            self.assertNotIn("SimulatorUrl", text, path)


class DeliveryHostCompose(unittest.TestCase):
    """deploy/compose.delivery.yml: the direct delivery host an operator runs on a server of its own."""

    @classmethod
    def setUpClass(cls):
        folder = tempfile.TemporaryDirectory()
        cls.addClassCleanup(folder.cleanup)
        runtime = Path(folder.name) / "delivery.env"
        runtime.write_text("")
        env = Path(folder.name) / "paths.env"
        env.write_text(f"RYSTEM_MAILHOST_IMAGE=example.invalid/mailhost:reviewed\nRYSTEM_DELIVERY_ENV={runtime}\n"
            "RYSTEM_EGRESS_CHECK_URL=https://echo.example.invalid/ip\n")
        output = subprocess.run(["docker", "compose", "--env-file", str(env), "-f",
            str(stack.ROOT / "deploy/compose.delivery.yml"), "config", "--format", "json"], capture_output=True, text=True)
        if output.returncode:
            raise AssertionError(output.stderr)
        cls.services = json.loads(output.stdout)["services"]

    def test_the_host_is_hardened_and_never_in_a_lab_mode(self):
        [(name, service)] = self.services.items()
        self.assertEqual("delivery", name)
        self.assertEqual(["ALL"], service["cap_drop"])
        self.assertTrue(service["read_only"])
        self.assertEqual("host", service["network_mode"])
        # Attempts in flight finish before the process is stopped.
        self.assertEqual("2m30s", service["stop_grace_period"])
        # Messages submitted by mail programs are read from the shared content store.
        self.assertIn("/content", [volume["target"] for volume in service["volumes"]])
        settings = service["environment"]
        self.assertEqual("Production", settings["ASPNETCORE_ENVIRONMENT"])
        self.assertEqual("delivery", settings["MailHost__Role"])
        self.assertEqual("direct", settings["EmailDelivery__Kinds"])
        self.assertTrue(settings["ASPNETCORE_URLS"].startswith("http://127.0.0.1:"))
        # Without it the public address is never verified and direct delivery cannot be enabled.
        self.assertEqual("https://echo.example.invalid/ip", settings["EmailDelivery__EgressCheckUrl"])
        text = (stack.ROOT / "deploy/compose.delivery.yml").read_text()
        self.assertNotIn("EmailDelivery__Lab", text)


class BounceListenerCompose(unittest.TestCase):
    """deploy/compose.mx.yml: the bounce listener an operator runs."""

    @classmethod
    def setUpClass(cls):
        folder = tempfile.TemporaryDirectory()
        cls.addClassCleanup(folder.cleanup)
        runtime = Path(folder.name) / "mx.env"
        runtime.write_text("")
        env = Path(folder.name) / "paths.env"
        env.write_text(f"RYSTEM_MAILHOST_IMAGE=example.invalid/mailhost:reviewed\nRYSTEM_MX_ENV={runtime}\n"
            f"RYSTEM_MX_CERTIFICATES={folder.name}\nRYSTEM_MX_HOSTNAME=mx.example.invalid\n")
        output = subprocess.run(["docker", "compose", "--env-file", str(env), "-f",
            str(stack.ROOT / "deploy/compose.mx.yml"), "config", "--format", "json"], capture_output=True, text=True)
        if output.returncode:
            raise AssertionError(output.stderr)
        cls.services = json.loads(output.stdout)["services"]

    def test_only_the_mail_port_is_published_and_the_listener_is_hardened(self):
        [(name, service)] = self.services.items()
        self.assertEqual("mx", name)
        self.assertEqual(["ALL"], service["cap_drop"])
        self.assertTrue(service["read_only"])
        self.assertEqual([("25", 2525)], [(port["published"], port["target"]) for port in service["ports"]])
        self.assertEqual("2m30s", service["stop_grace_period"])
        # A listener anyone can reach comes back by itself; it holds no state.
        self.assertEqual("unless-stopped", service["restart"])
        self.assertTrue(service["mem_limit"])
        self.assertIn("--health-probe", service["healthcheck"]["test"])
        [certificates] = service["volumes"]
        self.assertTrue(certificates["read_only"])
        settings = service["environment"]
        self.assertEqual("Production", settings["ASPNETCORE_ENVIRONMENT"])
        self.assertEqual(("mx", "FeedbackOnly", "mx.example.invalid"),
                         (settings["MailHost__Role"], settings["Mx__Mode"], settings["MailPlatform__MxHostName"]))


class MailProgramHostsCompose(unittest.TestCase):
    """deploy/compose.mail.yml: the IMAP and submission hosts an operator runs."""

    @classmethod
    def setUpClass(cls):
        folder = tempfile.TemporaryDirectory()
        cls.addClassCleanup(folder.cleanup)
        for name in ("imap.env", "submission.env"):
            (Path(folder.name) / name).write_text("")
        env = Path(folder.name) / "paths.env"
        env.write_text(f"RYSTEM_MAILHOST_IMAGE=example.invalid/mailhost:reviewed\n"
            f"RYSTEM_IMAP_ENV={folder.name}/imap.env\nRYSTEM_SUBMISSION_ENV={folder.name}/submission.env\n"
            f"RYSTEM_MAIL_CERTIFICATES={folder.name}\nRYSTEM_IMAP_HOSTNAME=imap.example.invalid\n"
            "RYSTEM_SUBMISSION_HOSTNAME=smtp.example.invalid\n")
        output = subprocess.run(["docker", "compose", "--env-file", str(env), "-f",
            str(stack.ROOT / "deploy/compose.mail.yml"), "config", "--format", "json"], capture_output=True, text=True)
        if output.returncode:
            raise AssertionError(output.stderr)
        cls.services = json.loads(output.stdout)["services"]

    def test_only_the_tls_mail_ports_are_published_and_the_hosts_are_hardened(self):
        self.assertEqual(["imap", "submission"], sorted(self.services))
        for name, role, usage, host, ports in (
                ("imap", "imap", "Imap", "imap.example.invalid", [("993", 9930)]),
                ("submission", "submission", "Submission", "smtp.example.invalid", [("465", 4650), ("587", 5870)])):
            service = self.services[name]
            self.assertEqual(["ALL"], service["cap_drop"], name)
            self.assertTrue(service["read_only"], name)
            self.assertEqual(ports, sorted((port["published"], port["target"]) for port in service["ports"]), name)
            self.assertEqual("unless-stopped", service["restart"], name)
            self.assertTrue(service["mem_limit"], name)
            self.assertIn("--health-probe", service["healthcheck"]["test"], name)
            self.assertEqual("1m30s", service["stop_grace_period"], name)
            certificates = [volume for volume in service["volumes"] if volume["target"] == "/certificates"]
            self.assertTrue(certificates[0]["read_only"], name)
            settings = service["environment"]
            self.assertEqual(("Production", role, "true", usage, host), (settings["ASPNETCORE_ENVIRONMENT"],
                settings["MailHost__Role"], settings[usage + "__Enabled"], settings["Certificates__Hosts__0__Usages"],
                settings["Certificates__Hosts__0__HostName"]), name)
            # Database logins and encryption keys come from the operator's private file, never from this one.
            self.assertFalse([key for key in settings if key.startswith("ConnectionStrings") or "Key" in key
                              and not key.endswith("KeyPath")], name)


class SharedContentCompose(unittest.TestCase):
    """deploy/compose.content.yml: the application sends what mail programs submitted, so it needs the same
    content folder as the mail hosts."""

    def test_the_application_and_the_mail_hosts_use_one_folder(self):
        with tempfile.TemporaryDirectory() as folder:
            content = Path(folder) / "content"
            content.mkdir()
            for name in ("runtime.env", "imap.env", "submission.env", "delivery.env"):
                (Path(folder) / name).write_text("")
            values = {"RYSTEM_APPLICATION_IMAGE": "example.invalid/application:reviewed",
                      "RYSTEM_COLLECTOR_IMAGE": "example.invalid/collector:reviewed",
                      "RYSTEM_MAILHOST_IMAGE": "example.invalid/mailhost:reviewed", "RYSTEM_CONTENT_DIR": content,
                      "RYSTEM_RUNTIME_ENV": f"{folder}/runtime.env", "RYSTEM_IMAP_ENV": f"{folder}/imap.env",
                      "RYSTEM_SUBMISSION_ENV": f"{folder}/submission.env",
                      "RYSTEM_DELIVERY_ENV": f"{folder}/delivery.env", "RYSTEM_MAIL_CERTIFICATES": folder,
                      "RYSTEM_IMAP_HOSTNAME": "imap.example.invalid",
                      "RYSTEM_SUBMISSION_HOSTNAME": "smtp.example.invalid",
                      "RYSTEM_EGRESS_CHECK_URL": "https://echo.example.invalid/ip"}
            for name in ("TLS", "APP_STATE", "SOCKET", "SPOOL", "LEDGER", "INBOX", "KEYS"):
                values[f"RYSTEM_{name}_DIR"] = folder
            values.update(RYSTEM_COLLECTOR_ID="synthetic", RYSTEM_DSN_RETURN_PATH="feedback@example.invalid")
            env = Path(folder) / "paths.env"
            env.write_text("".join(f"{key}={value}\n" for key, value in values.items()))
            for files, names in ((("compose.yml", "compose.content.yml"), ["application"]),
                                 (("compose.mail.yml",), ["imap", "submission"]),
                                 (("compose.delivery.yml",), ["delivery"])):
                command = ["docker", "compose", "--env-file", str(env)]
                for file in files:
                    command += ["-f", str(stack.ROOT / "deploy" / file)]
                output = subprocess.run([*command, "config", "--format", "json"], capture_output=True, text=True)
                self.assertEqual(0, output.returncode, output.stderr)
                services = json.loads(output.stdout)["services"]
                for name in names:
                    [mounted] = [volume for volume in services[name]["volumes"] if volume["target"] == "/content"]
                    self.assertEqual(("bind", str(content)), (mounted["type"], mounted["source"]), name)


if __name__ == "__main__":
    unittest.main()
