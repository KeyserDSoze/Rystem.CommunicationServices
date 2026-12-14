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
