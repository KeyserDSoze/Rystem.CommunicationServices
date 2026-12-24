"""deploy/database/provision.sh must not send anything to the server when its input is incomplete."""
import os
import subprocess
import tempfile
import unittest
from pathlib import Path

DATABASE = Path(__file__).resolve().parents[2] / "deploy" / "database"


class ProvisionTests(unittest.TestCase):
    def run_prepare(self, **passwords):
        with tempfile.TemporaryDirectory() as folder:
            received = Path(folder) / "received.sql"
            psql = Path(folder) / "psql"
            psql.write_text(f"#!/bin/sh\ncat > '{received}'\n")
            psql.chmod(0o755)
            environment = {"PATH": folder + os.pathsep + os.environ["PATH"], **passwords}
            result = subprocess.run(["sh", str(DATABASE / "provision.sh"), "prepare"], env=environment,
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


if __name__ == "__main__":
    unittest.main()
