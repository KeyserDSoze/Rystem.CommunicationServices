"""Verify a captured message's DKIM signature against the TXT record published in the stub.
Reads the message from standard input. Exits non-zero unless it verifies and a changed body does not."""
import json
import sys

import dkim

records = json.load(open("/records/records.json"))
wire = sys.stdin.buffer.read().replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
asked = []


def lookup(name, timeout=5):
    name = name.decode().rstrip(".").lower()
    asked.append(name)
    values = records.get(name)
    return values[0].encode() if values else None


def verifies(message):
    return dkim.verify(message, dnsfunc=lookup, minkey=2048)


headers, separator, body = wire.partition(b"\r\n\r\n")
if not separator or not body or not verifies(wire):
    sys.exit("DKIM signature does not verify against the published record.")
if verifies(headers + separator + b"changed " + body):
    sys.exit("A changed body still verifies.")
print(json.dumps({"verified": True, "record": asked[0]}))
