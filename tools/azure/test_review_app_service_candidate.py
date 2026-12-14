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
        with self.assertRaises(ValueError):
            review(self.value,NAME,DIGEST,"P0v3","ProxyCheck")
        result=self.proxy_review(self.proxy_inventory())
        self.assertEqual("ProxyCheck",result["expectedProfile"])
        self.assertFalse(result["deploymentVerified"])
        self.assertFalse(result["privateNetworkVerified"])

    def proxy_inventory(self):
        return {"review_only":True,"name":NAME,"hostname":self.value["hostname"],
                "digest":DIGEST,"runtime_profile":"ProxyCheck","proxy_host":self.value["hostname"],
                "peers":["10.1.2.3","172.16.0.4"],"ambient_forwarding":"false"}

    def proxy_review(self, metadata, host=None, peers=None):
        return review(self.value,NAME,DIGEST,"P0v3","ProxyCheck",proxy=metadata,
                      expected_host=self.value["hostname"] if host is None else host,
                      expected_peers=["172.16.0.4","10.1.2.3"] if peers is None else peers)

    def test_proxy_inventory_requires_exact_approved_transport(self):
        self.value["runtime_profile"]="ProxyCheck"
        valid=self.proxy_inventory()
        self.proxy_review(valid)
        for key,bad in (
            ("review_only",1),("name","other"),("hostname","other.azurewebsites.net"),
            ("proxy_host","other.azurewebsites.net"),("digest","sha256:"+"b"*64),
            ("runtime_profile","HealthOnly"),("ambient_forwarding",False),
            ("ambient_forwarding","true"),("peers",["10.1.2.3"]),
            ("peers",["172.16.0.4","10.1.2.3"]),
            ("peers",["10.1.2.3","10.1.2.3"]),("extra","synthetic"),
        ):
            with self.subTest(key=key,bad=bad),self.assertRaises(ValueError):
                self.proxy_review(dict(valid,**{key:bad}))
        for peers in ([],["10.1.2.3","10.1.2.3"],["10.0.0.0/8"],
                      ["127.0.0.1"],["169.254.1.2"],["100.64.0.1"],["8.8.8.8"],
                      ["::ffff:10.1.2.3"],["010.1.2.3"],[" 10.1.2.3"],[1],
                      ["10.1.2.3","192.168.1.1"],["10.0.0."+str(i) for i in range(1,10)]):
            with self.subTest(peers=peers),self.assertRaises(ValueError):
                self.proxy_review(valid,peers=peers)
        with self.assertRaises(ValueError):
            self.proxy_review(valid,host="other.azurewebsites.net")
        for missing in ("proxy","expected_host","expected_peers"):
            kwargs={"proxy":valid,"expected_host":self.value["hostname"],
                    "expected_peers":["10.1.2.3","172.16.0.4"]}
            del kwargs[missing]
            with self.subTest(missing=missing),self.assertRaises(ValueError):
                review(self.value,NAME,DIGEST,"P0v3","ProxyCheck",**kwargs)

    def test_proxy_metadata_not_permitted_for_other_profiles(self):
        for profile in ("HealthOnly","DatabaseCheck","KeyRingCheck"):
            self.value["runtime_profile"]=profile
            for kwargs in ({"proxy":self.proxy_inventory()},{"expected_host":self.value["hostname"]},
                           {"expected_peers":["10.1.2.3"]}):
                with self.subTest(profile=profile,kwargs=kwargs),self.assertRaises(ValueError):
                    review(self.value,NAME,DIGEST,"P0v3",profile,**kwargs)
