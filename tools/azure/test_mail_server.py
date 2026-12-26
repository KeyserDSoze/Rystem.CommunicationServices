"""Offline tests of infra/azure/install/vm/mail.sh with stand-ins for everything it drives."""
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[2] / "infra" / "azure" / "install" / "vm" / "mail.sh"
CONTENT_KEY = "Q09OVEVOVC1LRVktc3ludGhldGljLTMyLWJ5dGVzISE="
DKIM_KEY = "REtJTS1LRVktc3ludGhldGljLTMyLWJ5dGVzISEhISE="

# Every stand-in records its arguments; the values that must stay private never appear there.
STUB = """#!/bin/sh
printf '%s %s\\n' "$(basename "$0")" "$*" >> "$CALLS"
"""
CURL = STUB + """
headers=""
for argument in "$@"; do
  case "$previous" in -H) case "$argument" in @*) headers="$headers $(cat "${argument#@}")" ;; *) headers="$headers $argument" ;; esac ;; esac
  previous="$argument"
done
case "$*" in
  *169.254.169.254*) echo '{"access_token":"synthetic-token"}' ;;
  *vault.azure.net/secrets/content-encryption-key*) echo '{"value":"'"$CONTENT_KEY"'"}' ;;
  *vault.azure.net/secrets/dkim-wrapping-key*)
    [ -z "${VAULT_REFUSES:-}" ] || exit 22
    echo '{"value":"'"$DKIM_KEY"'"}' ;;
  */oauth2/exchange*) echo '{"refresh_token":"synthetic-refresh-token"}' ;;
  *) exit 22 ;;
esac
"""
DOCKER = STUB + """
case "$*" in
  *" ps -q "*) echo "id-${*##* }" ;;
  "ps -q"*) [ -z "${STILL_RUNNING:-}" ] || echo left-over ;;
  inspect*) case "$*" in *id-imap*) echo "${IMAP_STATE:-healthy}" ;; *) echo healthy ;; esac ;;
  login*) cat > /dev/null ;;
esac
"""
CERTBOT = STUB + """
if [ -n "${CERTIFICATE_REFUSED:-}" ]; then echo "Some challenges have failed." >&2; exit 1; fi
live="$RYSTEM_ROOT/etc/letsencrypt/live/rystem-mail"
mkdir -p "$live"
echo synthetic-chain > "$live/fullchain.pem"
echo synthetic-private-key > "$live/privkey.pem"
"""

SETTINGS = {
    "VAULT_URI": "https://mail-kv.vault.azure.net/", "SECRETS_CLIENT_ID": "1", "PULL_CLIENT_ID": "2",
    "TENANT_ID": "3", "REGISTRY": "mailacr.azurecr.io", "MAIL_SECRETS": "content-encryption-key",
    "CERTIFICATE_NAMES": "mail.example.com imap.example.com", "ACME_EMAIL": "operations@example.com",
    "SERVICES": "unbound clamav mx imap submission", "BUFFER_ROLES": "mx imap submission",
    "BLOCKED_ADDRESSES": "172.30.0.10 172.30.0.11",
}


@unittest.skipUnless(shutil.which("bash") and shutil.which("jq"), "needs bash and jq")
class MailServerScriptTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.calls = self.root / "calls"
        self.calls.touch()
        bin_folder = self.root / "bin"
        bin_folder.mkdir()
        stubs = {"curl": CURL, "docker": DOCKER, "certbot": CERTBOT}
        for name in ("systemctl", "iptables", "chown", "apt-get", "cloud-init", "journalctl", "sleep"):
            stubs[name] = STUB
        for name, text in stubs.items():
            (bin_folder / name).write_text(text)
            (bin_folder / name).chmod(0o755)
        etc = self.root / "etc" / "rystem"
        etc.mkdir(parents=True)
        self.settings(**SETTINGS)

    def settings(self, **values):
        text = "".join(f"{key}='{value}'\n" for key, value in values.items())
        (self.root / "etc" / "rystem" / "server.env").write_text(text)

    def run_script(self, command, **environment):
        result = subprocess.run(
            ["bash", str(SCRIPT), command], capture_output=True, text=True, timeout=60, env={
                "PATH": f"{self.root / 'bin'}{os.pathsep}{os.environ['PATH']}", "CALLS": str(self.calls),
                "RYSTEM_ROOT": str(self.root), "CONTENT_KEY": CONTENT_KEY, "DKIM_KEY": DKIM_KEY, **environment})
        output = result.stdout + result.stderr
        for value in (CONTENT_KEY, DKIM_KEY, "synthetic-token", "synthetic-refresh-token", "synthetic-private-key"):
            self.assertNotIn(value, output)
            self.assertNotIn(value, self.calls.read_text())
        return result

    def lines(self, program):
        return [line for line in self.calls.read_text().splitlines() if line.startswith(program + " ")]

    def secret_file(self, name):
        return self.root / "run" / "rystem" / name

    def test_secrets_stay_in_memory_readable_by_the_hosts_only(self):
        result = self.run_script("prepare")
        self.assertEqual(0, result.returncode, result.stderr)
        mail = self.secret_file("hosts.env")
        self.assertEqual(f"ContentStorage__Encryption__Keys__k1={CONTENT_KEY}\n", mail.read_text())
        self.assertEqual(0o400, mail.stat().st_mode & 0o777)
        self.assertTrue(any("1654:1654" in line for line in self.lines("chown")))
        self.assertFalse(self.secret_file("delivery.env").exists())
        for role in ("mx", "imap", "submission"):
            self.assertTrue((self.root / "var" / "lib" / "rystem" / "buffer" / role).is_dir())

    def test_delivery_also_gets_the_signing_wrapping_key(self):
        self.settings(**{**SETTINGS, "MAIL_SECRETS": "content-encryption-key dkim-wrapping-key",
                         "SERVICES": "unbound clamav mx imap submission delivery"})
        result = self.run_script("prepare")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn(f"EmailDkim__WrappingKeyBase64={DKIM_KEY}", self.secret_file("delivery.env").read_text())
        self.assertIn(CONTENT_KEY, self.secret_file("delivery.env").read_text())
        # The listeners never hold the signing key.
        self.assertNotIn(DKIM_KEY, self.secret_file("hosts.env").read_text())

    def test_a_start_after_a_crash_replaces_what_docker_started_too_early(self):
        # Docker restarts surviving containers before this runs: they created folders where the secrets belong and
        # hold the old buffer folders, so they are removed before anything is prepared.
        self.secret_file("hosts.env").mkdir(parents=True)
        etc = self.root / "etc" / "rystem"
        (etc / "compose.yml").write_text("name: rystem\n")
        stale = self.root / "var" / "lib" / "rystem" / "buffer" / "mx" / "partial"
        stale.parent.mkdir(parents=True)
        stale.write_text("synthetic partial message")
        result = self.run_script("prepare")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(f"ContentStorage__Encryption__Keys__k1={CONTENT_KEY}\n",
                         self.secret_file("hosts.env").read_text())
        self.assertFalse(stale.exists())
        calls = self.calls.read_text()
        removal = "docker compose -p rystem -f /etc/rystem/compose.yml down"
        self.assertIn(removal, calls)
        self.assertLess(calls.index(removal), calls.index("curl "))

    def test_parsers_of_untrusted_data_cannot_reach_the_identity_endpoint(self):
        self.assertEqual(0, self.run_script("prepare").returncode)
        rules = self.lines("iptables")
        for address in ("172.30.0.10", "172.30.0.11"):
            self.assertTrue(any("DOCKER-USER" in rule and address in rule and "169.254.169.254" in rule
                                and "DROP" in rule for rule in rules), rules)

    def test_an_unreadable_secret_stops_the_start(self):
        self.settings(**{**SETTINGS, "MAIL_SECRETS": "content-encryption-key dkim-wrapping-key"})
        result = self.run_script("prepare", VAULT_REFUSES="1")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("dkim-wrapping-key", result.stderr)
        self.assertFalse(self.secret_file("delivery.env").exists())

    def test_deploy_obtains_certificates_pulls_starts_and_reports_success(self):
        result = self.run_script("deploy")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("RYSTEM_DEPLOY_OK", result.stdout.strip().splitlines()[-1])
        certbot = self.lines("certbot")[0]
        for part in ("certonly", "--standalone", "--non-interactive", "--agree-tos", "-m operations@example.com",
                     "-d mail.example.com", "-d imap.example.com", "--deploy-hook"):
            self.assertIn(part, certbot)
        key = self.root / "etc" / "rystem" / "certificates" / "privkey.pem"
        self.assertEqual("synthetic-private-key\n", key.read_text())
        self.assertEqual(0o400, key.stat().st_mode & 0o777)
        calls = self.calls.read_text()
        self.assertLess(calls.index("docker login mailacr.azurecr.io"), calls.index(" pull"))
        self.assertLess(calls.index(" pull"), calls.index("docker logout"))
        self.assertLess(calls.index("docker logout"), calls.index("systemctl restart rystem-mail.service"))
        self.assertIn("systemctl enable rystem-mail.service", calls)
        unit = (self.root / "etc" / "systemd" / "system" / "rystem-mail.service").read_text()
        for line in ("ExecStartPre=/opt/rystem/mail.sh prepare", "PartOf=docker.service",
                     "WantedBy=multi-user.target"):
            self.assertIn(line, unit)

    def test_a_refused_certificate_is_reported_as_pending_and_nothing_starts(self):
        result = self.run_script("deploy", CERTIFICATE_REFUSED="1")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("RYSTEM_CERTIFICATE_PENDING", result.stdout)
        self.assertNotIn("RYSTEM_DEPLOY_OK", result.stdout)
        self.assertNotIn("systemctl restart", self.calls.read_text())

    def test_an_unhealthy_host_is_not_reported_as_deployed(self):
        result = self.run_script("deploy", IMAP_STATE="unhealthy")
        self.assertNotEqual(0, result.returncode)
        self.assertNotIn("RYSTEM_DEPLOY_OK", result.stdout)
        self.assertIn("imap", result.stderr)
        self.assertTrue(any("logs" in line and "imap" in line for line in self.lines("docker")))

    def test_stop_keeps_the_hosts_stopped_until_the_next_deploy(self):
        self.assertEqual(0, self.run_script("deploy").returncode)
        result = self.run_script("stop")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("RYSTEM_STOP_OK", result.stdout.strip().splitlines()[-1])
        self.assertIn("systemctl disable --now rystem-mail.service", self.calls.read_text())

    def test_stop_fails_while_a_host_still_runs(self):
        self.assertEqual(0, self.run_script("deploy").returncode)
        result = self.run_script("stop", STILL_RUNNING="1")
        self.assertNotEqual(0, result.returncode)
        self.assertNotIn("RYSTEM_STOP_OK", result.stdout)

    def test_stop_removes_the_containers_also_when_the_unit_had_failed(self):
        # systemd runs no stop commands for a failed unit, while some of its containers keep running.
        (self.root / "etc" / "rystem" / "compose.yml").write_text("name: rystem\n")
        result = self.run_script("stop")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("docker compose -p rystem -f /etc/rystem/compose.yml down", self.calls.read_text())

    def test_stop_succeeds_on_a_server_never_deployed(self):
        result = self.run_script("stop")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("RYSTEM_STOP_OK", result.stdout)


if __name__ == "__main__":
    unittest.main()
