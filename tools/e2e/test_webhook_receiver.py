"""The lab application that receives webhooks checks them with the verifier a customer can copy."""
import importlib.util
import json
import unittest

import webhook_receiver

_spec = importlib.util.spec_from_file_location("verify_signature", webhook_receiver.DEFAULT_VERIFIER)
verifier = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(verifier)

SECRET = "whsec_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8="
ID = "evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10"
AT = 1798113600
BODY = json.dumps({"specVersion": "1", "id": ID, "type": "webhook.test", "data": {}}).encode()


def headers(body=BODY, identifier=ID, timestamp=AT, secret=SECRET):
    return {"webhook-id": identifier, "webhook-timestamp": str(timestamp),
            "webhook-signature": verifier.sign(secret, identifier, str(timestamp), body)}


class Application(unittest.TestCase):
    def setUp(self):
        self.application = webhook_receiver.Application(verifier, clock=lambda: AT)
        self.application.configure(secrets=[SECRET])

    def test_a_signed_request_is_kept_with_what_it_said(self):
        self.assertEqual(200, self.application.receive("/hook", headers(), BODY))
        [kept] = self.application.requests()
        self.assertEqual(("/hook", ID, "webhook.test", None, 200),
                         tuple(kept[name] for name in ("path", "id", "type", "refused", "answered")))
        self.assertEqual(json.loads(BODY), kept["body"])

    def test_a_request_that_does_not_verify_is_refused_and_says_why(self):
        self.assertEqual(401, self.application.receive("/hook", headers(), BODY + b" "))
        [kept] = self.application.requests()
        self.assertEqual("the signature does not match", kept["refused"])

    def test_it_answers_as_asked_for_as_many_times_as_asked(self):
        self.application.configure(status=500, times=2)
        self.assertEqual([500, 500, 200], [self.application.receive("/hook", headers(), BODY) for _ in range(3)])

    def test_no_secret_is_ever_given_back(self):
        self.application.receive("/hook", headers(), BODY)
        self.assertNotIn(SECRET[6:], json.dumps(self.application.requests()))


if __name__ == "__main__":
    unittest.main()
