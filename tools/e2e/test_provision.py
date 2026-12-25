"""deploy/database/provision.sh must not send anything to the server when its input is incomplete."""
import os
import subprocess
import tempfile
import unittest
from pathlib import Path

DATABASE = Path(__file__).resolve().parents[2] / "deploy" / "database"


class ProvisionTests(unittest.TestCase):
    def run_prepare(self, **passwords):
        return self.run_step("prepare", passwords)

    def run_step(self, step, variables):
        with tempfile.TemporaryDirectory() as folder:
            received = Path(folder) / "received.sql"
            psql = Path(folder) / "psql"
            psql.write_text(f"#!/bin/sh\ncat > '{received}'\n")
            psql.chmod(0o755)
            environment = {"PATH": folder + os.pathsep + os.environ["PATH"], **variables}
            result = subprocess.run(["sh", str(DATABASE / "provision.sh"), step], env=environment,
                                    capture_output=True, text=True)
            return result, received.read_text() if received.exists() else None

    def passwords(self):
        roles = ["rystem_owner", *(path.stem for path in (DATABASE / "roles").glob("*.sql"))]
        return {role.upper() + "_PASSWORD": "synthetic-" + role for role in roles}

    def test_complete_input_reaches_the_server_without_passwords_in_the_statements(self):
        result, sent = self.run_prepare(**self.passwords())
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("ALTER ROLE rystem_signing", sent)
        self.assertNotIn("synthetic-", sent)

    def test_a_missing_password_fails_and_sends_nothing(self):
        passwords = self.passwords()
        del passwords["RYSTEM_TENANT_PASSWORD"]
        result, sent = self.run_prepare(**passwords)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("RYSTEM_TENANT_PASSWORD", result.stderr)
        self.assertIsNone(sent)

    def test_template_functions_are_granted_only_when_templates_are_enabled(self):
        for variables in ({}, {"RYSTEM_EMAIL_TEMPLATES": "false"}):
            result, sent = self.run_step("grant", variables)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("rystem_api_key_outbox_enqueue", sent)
            self.assertNotIn("rystem_api_key_outbox_template_", sent)
        result, sent = self.run_step("grant", {"RYSTEM_EMAIL_TEMPLATES": "true"})
        self.assertEqual(result.returncode, 0, result.stderr)
        for function in ("replay", "read", "enqueue"):
            self.assertIn("rystem.rystem_api_key_outbox_template_" + function + "(", sent)
        # The role is emptied first, so switching templates off removes the grants again.
        self.assertLess(sent.index("REVOKE ALL ON ALL FUNCTIONS IN SCHEMA rystem FROM rystem_outbox_enqueue"),
                        sent.index("rystem_api_key_outbox_template_replay"))

    def test_an_unclear_template_setting_fails_and_sends_nothing(self):
        result, sent = self.run_step("grant", {"RYSTEM_EMAIL_TEMPLATES": "yes"})
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("RYSTEM_EMAIL_TEMPLATES", result.stderr)
        self.assertIsNone(sent)


if __name__ == "__main__":
    unittest.main()
