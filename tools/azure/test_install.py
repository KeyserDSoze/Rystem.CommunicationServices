"""Offline tests of the one-command installer; Azure, Terraform and Docker are simulated."""
import contextlib
import io
import json
from pathlib import Path
import tempfile
import unittest

import install

ROOT = Path(__file__).resolve().parents[2]
SUBSCRIPTION = "11111111-1111-4111-8111-111111111111"
VAULT_ID = f"/subscriptions/{SUBSCRIPTION}/resourceGroups/mail-rg/providers/Microsoft.KeyVault/vaults/mail-kv"
PASSWORD = "correct-horse-battery-staple-unique"


class FakeAzure:
    """Records every command and keeps just enough state to answer like Azure and Terraform."""

    def __init__(self, deployment=None):
        self.calls = []
        self.deployment = deployment
        self.secrets = set()
        self.images = set()
        self.applies = []
        self.job_results = {}
        self.password_bodies = []
        self.body_files = []
        self.hostnames = []
        self.custom_domain = None
        self.changes = ""

    def __call__(self, args, cwd=None, capture=True):
        self.calls.append(list(args))
        line = " ".join(args)
        if line.startswith("git "):
            if "rev-parse" in args:
                return "abc123abc123"
            return self.changes
        if args[0] == "terraform":
            return self.terraform(args)
        if line.startswith("az account show"):
            return SUBSCRIPTION
        if line.startswith("az rest"):
            return self.rest(args)
        if line.startswith("az acr repository show"):
            image = args[args.index("--image") + 1]
            if image not in self.images:
                raise install.CommandError("az", "manifest unknown: not found")
            return "sha256:" + f"{sorted(self.images).index(image) + 1}" * 64
        if line.startswith("az acr build"):
            self.images.add(args[args.index("--image") + 1])
            return ""
        if line.startswith("docker push"):
            self.images.add(args[-1].split("/", 1)[1])
            return ""
        if line.startswith("az containerapp job start"):
            name = args[args.index("--name") + 1]
            if name.endswith("-seed"):
                self.secrets.update(install.SECRETS)
            return f"{name}-run"
        if line.startswith("az containerapp job execution show"):
            name = args[args.index("--name") + 1]
            results = self.job_results.get(name)
            return results.pop(0) if results else "Succeeded"
        if line.startswith("az containerapp hostname list"):
            return json.dumps(self.hostnames)
        return ""

    def terraform(self, args):
        if "output" in args:
            outputs = {
                "resource_group_name": "mail-rg",
                "registry": {"name": "mailacr", "login_server": "mailacr.azurecr.io"},
                "vault_id": VAULT_ID,
                "deployment": self.deployment or {"images": None, "app_release": None},
                "portal_url": "https://portal.example",
                "api_url": "https://api.example",
                "api_custom_domain": self.custom_domain,
            }
            return json.dumps({name: {"value": value} for name, value in outputs.items()})
        if "apply" in args:
            phase = [a for a in args if a.startswith("-var-file=")][-1].split("=", 1)[1]
            values = json.loads(Path(phase).read_text(encoding="utf-8"))
            self.applies.append(values)
            self.deployment = values
            state = [a for a in args if a.startswith("-state=")][0].split("=", 1)[1]
            Path(state).write_text("{}", encoding="utf-8")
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
        version = f"{install.SECRETS.index(name) + 1:032x}" if name in install.SECRETS else "f" * 32
        return json.dumps({"properties": {
            "secretUriWithVersion": f"https://mail-kv.vault.azure.net/secrets/{name}/{version}"}})


def stage_nothing(commit, directory):
    contexts = {}
    for key in install.IMAGES:
        contexts[key] = Path(directory) / key
        contexts[key].mkdir()
    return contexts


class InstallerTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)
        self.settings = self.folder / "mail.tfvars.json"
        self.write_settings()
        self.azure = FakeAzure()

    def write_settings(self, **extra):
        self.settings.write_text(json.dumps({
            "subscription_id": SUBSCRIPTION, "location": "westeurope", "name": "mail",
            "operator_ip_ranges": ["203.0.113.10/32"], **extra}), encoding="utf-8")

    def install(self, **options):
        self.asked = []

        def password():
            self.asked.append("password")
            return PASSWORD

        installer = install.Installer(
            self.settings, run=self.azure, password=password, confirm=options.pop("confirm", lambda text: True),
            sleep=lambda seconds: None, probe=lambda url: True, stage=stage_nothing, **options)
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            installer.install()
        return output.getvalue()

    def commands(self, *prefix):
        return [call for call in self.azure.calls if call[:len(prefix)] == list(prefix)]

    def started_jobs(self):
        return [call[call.index("--name") + 1] for call in self.commands("az", "containerapp", "job", "start")]

    def test_first_installation_builds_prepares_and_then_serves(self):
        output = self.install()
        foundation, jobs, serving = self.azure.applies
        self.assertEqual({"images": None, "app_release": None}, foundation)
        self.assertEqual(set(install.IMAGES), set(jobs["images"]))
        self.assertIsNone(jobs["app_release"])
        self.assertEqual(jobs["images"], serving["app_release"]["images"])
        self.assertEqual(set(install.SECRETS), set(serving["app_release"]["secret_versions"]))
        self.assertEqual(["mail-seed", "mail-db-prepare", "mail-db-migrate", "mail-db-grant"], self.started_jobs())
        self.assertEqual(len(install.IMAGES), len(self.commands("az", "acr", "build")))
        self.assertIn("--target", self.commands("az", "acr", "build")[0])
        self.assertIn("https://portal.example", output)
        self.assertIn("admin", output)

    def test_initial_password_is_written_once_and_never_on_a_command_line(self):
        output = self.install()
        self.assertEqual([{"properties": {"value": PASSWORD}}], self.azure.password_bodies)
        self.assertFalse(any(PASSWORD in part for call in self.azure.calls for part in call))
        self.assertNotIn(PASSWORD, output)
        self.assertFalse(self.azure.body_files[0].exists())
        self.install()
        self.assertEqual([], self.asked)
        self.assertEqual(1, len(self.azure.password_bodies))

    def test_weak_initial_password_stops_before_any_image_or_job(self):
        installer = install.Installer(self.settings, run=self.azure, password=lambda: "short",
                                      confirm=lambda text: True, sleep=lambda s: None, probe=lambda u: True,
                                      stage=stage_nothing)
        with self.assertRaises(install.InstallError), contextlib.redirect_stdout(io.StringIO()):
            installer.install()
        self.assertEqual([], self.commands("az", "acr", "build"))
        self.assertEqual([], self.started_jobs())

    def test_update_keeps_the_running_release_until_the_database_is_ready(self):
        previous = {"images": {"application": "sha256:" + "a" * 64}, "app_release": {"images": {}, "secret_versions": {}}}
        self.azure = FakeAzure(previous)
        (self.folder / "mail.tfstate").write_text("{}", encoding="utf-8")
        self.install()
        foundation, jobs, serving = self.azure.applies
        self.assertEqual(previous, foundation)
        self.assertEqual(previous["app_release"], jobs["app_release"])
        self.assertNotEqual(previous["app_release"], serving["app_release"])

    def test_images_of_the_same_commit_are_not_rebuilt(self):
        self.install()
        self.azure.calls.clear()
        self.install()
        self.assertEqual([], self.commands("az", "acr", "build"))

    def test_local_build_pushes_with_docker(self):
        self.install(local_build=True)
        self.assertEqual([], self.commands("az", "acr", "build"))
        self.assertEqual(len(install.IMAGES), len(self.commands("docker", "push")))

    def test_a_job_is_retried_while_permissions_propagate(self):
        self.azure.job_results["mail-seed"] = ["Running", "Failed", "Succeeded"]
        self.install()
        self.assertEqual(2, self.started_jobs().count("mail-seed"))

    def test_a_failing_job_never_replaces_the_applications(self):
        self.azure.job_results["mail-db-migrate"] = ["Failed"] * 10
        with self.assertRaisesRegex(install.InstallError, "mail-db-migrate"):
            self.install()
        self.assertEqual(2, len(self.azure.applies))
        self.assertNotIn("mail-db-grant", self.started_jobs())

    def test_a_modified_checkout_is_refused_before_anything_changes(self):
        # Terraform reads deploy/ from disk while images come from the commit.
        self.azure.changes = " M deploy/database/roles/rystem_tenant.sql"
        with self.assertRaisesRegex(install.InstallError, "Commit or stash"):
            self.install()
        self.assertEqual([], self.azure.applies)
        self.assertEqual([], self.commands("az", "acr", "build"))

    def test_declining_creates_nothing(self):
        with self.assertRaises(install.InstallError):
            self.install(confirm=lambda text: False)
        self.assertEqual([], self.azure.applies)

    def test_settings_must_be_complete_and_leave_the_release_to_the_installer(self):
        for settings in ({"name": "mail"},
                         {"subscription_id": SUBSCRIPTION, "location": "westeurope", "name": "mail",
                          "operator_ip_ranges": ["203.0.113.10/32"], "app_release": None}):
            with self.subTest(settings=sorted(settings)):
                self.settings.write_text(json.dumps(settings), encoding="utf-8")
                with self.assertRaises(install.InstallError):
                    self.install()
                self.assertEqual([], self.azure.calls)

    def test_custom_api_name_is_bound_once_with_a_managed_certificate(self):
        self.write_settings(api_hostname="api.example.com")
        self.azure.custom_domain = {"app_name": "mail-api", "environment": "mail-env", "hostname": "api.example.com",
                                    "cname_target": "mail-api.example.azurecontainerapps.io",
                                    "txt_name": "asuid.api.example.com", "txt_value": "VERIFY"}
        output = self.install()
        self.assertIn("VERIFY", output)
        bind = self.commands("az", "containerapp", "hostname", "bind")
        self.assertEqual(1, len(bind))
        self.assertIn("CNAME", bind[0])
        self.azure.hostnames = [{"name": "api.example.com", "bindingType": "SniEnabled"}]
        self.azure.calls.clear()
        self.install()
        self.assertEqual([], self.commands("az", "containerapp", "hostname", "bind"))

    def test_images_cover_the_terraform_contract_and_exist(self):
        variables = (ROOT / "infra" / "azure" / "install" / "variables.tf").read_text(encoding="utf-8")
        for key, image in install.IMAGES.items():
            with self.subTest(key):
                self.assertIn(f"{key} ", variables)
                self.assertTrue((ROOT / image.dockerfile).is_file())
                for source in image.files.values():
                    self.assertTrue((ROOT / source).exists(), source)
        jobs = (ROOT / "infra" / "azure" / "install" / "jobs.tf").read_text(encoding="utf-8")
        apps = (ROOT / "infra" / "azure" / "install" / "apps.tf").read_text(encoding="utf-8")
        for repository in ("application", "database", "seed"):
            self.assertIn(f'repository = "{repository}"', jobs)
        self.assertIn('replace(container.value.image, "_", "-")', apps)
        self.assertEqual(sorted(f"rystem/{key.replace('_', '-')}" for key in install.IMAGES),
                         sorted(image.repository for image in install.IMAGES.values()))


class DatabaseContractTests(unittest.TestCase):
    def test_every_capability_role_has_grants_and_an_identity(self):
        import prepare_sql_principals
        roles = {path.stem for path in (ROOT / "deploy" / "database" / "roles").glob("*.sql")}
        identities = (ROOT / "infra" / "azure" / "install" / "identities.tf").read_text(encoding="utf-8")
        self.assertEqual(roles, set(prepare_sql_principals.ROLES.values()))
        for capability, role in prepare_sql_principals.ROLES.items():
            self.assertRegex(identities, rf'\b{capability}\s+= "{role}"')


if __name__ == "__main__":
    unittest.main()
