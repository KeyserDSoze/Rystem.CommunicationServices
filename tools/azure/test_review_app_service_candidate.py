import unittest
from review_app_service_candidate import review

NAME="rystem-lab-health-acceptance"
DIGEST="sha256:"+"a"*64

class AppServiceCandidateTests(unittest.TestCase):
    def setUp(self):
        self.value={"review_only":True,"name":NAME,"hostname":NAME+".azurewebsites.net",
                    "repository":"rystem/application","digest":DIGEST,"sku":"P0v3",
                    "visibility":"private-endpoint","runtime_profile":"HealthOnly"}

    def invoke(self):
        return review(self.value,NAME,DIGEST,"P0v3")

    def test_valid_review_without_live_claim(self):
        result=self.invoke()
        self.assertTrue(result["candidateMetadataMatches"])
        self.assertFalse(result["deploymentVerified"])
        self.assertFalse(result["privateNetworkVerified"])
        self.value["hostname"]=NAME+"-abc123.westeurope.azurewebsites.net"
        self.invoke()

    def test_reject_drift_and_unexpected_metadata(self):
        for key,value in (("hostname","other.azurewebsites.net"),("digest","sha256:"+"b"*64),
                          ("visibility","public"),("repository","rystem/admin-portal"),
                          ("sku","P1v3"),("review_only",False),("secret","synthetic")):
            before=self.value.copy()
            self.value[key]=value
            with self.subTest(key=key),self.assertRaises(ValueError):
                self.invoke()
            self.value=before

    def test_database_check_must_be_explicit_and_inventory_mode_exact(self):
        self.value["runtime_profile"]="DatabaseCheck"
        with self.assertRaises(ValueError):
            self.invoke()
        result=review(self.value,NAME,DIGEST,"P0v3","DatabaseCheck")
        self.assertEqual("DatabaseCheck",result["expectedProfile"])
        self.assertFalse(result["deploymentVerified"])
        del self.value["runtime_profile"]
        with self.assertRaises(ValueError):
            review(self.value,NAME,DIGEST,"P0v3","DatabaseCheck")

    def test_keyring_check_requires_exact_expected_mode(self):
        self.value["runtime_profile"]="KeyRingCheck"
        for profile in ("HealthOnly","DatabaseCheck"):
            with self.subTest(profile=profile),self.assertRaises(ValueError):
                review(self.value,NAME,DIGEST,"P0v3",profile)
        result=review(self.value,NAME,DIGEST,"P0v3","KeyRingCheck")
        self.assertEqual("KeyRingCheck",result["expectedProfile"])
        self.assertFalse(result["deploymentVerified"])

    def test_proxy_check_requires_explicit_mode(self):
        self.value["runtime_profile"]="ProxyCheck"
        for profile in ("HealthOnly","DatabaseCheck","KeyRingCheck"):
            with self.subTest(profile=profile),self.assertRaises(ValueError):
                review(self.value,NAME,DIGEST,"P0v3",profile)
        result=review(self.value,NAME,DIGEST,"P0v3","ProxyCheck")
        self.assertEqual("ProxyCheck",result["expectedProfile"])
        self.assertFalse(result["deploymentVerified"])
