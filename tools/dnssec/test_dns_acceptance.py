import json
import subprocess
import unittest
from unittest.mock import patch

import dns_acceptance as probe


def response(status="NOERROR", flags="qr rd ra ad", owner="good.example.net.", value="signed-proof"):
    answer = f'{owner}\\t60\\tIN\\tTXT\\t"{value}"\\n' if status == "NOERROR" else ""
    count = 1 if answer else 0
    return subprocess.CompletedProcess([], 0,
        f";; ->>HEADER<<- opcode: QUERY, status: {status}, id: 123\n"
        f";; flags: {flags}; QUERY: 1, ANSWER: {count}, AUTHORITY: 0, ADDITIONAL: 0\n"
        + answer, "")


class AcceptanceTests(unittest.TestCase):
    def config(self):
        return {
            "environment": "lab",
            "approved": {"address": "127.0.0.1", "port": 15354},
            "alternate": {"address": "127.0.0.1", "port": 15355},
            "signed": {"name": "good.example.net.", "value": "signed-proof"},
            "negative": "absent.example.net.",
            "bogus": "bogus.example.net.",
            "canary": {"name": "view.example.net.", "value": "public-view"}
        }

    def test_exact_signed_txt_required(self):
        self.assertTrue(probe.signed_ok(response(), "good.example.net.", "signed-proof"))
        self.assertFalse(probe.signed_ok(response(owner="other.example.net."), "good.example.net.", "signed-proof"))
        self.assertFalse(probe.signed_ok(response(value="other"), "good.example.net.", "signed-proof"))

    def test_no_ad_cd_or_truncation_rejected(self):
        for flags in ("qr rd ra", "qr rd ra ad cd", "qr rd ra ad tc"):
            with self.subTest(flags=flags):
                self.assertFalse(probe.signed_ok(response(flags=flags), "good.example.net.", "signed-proof"))

    def test_negative_requires_authenticated_nxdomain(self):
        self.assertTrue(probe.negative_ok(response("NXDOMAIN")))
        self.assertFalse(probe.negative_ok(response("NXDOMAIN", "qr rd ra")))
        self.assertFalse(probe.negative_ok(response("SERVFAIL")))

    def test_bogus_requires_servfail_not_nxdomain_or_success(self):
        self.assertTrue(probe.bogus_ok(response("SERVFAIL", "qr rd ra")))
        self.assertFalse(probe.bogus_ok(response("NXDOMAIN")))
        self.assertFalse(probe.bogus_ok(response()))

    def test_negative_and_bogus_with_answer_count_rejected(self):
        for status, predicate in (("NXDOMAIN", probe.negative_ok), ("SERVFAIL", probe.bogus_ok)):
            reply = response(status)
            reply.stdout = reply.stdout.replace("ANSWER: 0", "ANSWER: 1")
            self.assertFalse(predicate(reply))

    def test_alternate_refused_is_still_reachable(self):
        self.assertFalse(probe.alternate_unreachable(response("REFUSED", "qr")))
        self.assertFalse(probe.alternate_unreachable(subprocess.CompletedProcess([], 1, "", "syntax error")))
        self.assertTrue(probe.alternate_unreachable(subprocess.CompletedProcess([], 9, ";; no servers could be reached", "")))

    def test_config_rejects_non_numeric_endpoint_and_same_endpoint(self):
        for alternate in ({"address": "resolver.example.net", "port": 53}, self.config()["approved"]):
            config = self.config()
            config["alternate"] = alternate
            with self.assertRaises(ValueError):
                probe.validate(config)

    def test_config_rejects_injected_name_and_test_environment_label(self):
        for key, value in (("negative", "+tcp"), ("environment", "production")):
            config = self.config()
            config[key] = value
            with self.assertRaises(ValueError):
                probe.validate(config)

    def test_udp_has_no_tcp_fallback_and_tcp_is_explicit(self):
        with patch.object(probe.subprocess, "run", return_value=response()) as run:
            probe.query(self.config()["approved"], "good.example.net.", "udp")
            args = run.call_args.args[0]
            self.assertIn("+notcp", args)
            self.assertIn("+ignore", args)
            self.assertIn("+nocdflag", args)
            self.assertEqual(6, run.call_args.kwargs["timeout"])
            probe.query(self.config()["approved"], "good.example.net.", "tcp")
            self.assertIn("+tcp", run.call_args.args[0])

    def test_report_requires_all_checks_and_never_contains_txt_values(self):
        config = self.config()
        def fake(endpoint, name, transport):
            if endpoint == config["alternate"]:
                return subprocess.CompletedProcess([], 9, ";; no servers could be reached", "")
            if name == config["negative"]:
                return response("NXDOMAIN")
            if name == config["bogus"]:
                return response("SERVFAIL", "qr rd ra")
            if name == config["canary"]["name"]:
                return response(owner=name, value=config["canary"]["value"])
            return response(owner=name, value=config["signed"]["value"])
        with patch.object(probe, "query", side_effect=fake):
            report = probe.run(config)
        self.assertTrue(report["passed"])
        self.assertEqual(10, len(report["checks"]))
        self.assertNotIn("signed-proof", json.dumps(report))
        self.assertNotIn("public-view", json.dumps(report))
        self.assertEqual("lab", report["environment"])

    def test_timeout_exception_is_failure_not_evidence_of_denial(self):
        with patch.object(probe, "query", side_effect=subprocess.TimeoutExpired("dig", 6)):
            report = probe.run(self.config())
        self.assertFalse(report["passed"])
        self.assertTrue(all(not check["passed"] for check in report["checks"]))


if __name__ == "__main__":
    unittest.main()
