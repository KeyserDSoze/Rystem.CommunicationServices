import importlib.util
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import MagicMock, patch

spec = importlib.util.spec_from_file_location("relay_probe", Path(__file__).with_name("verify-relay.py"))
probe = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)

CONFIG = {"host": "relay.example.test", "port": 587, "tls": "starttls",
          "username": "synthetic", "password": "synthetic-secret",
          "sender": "sender@example.test", "recipient": "recipient@example.test",
          "confirm_controlled_envelope": True}

class RelayProbeTests(unittest.TestCase):
    def client(self):
        client = MagicMock()
        client.__enter__.return_value = client
        client.__exit__.return_value = False
        client.ehlo.return_value = (250, b"")
        client.rset.return_value = (250, b"")
        client.has_extn.return_value = True
        client.starttls.return_value = (220, b"")
        client.mail.side_effect = [(530, b""), (250, b""), (250, b"")]
        client.rcpt.side_effect = [(554, b""), (250, b"")]
        client.login.return_value = (235, b"")
        return client

    def test_starttls_and_same_envelope_controls(self):
        client = self.client()
        with patch.object(probe.smtplib, "SMTP", return_value=client):
            result = probe.verify(CONFIG)
        self.assertTrue(result["authenticatedEnvelopeAccepted"])
        self.assertFalse(result["messageSent"])
        self.assertEqual([x.args for x in client.mail.call_args_list],
                         [("",), (CONFIG["sender"],), (CONFIG["sender"],)])
        self.assertEqual([x.args for x in client.rcpt.call_args_list],
                         [(CONFIG["recipient"],), (CONFIG["recipient"],)])
        client.login.assert_called_once_with(CONFIG["username"], CONFIG["password"])
        client.data.assert_not_called()
        client.sendmail.assert_not_called()
        names = [c[0] for c in client.method_calls]
        self.assertLess(names.index("starttls"), names.index("login"))

    def test_anonymous_acceptance_and_missing_tls_fail_before_credentials(self):
        for failure in ("anonymous", "tls", "plaintext"):
            client = self.client()
            if failure == "anonymous":
                client.rcpt.side_effect = [(250, b"")]
            elif failure == "tls":
                client.has_extn.return_value = False
            else:
                client.mail.side_effect = [(250, b"")]
            with patch.object(probe.smtplib, "SMTP", return_value=client):
                with self.assertRaises(ValueError):
                    probe.verify(CONFIG)
            client.login.assert_not_called()
            client.data.assert_not_called()

    def test_implicit_tls_uses_ssl_and_no_plaintext_probe(self):
        client = self.client()
        client.mail.side_effect = [(550, b""), (250, b"")]
        client.rcpt.side_effect = [(250, b"")]
        with patch.object(probe.smtplib, "SMTP_SSL", return_value=client) as factory:
            result = probe.verify(dict(CONFIG, tls="implicit", port=465))
        self.assertFalse(result["starttlsRequired"])
        self.assertTrue(factory.call_args.kwargs["context"].check_hostname)
        client.starttls.assert_not_called()
        client.data.assert_not_called()

    def test_private_configuration_and_explicit_confirmation(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "probe.json"
            path.write_text(json.dumps(CONFIG))
            path.chmod(0o600)
            self.assertEqual(probe.read_configuration(path), CONFIG)
            path.chmod(0o644)
            with self.assertRaises(ValueError):
                probe.read_configuration(path)
            path.chmod(0o600)
            path.write_text(json.dumps(dict(CONFIG, confirm_controlled_envelope=False)))
            with self.assertRaises(ValueError):
                probe.read_configuration(path)
            path.write_text(json.dumps(CONFIG)[:-1] + ',"host":"duplicate"}')
            with self.assertRaises(ValueError):
                probe.read_configuration(path)
            alias = path.with_name("alias")
            alias.symlink_to(path)
            with self.assertRaises(OSError):
                probe.read_configuration(alias)
