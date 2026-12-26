import json
from pathlib import Path
import unittest
import prepare_sql_principals
from prepare_sql_principals import generate

class PrincipalMappingTests(unittest.TestCase):
    def fixture(self):
        def identity(n,name):
            return {"id":"/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/synthetic/providers/Microsoft.ManagedIdentity/userAssignedIdentities/"+name,
                    "name":name,"client_id":f"22222222-2222-4222-8222-{n:012d}","principal_id":f"33333333-3333-4333-8333-{n:012d}"}
        return {"Postgres":identity(1,"auth"),"PostgresTenant":identity(2,"tenant")}

    def test_every_role_file_has_a_capability_name(self):
        named={role for name,roles in vars(prepare_sql_principals).items() if name.endswith("ROLES") for role in roles.values()}
        files=Path(__file__).resolve().parents[2]/"deploy/database/roles"
        self.assertEqual({path.stem for path in files.glob("*.sql")},named)

    def test_exact_nonadmin_mappings(self):
        raw=json.dumps(self.fixture())
        sql=generate(raw)
        self.assertIn("pgaadauth_create_principal_with_oid('rystem_auth', '33333333-3333-4333-8333-000000000001', 'service', false, false)",sql)
        self.assertIn("current_database() <> 'postgres'",sql)
        self.assertNotIn("22222222-2222-4222-8222-000000000001",sql)
        self.assertEqual(sql,generate(raw))

    def test_duplicate_and_unsafe_input(self):
        value=self.fixture()
        value["PostgresTenant"]["principal_id"]=value["Postgres"]["principal_id"]
        with self.assertRaises(ValueError): generate(json.dumps(value))
        value=self.fixture()
        value["PostgresTenant"]["principal_id"]="');DROP ROLE x;--"
        with self.assertRaises(ValueError): generate(json.dumps(value))
        value=self.fixture()
        value["PostgresOwner"]=value.pop("PostgresTenant")
        with self.assertRaises(ValueError): generate(json.dumps(value))
