#!/usr/bin/env python3
"""Check a webhook of Rystem Communication Services, with the standard library only (docs/webhooks.md).

    verify-signature.py --test-vector
    RYSTEM_WEBHOOK_SECRET=whsec_... verify-signature.py --id evt_... --timestamp 1798113600 \\
        --signature "v1,..." < body

The body is read exactly as it arrived. During a rotation give both secrets, separated by a space.
"""
import argparse
import base64
import hashlib
import hmac
import json
import os
import sys
import time

TOLERANCE_SECONDS = 300
VECTOR = {
    "id": "evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10", "timestamp": "1798113600",
    "body": (b'{"specVersion":"1","id":"evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10","type":"webhook.test",'
             b'"occurredAt":"2026-12-24T12:00:00Z","tenantId":"22222222-2222-4222-8222-222222222222","data":{}}'),
    "signatures": {
        "whsec_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=": "v1,xIFw1pZoMA7Dt+TURk2V064AIa0BS15kTwmjHzHBFM8=",
        "whsec_ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8=": "v1,rvNap0amUtosRufGpLcCS38KdlhnAZNzGuCFfnIieQM=",
    },
}


def sign(secret, identifier, timestamp, body):
    """The signature header value of one secret."""
    key = base64.b64decode(secret.removeprefix("whsec_"), validate=True)
    signed = f"{identifier}.{timestamp}.".encode("ascii") + body
    return "v1," + base64.b64encode(hmac.new(key, signed, hashlib.sha256).digest()).decode("ascii")


def verify(secrets, identifier, timestamp, signature, body, now=None):
    """None when the request is genuine and recent, otherwise why it is refused. Remember the accepted webhook-id:
    a delivery can arrive twice."""
    now = time.time() if now is None else now
    if not (identifier and timestamp and signature):
        return "a header is missing"
    if not (timestamp.isascii() and timestamp.isdigit()) or abs(now - int(timestamp)) > TOLERANCE_SECONDS:
        return "the timestamp is too far from this clock"
    given = [entry.encode() for entry in signature.split(" ") if entry.startswith("v1,")]
    expected = [sign(secret, identifier, timestamp, body).encode() for secret in secrets]
    # Every pair is compared, in constant time each.
    if not sum(hmac.compare_digest(one, other) for one in expected for other in given):
        return "the signature does not match"
    try:
        document = json.loads(body)
    except ValueError:
        return "the body is not JSON"
    if not isinstance(document, dict) or document.get("id") != identifier:
        return "the id of the body differs from webhook-id"
    return None


def check_vector():
    for secret, expected in VECTOR["signatures"].items():
        if sign(secret, VECTOR["id"], VECTOR["timestamp"], VECTOR["body"]) != expected or verify(
                [secret], VECTOR["id"], VECTOR["timestamp"], expected, VECTOR["body"], int(VECTOR["timestamp"])):
            return False
    return True


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--test-vector", action="store_true", help="check the published example")
    parser.add_argument("--id", help="the webhook-id header")
    parser.add_argument("--timestamp", help="the webhook-timestamp header")
    parser.add_argument("--signature", help="the webhook-signature header")
    parser.add_argument("--now", type=int, help="seconds since 1970, to check a recorded request")
    options = parser.parse_args(arguments)
    if options.test_vector:
        passed = check_vector()
        print("The test vector verifies." if passed else "The test vector does not verify.")
        return 0 if passed else 1
    secrets = os.environ.get("RYSTEM_WEBHOOK_SECRET", "").split()
    if not secrets:
        parser.error("set RYSTEM_WEBHOOK_SECRET")
    try:
        refused = verify(secrets, options.id, options.timestamp, options.signature, sys.stdin.buffer.read(),
                         options.now)
    except ValueError:
        refused = "a secret is not one of this service"
    print("valid" if refused is None else "refused: " + refused)
    return 0 if refused is None else 1


if __name__ == "__main__":
    sys.exit(main())
