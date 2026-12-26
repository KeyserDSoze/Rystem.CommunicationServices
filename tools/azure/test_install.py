"""Offline tests of the one-command installer; Azure, Terraform and Docker are simulated."""
import base64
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
BASE_IMAGES = [key for key in ("application", "portal_edge", "api_edge", "resolver", "database", "seed")]
MAIL_SERVER = {"hostname": "mail.example.com", "acme_email": "operations@example.com",
               "ssh_public_key": "ssh-ed25519 AAAA operator"}
ADDRESS = "203.0.113.50"
SERVER = {"vm_name": "mail-mail", "public_ip": ADDRESS, "private_ip": "10.60.3.4", "hostnames": ["mail.example.com"],
          "direct_delivery": False}
DEPLOYMENT = {"compose.yml": "services: {}\n", "unbound.conf": "server:\n", "server.env": "SERVICES='mx'\n",
              "mail.sh": "#!/bin/bash\n"}
OWNER = [{"actions": ["*"], "notActions": []}]
CONTRIBUTOR = {"actions": ["*"], "notActions": ["Microsoft.Authorization/*/Delete", "Microsoft.Authorization/*/Write",
                                                 "Microsoft.Authorization/elevateAccess/Action"]}


def capability(sku="Standard_B1ms", restricted="Disabled", reason=None):
    return [{"reason": reason, "supportedFeatures": [{"name": "OfferRestricted", "status": restricted}],
             "supportedServerEditions": [] if restricted == "Enabled" else [
                 {"name": "Burstable", "supportedServerSkus": [{"name": sku}]}],
             "supportedServerVersions": [] if restricted == "Enabled" else [{"name": "16"}, {"name": "17"}]}]


def installed(name):
    return f"/usr/bin/{name}"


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
        self.permissions = OWNER
        self.groups = set()
        self.postgres = capability()
        self.terraform_version = "1.12.2"
        self.apply_errors = []
        self.build_error = None
        self.status_errors = 0
        self.mail = None
        self.server_scripts = []
        self.server_answers = {}
        self.fail_reverse_dns = False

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
        if line.startswith("az rest") and "Microsoft.Authorization/permissions" in line:
            if self.permissions is None:
                raise install.CommandError("az", "Not Found")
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
            return "sha256:" + f"{sorted(self.images).index(image) + 1}" * 64
        if line.startswith("az acr build"):
            if self.build_error:
                raise install.CommandError("az", self.build_error)
            self.images.add(args[args.index("--image") + 1])
            return ""
        if line.startswith("docker push"):
            self.images.add(args[-1].split("/", 1)[1])
            return ""
        if line.startswith("az containerapp job start"):
            name = args[args.index("--name") + 1]
            if name.endswith("-seed"):
                self.secrets.update(install.SECRETS)
                if self.mail:
                    self.secrets.add(install.CONTENT_SECRET)
            return f"{name}-run"
        if line.startswith("az containerapp job execution show"):
            if self.status_errors:
                self.status_errors -= 1
                raise install.CommandError("az", "JobExecutionNotFound")
            name = args[args.index("--name") + 1]
            results = self.job_results.get(name)
            return results.pop(0) if results else "Succeeded"
        if line.startswith("az vm run-command invoke"):
            script = Path(args[args.index("--scripts") + 1][1:]).read_text(encoding="utf-8")
            self.server_scripts.append(script)
            step = "deploy" if "mail.sh deploy" in script else "stop"
            default = "RYSTEM_DEPLOY_OK" if step == "deploy" else "RYSTEM_STOP_OK"
            answer = self.server_answers.get(step, default)
            return json.dumps({"value": [{"code": "ProvisioningState/succeeded",
                                          "message": f"Enable succeeded: \n[stdout]\n{answer}\n\n[stderr]\n"}]})
        if line.startswith("az containerapp hostname list"):
            return json.dumps(self.hostnames)
        return ""

    def terraform(self, args):
        if "version" in args:
            return json.dumps({"terraform_version": self.terraform_version})
        if "output" in args:
            outputs = {
                "resource_group_name": "mail-rg",
                "registry": {"name": "mailacr", "login_server": "mailacr.azurecr.io"},
                "vault_id": VAULT_ID,
                "deployment": self.deployment or {"images": None, "app_release": None},
                "portal_url": "https://portal.example",
                "user_url": "https://user.example" if self.mail else None,
                "api_url": "https://api.example",
                "api_custom_domain": self.custom_domain,
                "mail_server": self.mail,
                "mail_deployment": DEPLOYMENT if self.mail and ((self.deployment or {}).get("app_release") or {})
                                   .get("mail") else None,
            }
            return json.dumps({name: {"value": value} for name, value in outputs.items()})
        if "apply" in args:
            if self.apply_errors and self.apply_errors.pop(0):
                raise install.CommandError("terraform", "")
            phase = [a for a in args if a.startswith("-var-file=")][-1].split("=", 1)[1]
            values = json.loads(Path(phase).read_text(encoding="utf-8"))
            if self.fail_reverse_dns and (values["app_release"] or {}).get("reverse_fqdn"):
                raise install.CommandError("terraform", "")
            self.calls.append(["applied", json.dumps(values)])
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
        known = (*install.SECRETS, install.CONTENT_SECRET)
        version = f"{known.index(name) + 1:032x}" if name in known else "f" * 32
        return json.dumps({"properties": {
            "secretUriWithVersion": f"https://mail-kv.vault.azure.net/secrets/{name}/{version}"}})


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
        self.settings = self.folder / "mail.tfvars.json"
        self.write_settings()
        self.azure = FakeAzure()

    def write_settings(self, **extra):
        self.settings.write_text(json.dumps({
            "subscription_id": SUBSCRIPTION, "location": "westeurope", "name": "mail",
            "operator_ip_ranges": ["203.0.113.10/32"], **extra}), encoding="utf-8")

    def install(self, **options):
        self.asked = []
        self.lookups = []
        addresses = options.pop("addresses", {"mail.example.com": {ADDRESS}})

        def resolve(name):
            self.lookups.append(name)
            return addresses.get(name, set())

        def password():
            self.asked.append("password")
            return PASSWORD

        installer = install.Installer(
            self.settings, run=self.azure, password=password, confirm=options.pop("confirm", lambda text: True),
            sleep=lambda seconds: None, probe=lambda url: True, stage=stage_nothing, resolve=resolve,
            which=options.pop("which", installed), **options)
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            installer.install()
        return output.getvalue()

    def commands(self, *prefix):
        return [call for call in self.azure.calls if call[:len(prefix)] == list(prefix)]

    def started_jobs(self):
        return [call[call.index("--name") + 1] for call in self.commands("az", "containerapp", "job", "start")]


class InstallerTests(Installation):
    def test_first_installation_builds_prepares_and_then_serves(self):
        output = self.install()
        foundation, jobs, serving = self.azure.applies
        self.assertEqual({"images": None, "app_release": None}, foundation)
        self.assertEqual(set(BASE_IMAGES), set(jobs["images"]))
        self.assertIsNone(jobs["app_release"])
        self.assertEqual(jobs["images"], serving["app_release"]["images"])
        self.assertEqual(set(install.SECRETS), set(serving["app_release"]["secret_versions"]))
        self.assertEqual(["mail-seed", "mail-db-prepare", "mail-db-migrate", "mail-db-grant"], self.started_jobs())
        self.assertEqual(len(BASE_IMAGES), len(self.commands("az", "acr", "build")))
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
                                      stage=stage_nothing, which=installed)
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

    def test_templates_stay_off_unless_the_settings_switch_them_on(self):
        self.install()
        self.assertFalse(self.azure.applies[-1]["app_release"]["email_templates"])

    def test_templates_are_switched_on_with_the_release_after_the_grants(self):
        previous = {"images": {"application": "sha256:" + "a" * 64}, "app_release": {"images": {}, "secret_versions": {}}}
        self.azure = FakeAzure(previous)
        (self.folder / "mail.tfstate").write_text("{}", encoding="utf-8")
        self.write_settings(email_templates=True)
        self.install()
        foundation, jobs, serving = self.azure.applies
        self.assertEqual(previous["app_release"], foundation["app_release"])
        self.assertEqual(previous["app_release"], jobs["app_release"])
        self.assertTrue(serving["app_release"]["email_templates"])
        self.assertIn("mail-db-grant", self.started_jobs())

    def test_a_template_switch_that_is_not_true_or_false_is_refused(self):
        self.write_settings(email_templates="false")
        with self.assertRaisesRegex(install.InstallError, "email_templates"):
            self.install()
        self.assertEqual([], self.azure.applies)

    def test_images_of_the_same_commit_are_not_rebuilt(self):
        self.install()
        self.azure.calls.clear()
        self.install()
        self.assertEqual([], self.commands("az", "acr", "build"))

    def test_local_build_pushes_with_docker(self):
        self.install(local_build=True)
        self.assertEqual([], self.commands("az", "acr", "build"))
        self.assertEqual(len(BASE_IMAGES), len(self.commands("docker", "push")))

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

    def refused(self, message, **options):
        with self.assertRaisesRegex(install.InstallError, message):
            self.install(**options)
        self.assertEqual([], self.azure.applies)

    def test_a_misspelled_setting_is_refused_instead_of_ignored(self):
        # Terraform only warns about an unknown variable in a variable file.
        self.write_settings(dns_provider=["cloudflare"])
        self.refused("dns_provider")
        self.assertEqual([], self.azure.calls)

    def test_dns_providers_are_a_setting(self):
        self.write_settings(dns_providers=["cloudflare", "route53", "google_cloud_dns"])
        self.install()
        self.assertEqual(3, len(self.azure.applies))

    def test_missing_tools_are_reported_together_before_anything_runs(self):
        self.refused("az.*terraform|terraform.*az",
                     which=lambda name: None if name in ("az", "terraform") else installed(name))
        self.assertEqual([], self.azure.calls)

    def test_docker_is_required_only_for_local_builds(self):
        without_docker = lambda name: None if name == "docker" else installed(name)
        self.refused("docker", which=without_docker, local_build=True)
        self.install(which=without_docker)

    def test_an_old_terraform_is_refused(self):
        self.azure.terraform_version = "1.8.5"
        self.refused("1.9")

    def test_contributor_without_role_assignment_rights_is_refused(self):
        self.azure.permissions = [CONTRIBUTOR]
        self.refused("roleAssignments/write")
        self.assertEqual([], self.commands("az", "provider", "register"))

    def test_contributor_with_an_access_administrator_role_is_accepted(self):
        self.azure.permissions = [CONTRIBUTOR, {"actions": ["Microsoft.Authorization/roleAssignments/*"],
                                                "notActions": []}]
        self.install()

    def test_unreadable_permissions_only_warn(self):
        self.azure.permissions = None
        self.assertIn("Could not check your permissions", self.install())

    def test_container_apps_needs_the_container_service_provider(self):
        self.install()
        registered = [call[call.index("--namespace") + 1] for call in self.commands("az", "provider", "register")]
        self.assertIn("Microsoft.ContainerService", registered)

    def test_an_existing_resource_group_without_state_is_not_touched(self):
        for group in ("mail-rg", "mail-aca-rg"):
            with self.subTest(group):
                self.azure = FakeAzure()
                self.azure.groups.add(group)
                self.refused(group)

    def test_an_existing_installation_with_its_state_is_updated(self):
        (self.folder / "mail.tfstate").write_text("{}", encoding="utf-8")
        self.azure.groups.update({"mail-rg", "mail-aca-rg"})
        self.install()

    def test_a_region_closed_to_the_subscription_stops_before_terraform_applies(self):
        self.azure.postgres = capability(restricted="Enabled", reason="Provisioning is restricted in this region.")
        self.refused("restricted in this region")

    def test_an_unoffered_database_size_stops_before_terraform_applies(self):
        self.azure.postgres = capability(sku="Standard_B2s")
        self.refused("B_Standard_B1ms")

    def test_an_unrecognized_region_answer_only_warns(self):
        self.azure.postgres = {"unexpected": True}
        self.assertIn("Could not check", self.install())

    def test_a_failed_apply_is_retried_once_for_permissions_still_propagating(self):
        self.azure.apply_errors = [False, False, True]
        output = self.install()
        self.assertIn("Retrying", output)
        self.assertEqual(3, len(self.azure.applies))

    def test_a_repeated_apply_failure_explains_how_to_recover(self):
        self.azure.apply_errors = [True, True]
        with self.assertRaisesRegex(install.InstallError, "already exists"):
            self.install()
        self.assertEqual([], self.started_jobs())

    def test_a_status_that_cannot_be_read_yet_does_not_stop_a_running_job(self):
        self.azure.status_errors = 2
        self.install()
        self.assertEqual(1, self.started_jobs().count("mail-seed"))

    def test_an_unreadable_or_endless_job_is_never_started_twice(self):
        for name, prepare in (("unreadable", lambda: setattr(self.azure, "status_errors", 1000)),
                              ("endless", lambda: self.azure.job_results.update({"mail-seed": ["Running"] * 1000}))):
            with self.subTest(name):
                self.azure = FakeAzure()
                (self.folder / "mail.tfstate").unlink(missing_ok=True)
                prepare()
                with self.assertRaisesRegex(install.InstallError, "mail-seed"):
                    self.install()
                self.assertEqual(1, self.started_jobs().count("mail-seed"))

    def test_the_log_command_of_a_failed_job_names_the_extension_it_needs(self):
        self.azure.job_results["mail-seed"] = ["Failed"] * 10
        with self.assertRaisesRegex(install.InstallError, "az extension add --name containerapp"):
            self.install()

    def test_a_refused_registry_build_suggests_building_locally(self):
        self.azure.build_error = "TasksOperationsNotAllowed"
        with self.assertRaisesRegex(install.InstallError, "--local-build"):
            self.install()
        self.assertEqual([], self.started_jobs())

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


class MailServerTests(Installation):
    """The optional mail server (mail_server in the settings)."""

    def setUp(self):
        super().setUp()
        self.write_settings(mail_server=MAIL_SERVER)
        self.azure.mail = SERVER

    def installed(self, **release):
        """An installation that runs a mail server."""
        previous = {"images": {"application": "sha256:" + "a" * 64},
                    "app_release": {"images": {}, "secret_versions": {}, "mail": True, **release}}
        self.azure = FakeAzure(previous)
        self.azure.mail = SERVER
        (self.folder / "mail.tfstate").write_text("{}", encoding="utf-8")
        return previous

    def position(self, predicate):
        return next(index for index, call in enumerate(self.azure.calls) if predicate(call))

    def server_step(self, step):
        return self.position(lambda call: call[:4] == ["az", "vm", "run-command", "invoke"]) if step == "stop" else max(
            index for index, call in enumerate(self.azure.calls) if call[:4] == ["az", "vm", "run-command", "invoke"])

    def test_first_installation_deploys_the_server_after_the_applications(self):
        output = self.install()
        jobs, serving = self.azure.applies[1], self.azure.applies[2]
        self.assertEqual({*BASE_IMAGES, "mailhost", "clamav"}, set(jobs["images"]))
        self.assertIn(install.CONTENT_SECRET, serving["app_release"]["secret_versions"])
        self.assertTrue(serving["app_release"]["mail"])
        self.assertEqual(1, len(self.azure.server_scripts))
        script = self.azure.server_scripts[0]
        for name, text in DEPLOYMENT.items():
            self.assertIn(base64.b64encode(text.encode()).decode(), script, name)
        self.assertIn("/opt/rystem/mail.sh deploy", script)
        released = self.position(lambda call: call[0] == "applied" and '"mail": true' in call[1])
        self.assertLess(released, self.server_step("deploy"))
        for text in ("mail.example.com", ADDRESS, "letsencrypt.org", "https://user.example"):
            self.assertIn(text, output)
        registered = [call[call.index("--namespace") + 1] for call in self.commands("az", "provider", "register")]
        self.assertIn("Microsoft.Compute", registered)

    def test_reverse_dns_is_set_once_the_name_leads_to_the_server(self):
        self.install()
        self.assertEqual("mail.example.com", self.azure.applies[-1]["app_release"]["reverse_fqdn"])
        self.assertIsNone(self.azure.applies[2]["app_release"]["reverse_fqdn"])

    def test_a_refused_reverse_name_does_not_fail_the_installation(self):
        self.azure.fail_reverse_dns = True
        output = self.install()
        self.assertIsNone(self.azure.applies[-1]["app_release"]["reverse_fqdn"])
        self.assertIn("Reverse DNS", output)

    def test_an_update_stops_the_hosts_before_the_database_changes(self):
        previous = self.installed(reverse_fqdn="mail.example.com")
        self.install()
        foundation = self.azure.applies[0]
        self.assertEqual(previous, foundation)
        self.assertEqual(2, len(self.azure.server_scripts))
        self.assertIn("mail.sh stop", self.azure.server_scripts[0])
        first_job = self.position(lambda call: call[:4] == ["az", "containerapp", "job", "start"])
        self.assertLess(self.server_step("stop"), first_job)
        self.assertLess(self.position(lambda call: call[:3] == ["az", "vm", "start"]), self.server_step("stop"))
        self.assertEqual("mail.example.com", self.azure.applies[-1]["app_release"]["reverse_fqdn"])

    def test_hosts_that_cannot_be_stopped_leave_the_database_alone(self):
        self.installed()
        self.azure.server_answers["stop"] = "A mail host is still running."
        with self.assertRaisesRegex(install.InstallError, "stop"):
            self.install()
        self.assertEqual([], self.started_jobs())

    def test_a_script_that_failed_on_the_server_fails_the_installation(self):
        # The run command reports success even when the script did not succeed.
        self.azure.server_answers["deploy"] = "Not healthy: imap."
        with self.assertRaisesRegex(install.InstallError, "imap"):
            self.install()

    def test_a_pending_certificate_explains_the_records(self):
        self.azure.server_answers["deploy"] = "RYSTEM_CERTIFICATE_PENDING"
        with self.assertRaisesRegex(install.InstallError, f"mail.example.com.*{ADDRESS}"):
            self.install()

    def test_without_an_azure_zone_the_server_waits_for_the_records(self):
        output = self.install(addresses={}, confirm=lambda text: "published" not in text)
        self.assertEqual([], self.azure.server_scripts)
        self.assertIn(f"mail.example.com  A  {ADDRESS}", output)
        self.assertIn("run the installer again", output.lower())
        self.assertIsNone(self.azure.applies[-1]["app_release"]["reverse_fqdn"])

    def test_with_an_azure_zone_the_records_are_not_asked_about(self):
        self.write_settings(mail_server=MAIL_SERVER, dns_zone_id="/subscriptions/x/dnsZones/example.com")
        self.install(addresses={}, confirm=lambda text: "published" not in text)
        self.assertEqual(1, len(self.azure.server_scripts))

    def test_direct_delivery_prints_what_the_portal_and_the_dns_need(self):
        self.azure.mail = {**SERVER, "direct_delivery": True}
        output = self.install()
        for text in ("10.60.3.4", f"v=spf1 ip4:{ADDRESS} -all"):
            self.assertIn(text, output)

    def test_removing_the_server_must_be_asked_for(self):
        self.installed()
        self.write_settings()
        self.azure.mail = None
        with self.assertRaisesRegex(install.InstallError, "--remove-mail-server"):
            self.install()
        self.assertEqual([], self.azure.applies)
        output = self.install(remove_mail_server=True)
        self.assertFalse(self.azure.applies[-1]["app_release"]["mail"])
        self.assertIsNone(self.azure.applies[-1]["app_release"]["reverse_fqdn"])
        self.assertEqual([], self.azure.server_scripts)
        self.assertIn("MX", output)

    def test_the_removal_switch_is_refused_while_the_settings_name_a_server(self):
        with self.assertRaisesRegex(install.InstallError, "--remove-mail-server"):
            self.install(remove_mail_server=True)
        self.assertEqual([], self.azure.applies)


class DatabaseContractTests(unittest.TestCase):
    def test_only_the_prepare_job_creates_the_database(self):
        # A database created through Azure may belong to another role, and grants on it then only warn.
        for path in (ROOT / "infra" / "azure" / "install").glob("*.tf"):
            self.assertNotIn('resource "azurerm_postgresql_flexible_server_database"',
                             path.read_text(encoding="utf-8"), path.name)

    def test_an_earlier_state_forgets_the_database_without_deleting_it(self):
        data = (ROOT / "infra" / "azure" / "install" / "data.tf").read_text(encoding="utf-8")
        self.assertRegex(data, r"removed \{\s+from = azurerm_postgresql_flexible_server_database\.application\s+"
                               r"lifecycle \{\s+destroy = false\s+\}\s+\}")

    def test_every_capability_role_has_grants_and_an_identity(self):
        import prepare_sql_principals
        roles = {path.stem for path in (ROOT / "deploy" / "database" / "roles").glob("*.sql")}
        identities = (ROOT / "infra" / "azure" / "install" / "identities.tf").read_text(encoding="utf-8")
        installed = {**prepare_sql_principals.ROLES, **prepare_sql_principals.MAIL_ROLES}
        self.assertEqual(roles, set(installed.values()))
        for capability, role in installed.items():
            self.assertRegex(identities, rf'\b{capability}\s+= "{role}"')


if __name__ == "__main__":
    unittest.main()
