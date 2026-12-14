import copy
import unittest
from test_release_rollback import release, workload, reference
from reconcile_release_inventory import reconcile

class InventoryReconciliationTests(unittest.TestCase):
    def setUp(self):
        self.release=release()
        self.release["workloads"]["metrics-collector"]=workload("e",{
            "server-crt":reference("metrics-crt"),"server-key":reference("metrics-key"),
            "client-ca":reference("metrics-ca")})
        self.release["workloads"]["retention"]["secret_versions"].update({
            "metrics-client-pfx":reference("retention-pfx"),
            "metrics-client-password":reference("retention-password")})
        apps={}
        pins={}
        for profile,name,repo,port,identity in (
            ("administration","dbcheck","application",8443,"backend-tls"),
            ("email-api","emailapi","application",10443,"email-api-tls"),
            ("retention","retention","application",None,"metrics-retention-client"),
            ("metrics-collector","metrics","metrics-collector",4318,"metrics-tls")):
            item=self.release["workloads"][profile]
            apps[profile]={"app_name":"rystem-lab-"+name,"repository":"rystem/"+repo,
                           "digest":item["image_digest"],"tcp_port":port,
                           "visibility":"none" if port is None else "environment"}
            for slot,ref in item["secret_versions"].items():
                pins[profile+"/"+slot]={"workload":profile,"slot":slot,**ref,"identity":"rystem-lab-"+identity}
        self.apps={"review_only":True,"workloads":apps}
        self.secrets={"review_only":True,"vault_name":"rystem-lab-vault","pinned":pins,
                      "unbound_grants":{},"distinct_names":True}

    def invoke(self):
        return reconcile(self.release,self.apps,self.secrets,"rystem-lab","rystem-lab-vault")

    def test_exact_inventory_matches_without_live_claim(self):
        result=self.invoke()
        self.assertTrue(result["inventoryMatchesRelease"])
        self.assertEqual(4,result["workloads"])
        self.assertEqual(9,result["pinnedReferences"])
        self.assertFalse(result["configurationHashesVerified"])
        self.assertFalse(result["deployedStateVerified"])

    def test_reject_inconsistent_workload_metadata(self):
        original=copy.deepcopy(self.apps)
        for field,value in (("app_name","other"),("repository","rystem/admin-portal"),
                            ("digest","sha256:"+"f"*64),("tcp_port",443),("visibility","vnet")):
            self.apps=copy.deepcopy(original)
            self.apps["workloads"]["email-api"][field]=value
            with self.subTest(field=field),self.assertRaises(ValueError):
                self.invoke()

    def test_reject_pin_drift_and_unbound_grants(self):
        original=copy.deepcopy(self.secrets)
        for field,value in (("version","2"*32),("identity","rystem-lab-secret-reader"),("name","other")):
            self.secrets=copy.deepcopy(original)
            self.secrets["pinned"]["retention/metrics-client-pfx"][field]=value
            with self.subTest(field=field),self.assertRaises(ValueError):
                self.invoke()
        self.secrets=original
        self.secrets["unbound_grants"]={"SmtpPassword":{"name":"unused","identity":"rystem-lab-secret-reader"}}
        with self.assertRaises(ValueError):
            self.invoke()
