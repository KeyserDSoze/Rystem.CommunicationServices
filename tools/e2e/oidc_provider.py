"""A disposable identity provider for the local stack (deploy/compose.e2e.yml), never a real one.

    oidc_provider.py --issuer https://HOST:PORT --cert FILE --key FILE [--port 8443]

Discovery, keys, an authorization page where the tester types who signs in, the code exchange with PKCE, and
/mail-token, which hands out an access token as a mail program would obtain one. Its signing key lives in
memory for the run. Standard library only.

It also answers as Microsoft Entra ID does for a multi-tenant application (013): one issuer per directory over
shared authorization and token endpoints, a client secret, and tid, oid and amr in the identity token.
"""
import argparse
import base64
import hashlib
import html
import json
import os
import secrets
import ssl
import time
import urllib.parse
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

EXPONENT = 65537
MAIL_AUDIENCE = "api://mail"
SHA256_PREFIX = bytes.fromhex("3031300d060960864801650304020105000420")


def encode(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def probably_prime(number):
    if number < 2 or number % 2 == 0:
        return number == 2
    odd, twos = number - 1, 0
    while odd % 2 == 0:
        odd, twos = odd // 2, twos + 1
    for _ in range(32):
        value = pow(secrets.randbelow(number - 3) + 2, odd, number)
        if value in (1, number - 1):
            continue
        for _ in range(twos - 1):
            value = value * value % number
            if value == number - 1:
                break
        else:
            return False
    return True


def prime(bits):
    while True:
        # The two highest bits are set, so that the modulus has its full length.
        candidate = secrets.randbits(bits) | (3 << (bits - 2)) | 1
        if candidate % EXPONENT != 1 and probably_prime(candidate):
            return candidate


def generate_key(bits=2048):
    first, second = prime(bits // 2), prime(bits // 2)
    while second == first:
        second = prime(bits // 2)
    return first * second, EXPONENT, pow(EXPONENT, -1, (first - 1) * (second - 1))


def encoded_digest(data, size):
    """EMSA-PKCS1-v1_5 of RFC 8017 with SHA-256, the padding of RS256."""
    digest = SHA256_PREFIX + hashlib.sha256(data).digest()
    return b"\x00\x01" + b"\xff" * (size - len(digest) - 3) + b"\x00" + digest


ENTRA = "/organizations/oauth2/v2.0"


class Provider:
    def __init__(self, issuer, key, clock=time.time, client_secret=None):
        self.issuer, self.clock, self.client_secret = issuer, clock, client_secret
        self.n, self.e, self.d = key
        self.size = (self.n.bit_length() + 7) // 8
        self.kid = encode(secrets.token_bytes(8))
        self.codes = {}

    def metadata(self):
        return {"issuer": self.issuer, "authorization_endpoint": self.issuer + "/authorize",
                "token_endpoint": self.issuer + "/token", "jwks_uri": self.issuer + "/keys",
                "response_types_supported": ["code"], "id_token_signing_alg_values_supported": ["RS256"],
                "code_challenge_methods_supported": ["S256"]}

    def keys(self):
        return {"keys": [{"kty": "RSA", "use": "sig", "kid": self.kid,
                          "n": encode(self.n.to_bytes(self.size, "big")), "e": encode(self.e.to_bytes(3, "big"))}]}

    def token(self, claims):
        now = int(self.clock())
        payload = {"iss": self.issuer, "iat": now, "nbf": now, "exp": now + 600, **claims}
        signed = ".".join(encode(json.dumps(x).encode()) for x in ({"alg": "RS256", "typ": "JWT", "kid": self.kid},
                                                                   payload))
        padded = int.from_bytes(encoded_digest(signed.encode(), self.size), "big")
        return signed + "." + encode(pow(padded, self.d, self.n).to_bytes(self.size, "big"))

    def mail_token(self, subject):
        return self.token({"sub": subject, "aud": MAIL_AUDIENCE, "scp": "mail.access"})

    def check(self, request):
        needed = ("client_id", "redirect_uri", "state", "nonce", "code_challenge")
        if (request.get("response_type") != "code" or request.get("code_challenge_method") != "S256"
                or not all(request.get(name) for name in needed)
                or not request["redirect_uri"].startswith("https://")):
            raise ValueError("Only the authorization code flow with a proof key is offered.")

    def approve(self, request, subject, email):
        """The person at the browser signs in: where the provider sends them back."""
        self.check(request)
        code = encode(secrets.token_bytes(24))
        claims = {"sub": subject, "aud": request["client_id"], "nonce": request["nonce"]}
        if email:
            claims.update(email=email, email_verified=True)
        self.codes[code] = (request, claims)
        return request["redirect_uri"] + "?" + urllib.parse.urlencode({"code": code, "state": request["state"]})

    def directory_metadata(self, directory):
        return {**self.metadata(), "issuer": f"{self.issuer}/{uuid.UUID(directory)}/v2.0",
                "authorization_endpoint": self.issuer + ENTRA + "/authorize",
                "token_endpoint": self.issuer + ENTRA + "/token"}

    def approve_directory(self, request, directory, person):
        """Sign-in of a person of a directory, who also gave a second factor there."""
        self.check(request)
        directory, person = str(uuid.UUID(directory)), str(uuid.UUID(person))
        code = encode(secrets.token_bytes(24))
        claims = {"iss": f"{self.issuer}/{directory}/v2.0", "tid": directory, "oid": person,
                  "sub": "pairwise-" + person, "aud": request["client_id"], "nonce": request["nonce"], "ver": "2.0",
                  "amr": ["pwd", "mfa"]}
        self.codes[code] = (request, claims)
        return request["redirect_uri"] + "?" + urllib.parse.urlencode({"code": code, "state": request["state"]})

    def redeem(self, form):
        request, claims = self.codes.pop(form.get("code"), (None, None))
        if request is not None and "tid" in claims and self.client_secret \
                and form.get("client_secret") != self.client_secret:
            return None
        if (request is None or form.get("grant_type") != "authorization_code"
                or form.get("client_id") != request["client_id"] or form.get("redirect_uri") != request["redirect_uri"]
                or encode(hashlib.sha256(form.get("code_verifier", "").encode()).digest()) != request["code_challenge"]):
            return None
        return {"token_type": "Bearer", "id_token": self.token(claims), "access_token": encode(secrets.token_bytes(24))}


def page(request, action="/approve", fields=(("Account", "subject", True), ("Email address", "email", False))):
    hidden = "".join(f'<input type="hidden" name="{html.escape(name)}" value="{html.escape(value)}">'
                     for name, value in request.items())
    inputs = "".join(f'<p><label>{label} <input name="{name}"{" required" if required else ""}></label></p>'
                     for label, name, required in fields)
    return ("<!doctype html><title>Stack identity provider</title><h1>Stack identity provider</h1>"
            f'<form method="get" action="{action}">{hidden}{inputs}<p><button type="submit">Sign in</button></p></form>')


def handler(provider):
    class Handler(BaseHTTPRequestHandler):
        def answer(self, status, body=b"", kind="application/json", location=None):
            self.send_response(status)
            if location:
                self.send_header("Location", location)
            self.send_header("Content-Type", kind)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)

        def document(self, value):
            self.answer(200, json.dumps(value).encode())

        def do_GET(self):
            url = urllib.parse.urlsplit(self.path)
            query = dict(urllib.parse.parse_qsl(url.query, keep_blank_values=True))
            try:
                if url.path == "/.well-known/openid-configuration":
                    self.document(provider.metadata())
                elif url.path == "/keys":
                    self.document(provider.keys())
                elif url.path == "/authorize":
                    provider.check(query)
                    self.answer(200, page(query).encode(), "text/html; charset=utf-8")
                elif url.path == "/approve":
                    subject, email = query.pop("subject", ""), query.pop("email", "")
                    if not subject:
                        raise ValueError("Who signs in is missing.")
                    self.answer(302, location=provider.approve(query, subject, email))
                elif url.path == ENTRA + "/authorize":
                    provider.check(query)
                    self.answer(200, page(query, "/organizations/approve", (("Directory ID", "directory", True),
                                ("Object ID", "person", True))).encode(), "text/html; charset=utf-8")
                elif url.path == "/organizations/approve":
                    directory, person = query.pop("directory", ""), query.pop("person", "")
                    self.answer(302, location=provider.approve_directory(query, directory, person))
                elif url.path.endswith("/v2.0/.well-known/openid-configuration"):
                    directory = url.path.split("/")[1]
                    try:
                        uuid.UUID(directory)
                    except ValueError:
                        return self.answer(404)
                    self.document(provider.directory_metadata(directory))
                elif url.path == "/mail-token" and query.get("subject"):
                    self.answer(200, provider.mail_token(query["subject"]).encode(), "text/plain")
                else:
                    self.answer(404)
            except ValueError:
                self.answer(400)

        def do_POST(self):
            length = int(self.headers.get("Content-Length") or 0)
            if self.path not in ("/token", ENTRA + "/token") or not 0 < length <= 16384:
                return self.answer(404)
            issued = provider.redeem(dict(urllib.parse.parse_qsl(self.rfile.read(length).decode())))
            if issued is None:
                return self.answer(400, b'{"error":"invalid_grant"}')
            self.document(issued)

        def log_message(self, *arguments):
            # Requests carry codes and states.
            pass

    return Handler


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--issuer", required=True)
    parser.add_argument("--cert", required=True)
    parser.add_argument("--key", required=True)
    parser.add_argument("--port", type=int, default=8443)
    options = parser.parse_args()
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(options.cert, options.key)
    provider = Provider(options.issuer, generate_key(), client_secret=os.environ.get("ENTRA_CLIENT_SECRET"))
    server = ThreadingHTTPServer(("0.0.0.0", options.port), handler(provider))
    server.socket = context.wrap_socket(server.socket, server_side=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
