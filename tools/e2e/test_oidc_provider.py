"""The identity provider of the local stack behaves as the platform expects one to."""
import base64
import hashlib
import http.client
import json
import threading
import unittest
import urllib.parse
from http.server import ThreadingHTTPServer

import oidc_provider

ISSUER = "https://id.stack.test:8443"
REDIRECT = "https://my.stack.test/api/user/oidc/callback"
VERIFIER = "v" * 43
CHALLENGE = base64.urlsafe_b64encode(hashlib.sha256(VERIFIER.encode()).digest()).rstrip(b"=").decode()


def part(text):
    return base64.urlsafe_b64decode(text + "=" * (-len(text) % 4))


def asked(**changes):
    return {"response_type": "code", "client_id": "mail-settings", "redirect_uri": REDIRECT, "state": "s-1",
            "nonce": "n-1", "code_challenge": CHALLENGE, "code_challenge_method": "S256", **changes}


class Provider(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.key = oidc_provider.generate_key(1024)

    def setUp(self):
        self.now = 1_000_000
        self.provider = oidc_provider.Provider(ISSUER, self.key, clock=lambda: self.now)

    def claims(self, token):
        header, payload, signature = token.split(".")
        published = self.provider.keys()["keys"][0]
        n, e = int.from_bytes(part(published["n"]), "big"), int.from_bytes(part(published["e"]), "big")
        size = (n.bit_length() + 7) // 8
        expected = oidc_provider.encoded_digest((header + "." + payload).encode(), size)
        self.assertEqual(expected, pow(int.from_bytes(part(signature), "big"), e, n).to_bytes(size, "big"))
        self.assertEqual(("RS256", published["kid"]), (json.loads(part(header))["alg"], json.loads(part(header))["kid"]))
        return json.loads(part(payload))

    def redeem(self, redirect, **changes):
        code = urllib.parse.parse_qs(urllib.parse.urlsplit(redirect).query)["code"][0]
        return self.provider.redeem({"grant_type": "authorization_code", "client_id": "mail-settings", "code": code,
                                     "code_verifier": VERIFIER, "redirect_uri": REDIRECT, **changes})

    def test_its_endpoints_are_under_its_issuer(self):
        metadata = self.provider.metadata()
        self.assertEqual(ISSUER, metadata["issuer"])
        for name in ("authorization_endpoint", "token_endpoint", "jwks_uri"):
            self.assertTrue(metadata[name].startswith(ISSUER + "/"), name)

    def test_the_code_becomes_a_signed_identity_token_once(self):
        redirect = self.provider.approve(asked(), "subject-anna", "anna@mail.test")
        self.assertTrue(redirect.startswith(REDIRECT + "?"))
        self.assertEqual(["s-1"], urllib.parse.parse_qs(urllib.parse.urlsplit(redirect).query)["state"])
        claims = self.claims(self.redeem(redirect)["id_token"])
        self.assertEqual((ISSUER, "mail-settings", "subject-anna", "n-1", "anna@mail.test", True),
                         tuple(claims[x] for x in ("iss", "aud", "sub", "nonce", "email", "email_verified")))
        self.assertGreater(claims["exp"], self.now)
        self.assertIsNone(self.redeem(redirect))

    def test_a_code_needs_the_verifier_the_client_and_the_redirect_of_the_request(self):
        for changes in ({"code_verifier": "w" * 43}, {"client_id": "other"}, {"redirect_uri": REDIRECT + "x"}):
            self.assertIsNone(self.redeem(self.provider.approve(asked(), "subject-anna", ""), **changes), changes)

    def test_only_the_code_flow_with_a_proof_key_is_offered(self):
        for changes in ({"response_type": "token"}, {"code_challenge_method": "plain"}, {"redirect_uri": "http://x.test"}):
            with self.assertRaises(ValueError):
                self.provider.approve(asked(**changes), "subject-anna", "")

    def test_mail_programs_get_a_token_for_the_mail_audience(self):
        claims = self.claims(self.provider.mail_token("subject-anna"))
        self.assertEqual((ISSUER, "api://mail", "subject-anna", "mail.access"),
                         tuple(claims[x] for x in ("iss", "aud", "sub", "scp")))

    def test_it_answers_over_http_and_shows_nothing_unescaped(self):
        server = ThreadingHTTPServer(("127.0.0.1", 0), oidc_provider.handler(self.provider))
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)

        def ask(method, path, body=None):
            connection = http.client.HTTPConnection("127.0.0.1", server.server_port, timeout=5)
            connection.request(method, path, body, {"Content-Type": "application/x-www-form-urlencoded"} if body else {})
            response = connection.getresponse()
            result = response.status, response.getheader("Location"), response.read().decode()
            connection.close()
            return result

        self.assertEqual(ISSUER, json.loads(ask("GET", "/.well-known/openid-configuration")[2])["issuer"])
        status, _, page = ask("GET", "/authorize?" + urllib.parse.urlencode(asked(state='"><script>')))
        self.assertEqual(200, status)
        self.assertNotIn("<script>", page)
        status, location, _ = ask("GET", "/approve?" + urllib.parse.urlencode({**asked(), "subject": "s", "email": ""}))
        self.assertEqual(302, status)
        code = urllib.parse.parse_qs(urllib.parse.urlsplit(location).query)["code"][0]
        status, _, answer = ask("POST", "/token", urllib.parse.urlencode({"grant_type": "authorization_code",
            "client_id": "mail-settings", "code": code, "code_verifier": VERIFIER, "redirect_uri": REDIRECT}))
        self.assertEqual(200, status)
        self.assertIn("id_token", json.loads(answer))
        self.assertEqual(2, ask("GET", "/mail-token?subject=subject-anna")[2].count("."))  # header.payload.signature
        self.assertEqual(404, ask("GET", "/unknown")[0])


DIRECTORY, PERSON = "d1e2c3b4-0000-4000-8000-000000000001", "a1b2c3d4-0000-4000-8000-000000000002"


class Directories(unittest.TestCase):
    """The same provider shaped like Microsoft Entra ID, for the sign-in of customer administrators (013)."""

    @classmethod
    def setUpClass(cls):
        cls.key = oidc_provider.generate_key(1024)

    def setUp(self):
        self.provider = oidc_provider.Provider(ISSUER, self.key, client_secret="synthetic-client-secret")

    def serve(self):
        server = ThreadingHTTPServer(("127.0.0.1", 0), oidc_provider.handler(self.provider))
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)

        def ask(method, path, body=None):
            connection = http.client.HTTPConnection("127.0.0.1", server.server_port, timeout=5)
            connection.request(method, path, body, {"Content-Type": "application/x-www-form-urlencoded"} if body else {})
            response = connection.getresponse()
            result = response.status, response.getheader("Location"), response.read().decode()
            connection.close()
            return result

        return ask

    def sign_in(self, ask, directory=DIRECTORY, person=PERSON):
        return ask("GET", "/organizations/approve?" + urllib.parse.urlencode(
            {**asked(client_id="portal"), "directory": directory, "person": person}))

    def redeem(self, ask, location, secret="synthetic-client-secret"):
        code = urllib.parse.parse_qs(urllib.parse.urlsplit(location).query)["code"][0]
        return ask("POST", "/organizations/oauth2/v2.0/token", urllib.parse.urlencode({
            "grant_type": "authorization_code", "client_id": "portal", "code": code, "code_verifier": VERIFIER,
            "redirect_uri": REDIRECT, **({"client_secret": secret} if secret else {})}))

    def test_each_directory_has_its_own_issuer_over_shared_endpoints(self):
        ask = self.serve()
        metadata = json.loads(ask("GET", f"/{DIRECTORY}/v2.0/.well-known/openid-configuration")[2])
        self.assertEqual(f"{ISSUER}/{DIRECTORY}/v2.0", metadata["issuer"])
        self.assertEqual(ISSUER + "/organizations/oauth2/v2.0/authorize", metadata["authorization_endpoint"])
        self.assertEqual(ISSUER + "/organizations/oauth2/v2.0/token", metadata["token_endpoint"])
        self.assertEqual(ISSUER + "/keys", metadata["jwks_uri"])
        self.assertEqual(404, ask("GET", "/common/v2.0/.well-known/openid-configuration")[0])
        status, _, page = ask("GET", "/organizations/oauth2/v2.0/authorize?" + urllib.parse.urlencode(asked()))
        self.assertEqual(200, status)
        self.assertIn('action="/organizations/approve"', page)

    def test_the_identity_token_names_the_directory_the_person_and_the_second_factor(self):
        ask = self.serve()
        status, location, _ = self.sign_in(ask)
        self.assertEqual(302, status)
        status, _, answer = self.redeem(ask, location)
        self.assertEqual(200, status)
        claims = json.loads(part(json.loads(answer)["id_token"].split(".")[1]))
        self.assertEqual((f"{ISSUER}/{DIRECTORY}/v2.0", DIRECTORY, PERSON, "portal", "n-1", ["pwd", "mfa"]),
                         tuple(claims[x] for x in ("iss", "tid", "oid", "aud", "nonce", "amr")))
        self.assertNotIn("email", claims)

    def test_the_code_needs_the_client_secret_and_identifiers_are_identifiers(self):
        ask = self.serve()
        for secret in ("", "another-secret"):
            self.assertEqual(400, self.redeem(ask, self.sign_in(ask)[1], secret)[0], secret)
        self.assertEqual(400, self.sign_in(ask, directory="contoso")[0])
        self.assertEqual(400, self.sign_in(ask, person="maria")[0])


if __name__ == "__main__":
    unittest.main()
