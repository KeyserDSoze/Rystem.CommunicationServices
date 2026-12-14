import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("policy", Path(__file__).with_name("check-submission-policy.py"))
policy = importlib.util.module_from_spec(spec)
spec.loader.exec_module(policy)

class SubmissionPolicyTests(unittest.TestCase):
    def setUp(self):
        self.main = policy.REFERENCE.read_text()
        self.master = "submission inet n - n - - smtpd\nqmgr unix n - n 300 1 qmgr\n"

    def test_reference(self):
        self.assertTrue(policy.check(self.main, self.master, "")["authenticationRequired"])

    def test_reject_relaxations_and_unknowns(self):
        for changed in (
            self.main.replace("permit_sasl_authenticated, reject", "permit_mynetworks, reject", 1),
            self.main.replace("smtpd_tls_security_level = encrypt", "smtpd_tls_security_level = may"),
            self.main.replace("smtp_tls_security_level = secure", "smtp_tls_security_level = encrypt"),
            self.main.replace("[upstream.example.test]:587", "[submission.example.test]:587"),
            self.main + "smtpd_tls_security_level = encrypt\n",
            self.main + "unknown_setting = yes\n",
        ):
            with self.assertRaises(ValueError):
                policy.check(changed, self.master, "")
        for master in (self.master + "smtp inet n - n - - smtpd\n",
                       self.master.replace("submission inet", "smtp inet"),
                       self.master + "  -o smtpd_tls_security_level=may\n"):
            with self.assertRaises(ValueError):
                policy.check(self.main, master, "")
        with self.assertRaises(ValueError):
            policy.check(self.main, self.master, "submission/inet/smtpd_tls_security_level=may")
