#!/usr/bin/env python3
"""One-shot job inside the virtual network: create the runtime secrets that do not exist yet.

Wrapping keys are never replaced. Only the loopback TLS chain between the edge sidecar and the
application is renewed, when incomplete or within a year of expiry. No value is printed.
"""
import base64
import datetime
import json
import os
import secrets
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from cryptography.hazmat.primitives.serialization import pkcs12
from cryptography.x509.oid import ExtendedKeyUsageOID, NameOID

WRAPPING_KEYS = ("dkim-wrapping-key", "relay-credential-key", "dns-credential-key")
# Encrypts stored mail; only with a mail server. A lost key means lost mail.
CONTENT_KEY = "content-encryption-key"
# Written in this order; the certificate comes last so that an interrupted run is detected.
TLS_SECRETS = ("backend-ca", "backend-pfx-password", "backend-pfx")
LIFETIME = datetime.timedelta(days=3650)
RENEW_BEFORE = datetime.timedelta(days=365)
API = "?api-version=7.4"


class SeedError(Exception):
    pass


class Vault:
    """Key Vault data plane with the job's managed identity, over the private endpoint."""

    def __init__(self, vault_uri, identity_endpoint, identity_header, client_id, sleep=time.sleep):
        self.vault_uri = vault_uri
        self.identity_endpoint = identity_endpoint
        self.identity_header = identity_header
        self.client_id = client_id
        self.sleep = sleep

    def _token(self):
        query = urllib.parse.urlencode({"resource": "https://vault.azure.net", "client_id": self.client_id,
                                        "api-version": "2019-08-01"})
        request = urllib.request.Request(f"{self.identity_endpoint}?{query}",
                                         headers={"X-IDENTITY-HEADER": self.identity_header})
        with urllib.request.urlopen(request, timeout=30) as response:
            return json.load(response)["access_token"]

    def _call(self, method, name, body=None):
        # A new role assignment takes a few minutes to reach the vault.
        for attempt in range(40):
            try:
                request = urllib.request.Request(
                    f"{self.vault_uri}secrets/{name}{API}", method=method,
                    data=None if body is None else json.dumps(body).encode(),
                    headers={"Authorization": f"Bearer {self._token()}", "Content-Type": "application/json"})
                with urllib.request.urlopen(request, timeout=30) as response:
                    return json.load(response)
            except urllib.error.HTTPError as error:
                status = error.code
                error.close()
                if status == 404 and method == "GET":
                    return None
                if status not in (403, 429, 500, 502, 503):
                    raise SeedError(f"Key Vault refused {method} of secret {name} with status {status}.") from None
            except (OSError, ValueError, KeyError):
                status = "no response"
            self.sleep(15)
        raise SeedError(f"Key Vault {method} of secret {name} kept failing ({status}).")

    def get(self, name):
        return self._call("GET", name)

    def put(self, name, body):
        self._call("PUT", name, body)


def _name(common_name):
    return x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, common_name)])


def _certificate(subject, issuer, public_key, signing_key, now, authority):
    usage = x509.KeyUsage(digital_signature=not authority, content_commitment=False,
                          key_encipherment=not authority, data_encipherment=False, key_agreement=False,
                          key_cert_sign=authority, crl_sign=authority, encipher_only=False, decipher_only=False)
    return (x509.CertificateBuilder()
            .subject_name(_name(subject)).issuer_name(_name(issuer)).public_key(public_key)
            .serial_number(x509.random_serial_number())
            .not_valid_before(now - datetime.timedelta(hours=1)).not_valid_after(now + LIFETIME)
            .add_extension(x509.BasicConstraints(ca=authority, path_length=0 if authority else None), True)
            .add_extension(usage, True)
            .add_extension(x509.SubjectKeyIdentifier.from_public_key(public_key), False)
            .add_extension(x509.AuthorityKeyIdentifier.from_issuer_public_key(signing_key.public_key()), False))


def tls_chain(host, now):
    """A private authority, discarded after signing one server certificate for the loopback hop."""
    authority_key = rsa.generate_private_key(public_exponent=65537, key_size=3072)
    key = rsa.generate_private_key(public_exponent=65537, key_size=3072)
    issuer = "Rystem internal backend CA"
    authority = _certificate(issuer, issuer, authority_key.public_key(), authority_key, now, True).sign(
        authority_key, hashes.SHA256())
    certificate = (_certificate(host, issuer, key.public_key(), authority_key, now, False)
                   .add_extension(x509.ExtendedKeyUsage([ExtendedKeyUsageOID.SERVER_AUTH]), False)
                   .add_extension(x509.SubjectAlternativeName([x509.DNSName(host)]), False)
                   .sign(authority_key, hashes.SHA256()))
    password = secrets.token_urlsafe(32)
    pfx = pkcs12.serialize_key_and_certificates(
        b"backend", key, certificate, None, serialization.BestAvailableEncryption(password.encode()))
    return {
        "backend-ca": authority.public_bytes(serialization.Encoding.PEM).decode("ascii"),
        "backend-pfx-password": password,
        "backend-pfx": base64.b64encode(pfx).decode("ascii"),
    }, certificate.not_valid_after_utc


def seed(vault, host, now, content=False):
    for name in (*WRAPPING_KEYS, *([CONTENT_KEY] if content else [])):
        if vault.get(name) is None:
            vault.put(name, {"value": base64.b64encode(secrets.token_bytes(32)).decode("ascii")})
            print(f"created {name}")
        else:
            print(f"kept {name}")

    current = [vault.get(name) for name in TLS_SECRETS]
    if (all(current)
            and len({(item.get("tags") or {}).get("set") for item in current}) == 1
            and (current[-1].get("attributes") or {}).get("exp", 0) > (now + RENEW_BEFORE).timestamp()):
        print("kept backend TLS chain")
        return
    values, expires = tls_chain(host, now)
    tags = {"set": uuid.uuid4().hex}
    for name in TLS_SECRETS:
        vault.put(name, {"value": values[name], "tags": tags,
                         "attributes": {"exp": int(expires.timestamp())}})
    print("created backend TLS chain")


def main():
    try:
        vault = Vault(os.environ["VAULT_URI"], os.environ["IDENTITY_ENDPOINT"], os.environ["IDENTITY_HEADER"],
                      os.environ["AZURE_CLIENT_ID"])
        seed(vault, os.environ["BACKEND_TLS_HOST"], datetime.datetime.now(datetime.timezone.utc),
             content=os.environ.get("CONTENT_ENCRYPTION_KEY") == "create")
    except KeyError as missing:
        print(f"Missing setting {missing}.", file=sys.stderr)
        return 1
    except SeedError as error:
        print(error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
