"""Offline tests of infra/azure/images/database.sh with stand-ins for psql and the identity endpoint."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[2] / "infra" / "azure" / "images" / "database.sh"
OBJECT_ID = "bbbbbbbb-0000-4000-8000-000000000001"

WGET = """#!/bin/sh
printf '%s\\n' "$*" >> "$CALLS/../wget"
for argument in "$@"; do
  case "$argument" in --post-file=*) cat "${argument#--post-file=}" >> "$CALLS/../posted"; echo >> "$CALLS/../posted" ;; esac
done
printf '{"token_type":"Bearer","access_token": "synthetic-token"}'
"""
PSQL = """#!/bin/sh
count=$(ls "$CALLS" | wc -l)
{ echo "user=$PGUSER database=$PGDATABASE args=$*"; cat; } > "$CALLS/$((count + 10))"
"""


@unittest.skipUnless(shutil.which("sh"), "needs a POSIX shell")
class DatabaseJobTests(unittest.TestCase):
    def run_step(self, **environment):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        root = Path(folder.name)
        calls = root / "calls"
        calls.mkdir()
        for name, text in (("wget", WGET), ("psql", PSQL)):
            (root / name).write_text(text)
            (root / name).chmod(0o755)
        (root / "token").write_text("service-account-token")
        result = subprocess.run(
            ["sh", str(SCRIPT)], capture_output=True, text=True, env={
                "PATH": f"{root}{os.pathsep}{os.environ['PATH']}", "CALLS": str(calls), "PGDATABASE": "rystem",
                "AZURE_TENANT_ID": "tenant", "AZURE_FEDERATED_TOKEN_FILE": str(root / "token"),
                "ADMIN_NAME": "mail-admin", "ADMIN_CLIENT_ID": "1", "OWNER_CLIENT_ID": "2", **environment})
        self.wget = (root / "wget").read_text() if (root / "wget").is_file() else ""
        self.posted = (root / "posted").read_text() if (root / "posted").is_file() else ""
        return result, [path.read_text() for path in sorted(calls.iterdir())]

    def prepare(self, principals=f"rystem_owner={OBJECT_ID}"):
        return self.run_step(DATABASE_STEP="prepare", PRINCIPALS=principals)

    def test_the_administrator_creates_the_database_it_then_grants(self):
        result, calls = self.prepare()
        self.assertEqual(0, result.returncode, result.stderr)
        creating = [call for call in calls if "CREATE DATABASE rystem" in call]
        self.assertEqual(1, len(creating))
        head = creating[0].splitlines()[0]
        self.assertIn("user=mail-admin database=postgres", head)
        # CREATE DATABASE cannot run inside a transaction, and must be skipped on a rerun.
        self.assertNotIn("--single-transaction", head)
        self.assertIn("NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'rystem')", creating[0])
        self.assertIn("\\gexec", creating[0])
        everything = "".join(calls)
        self.assertLess(everything.index("CREATE DATABASE rystem"),
                        everything.index("GRANT CONNECT, CREATE ON DATABASE rystem TO rystem_owner"))
        # A grant by a non-owner only warns, so the result is checked.
        self.assertIn("has_database_privilege('rystem_owner', 'rystem', 'CREATE')", everything)
        self.assertIn("user=rystem_owner database=rystem", calls[-1])
        self.assertIn("CREATE SCHEMA IF NOT EXISTS rystem", calls[-1])

    def test_principal_columns_are_read_as_documented_or_as_served(self):
        result, calls = self.prepare()
        self.assertEqual(0, result.returncode, result.stderr)
        everything = "".join(calls)
        self.assertIn(f"pgaadauth_create_principal_with_oid('rystem_owner', '{OBJECT_ID}', 'service', false, false)",
                      everything)
        for column in ("'rolname'", "'rolename'", "'objectid'"):
            self.assertIn(column, everything)

    def test_the_administrator_adds_the_search_extension_before_the_owner_migrates(self):
        result, calls = self.prepare()
        self.assertEqual(0, result.returncode, result.stderr)
        extension = [i for i, call in enumerate(calls) if "CREATE EXTENSION IF NOT EXISTS pg_trgm SCHEMA public" in call]
        self.assertEqual(1, len(extension))
        self.assertIn("user=mail-admin database=rystem", calls[extension[0]].splitlines()[0])
        self.assertLess(extension[0], len(calls) - 1)
        # A database migrated while the extension was missing gets its search index now.
        self.assertIn("user=rystem_owner database=rystem", calls[-1])
        self.assertIn("to_regclass('rystem.mail_search_text') IS NOT NULL", calls[-1])
        self.assertIn("CREATE INDEX IF NOT EXISTS mail_search_trigram ON rystem.mail_search_text "
                      "USING gin (body public.gin_trgm_ops)", calls[-1])

    def test_invalid_principals_reach_no_server(self):
        for principals in ("admin=" + OBJECT_ID, "rystem_owner=1'; DROP ROLE x; --"):
            with self.subTest(principals):
                result, calls = self.prepare(principals)
                self.assertNotEqual(0, result.returncode)
                self.assertEqual([], calls)

    def test_tokens_are_exchanged_for_the_service_account_token_without_putting_it_on_a_command_line(self):
        result, _ = self.prepare()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("https://login.microsoftonline.com/tenant/oauth2/v2.0/token", self.wget)
        self.assertNotIn("service-account-token", self.wget)
        self.assertIn("client_id=1&", self.posted)
        self.assertIn("client_id=2&", self.posted)
        self.assertIn("client_assertion=service-account-token", self.posted)
        self.assertIn("grant_type=client_credentials", self.posted)
        self.assertIn("scope=https%3A%2F%2Fossrdbms-aad.database.windows.net%2F.default", self.posted)

    def test_grant_runs_as_the_schema_owner(self):
        result, calls = self.run_step(DATABASE_STEP="grant", GRANT_SQL=json.dumps("GRANT 1;"))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(1, len(calls))
        self.assertIn("user=rystem_owner database=rystem", calls[0])
        self.assertIn("--single-transaction", calls[0])


if __name__ == "__main__":
    unittest.main()
