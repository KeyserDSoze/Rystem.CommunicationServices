from pathlib import Path
import re
import unittest
from prepare_sql_principals import ROLES

class EmailRoleContractTests(unittest.TestCase):
    def test_role_aliases_match_offline_principal_generator(self):
        path=Path(__file__).resolve().parents[2]/"infra/azure/network/email-capability-contract.tf"
        body=path.read_text().split("email_candidate_roles = {",1)[1].split("\n  }",1)[0]
        roles=dict(re.findall(r'^\s*(Postgres\w*)\s*=\s*"([^"]+)"\s*$',body,re.M))
        self.assertEqual(ROLES,roles)

    def test_role_aliases_match_database_identity_allowlist(self):
        path=Path(__file__).resolve().parents[2]/"infra/azure/network/database-identities.tf"
        body=path.read_text().split("contains([",1)[1].split("], capability)",1)[0]
        self.assertEqual(set(ROLES),set(re.findall(r'"(Postgres\w*)"',body)))

    def test_templates_are_off_unless_the_operator_switches_them_on(self):
        network=Path(__file__).resolve().parents[2]/"infra/azure/network"
        variable=(network/"email-capability-contract.tf").read_text().split('variable "email_templates"',1)
        self.assertEqual(2,len(variable),"email_templates is not declared")
        self.assertRegex(variable[1].split("\n}",1)[0],r"default\s*=\s*false")
        self.assertRegex((network/"example.tfvars.example").read_text(),r"(?m)^email_templates\s*=\s*false$")
        for name,flags in (("database-app.tf","db_app_flags"),("email-api-app.tf","email_api_flags")):
            body=(network/name).read_text().split(flags+" = ",1)[1].split("\nresource ",1)[0]
            self.assertIn("local.email_template_flags",body,name)

    def test_template_grants_go_to_the_role_of_the_outbox_identity(self):
        grants=(Path(__file__).resolve().parents[2]/"deploy/database/optional/email_templates.sql").read_text()
        self.assertEqual({ROLES["PostgresEmailOutbox"]},set(re.findall(r"^TO (\w+);$",grants,re.M)))
