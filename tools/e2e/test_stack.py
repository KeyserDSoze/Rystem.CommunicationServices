"""Static checks of the local stack: per-run secrets, loopback only, private files."""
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
        for source, name in (("admin-nginx.conf", "admin.example.test"), ("nginx.conf", "mail.example.test")):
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
            {"admin": 9443, "api": 9444, "mail": 9445}, "10.213.0", "rystem.localhost")
        env = Path(folder.name) / "env"
        env.write_text("".join(f"{key}={value}\n" for key, value in environment.items()))
        output = subprocess.run(["docker", "compose", "--env-file", str(env), "-f", str(stack.COMPOSE),
            "--profile", "tools", "config", "--format", "json"], capture_output=True, text=True)
        if output.returncode:
            raise AssertionError(output.stderr)
        cls.services = json.loads(output.stdout)["services"]

    def test_ports_are_published_on_loopback_only(self):
        published = {name: [port["host_ip"] for port in service.get("ports", [])] for name, service in self.services.items()}
        self.assertEqual({"admin-portal", "email-edge", "mailpit"}, {name for name, ports in published.items() if ports})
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
        for name in ("application", "admin-portal", "email-edge", "dns", "azure-dns-simulator", "mailpit", "verify"):
            values = json.dumps(self.services[name].get("environment", {}))
            for secret in ("RYSTEM_OWNER_PASSWORD", "POSTGRES_PASSWORD", "INITIAL_PASSWORD"):
                self.assertNotIn(self.secrets[secret], values, name)

    def test_long_running_services_are_hardened(self):
        for name in ("application", "admin-portal", "email-edge", "dns", "azure-dns-simulator", "verify"):
            service = self.services[name]
            self.assertEqual(["ALL"], service["cap_drop"], name)
            self.assertTrue(service["read_only"], name)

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


if __name__ == "__main__":
    unittest.main()
