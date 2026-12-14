#!/usr/bin/env python3
"""Explicit authenticated relay envelope acceptance. Never transmits DATA."""
import argparse
import ipaddress
import json
import os
from pathlib import Path
import re
import smtplib
import ssl
import stat
import sys

FIELDS = {"host", "port", "tls", "username", "password", "sender", "recipient",
          "confirm_controlled_envelope"}
LIMIT = 8192

def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError()
        result[key] = value
    return result

def safe_text(value, maximum):
    return isinstance(value, str) and 1 <= len(value) <= maximum and all(
        32 <= ord(char) <= 126 for char in value)

def mailbox(value):
    return safe_text(value, 254) and re.fullmatch(
        r"[A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9.-]+", value) is not None

def read_configuration(path):
    if not path.is_absolute():
        raise ValueError()
    with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), "rb") as stream:
        info = os.fstat(stream.fileno())
        if (not stat.S_ISREG(info.st_mode) or stat.S_IMODE(info.st_mode) != 0o600
                or info.st_uid != os.geteuid() or not 1 <= info.st_size <= LIMIT):
            raise ValueError()
        data = stream.read(LIMIT + 1)
        if len(data) != info.st_size:
            raise ValueError()
    value = json.loads(data, object_pairs_hook=unique_object)
    if not isinstance(value, dict) or set(value) != FIELDS:
        raise ValueError()
    host = value["host"]
    if not safe_text(host, 253):
        raise ValueError()
    try:
        ipaddress.ip_address(host)
    except ValueError:
        if not re.fullmatch(r"[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?", host):
            raise ValueError()
    if (type(value["port"]) is not int or not 1 <= value["port"] <= 65535
            or value["tls"] not in ("starttls", "implicit")
            or not safe_text(value["username"], 256) or not safe_text(value["password"], 1024)
            or not mailbox(value["sender"]) or not mailbox(value["recipient"])
            or value["confirm_controlled_envelope"] is not True):
        raise ValueError()
    return value

def require(code, expected):
    if code != expected:
        raise ValueError()

def reject_anonymous(client, config):
    code, _ = client.mail(config["sender"])
    if code == 250:
        code, _ = client.rcpt(config["recipient"])
    if not 500 <= code < 600:
        raise ValueError()
    require(client.rset()[0], 250)

def verify(config, ca_file=None):
    context = ssl.create_default_context(cafile=ca_file)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    args = (config["host"], config["port"])
    options = dict(timeout=5, local_hostname="rystem-probe.invalid")
    starttls = config["tls"] == "starttls"
    connection = (smtplib.SMTP(*args, **options) if starttls else
                  smtplib.SMTP_SSL(*args, context=context, **options))
    with connection as client:
        require(client.ehlo()[0], 250)
        if starttls:
            if not client.has_extn("starttls"):
                raise ValueError()
            # No real sender or credential is exposed before verified TLS.
            require(client.mail("")[0], 530)
            require(client.rset()[0], 250)
            require(client.starttls(context=context)[0], 220)
            require(client.ehlo()[0], 250)
        if not client.has_extn("auth"):
            raise ValueError()
        reject_anonymous(client, config)
        require(client.login(config["username"], config["password"])[0], 235)
        require(client.mail(config["sender"])[0], 250)
        require(client.rcpt(config["recipient"])[0], 250)
        # No DATA, BDAT, SEND, VRFY or message transmission, even on failure.
        require(client.rset()[0], 250)
    return {"tlsVerified": True, "starttlsRequired": starttls,
            "anonymousEnvelopeDenied": True, "authenticatedEnvelopeAccepted": True,
            "messageSent": False}

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("configuration", help="absolute private JSON file")
    parser.add_argument("--ca-file")
    args = parser.parse_args()
    try:
        result = verify(read_configuration(Path(args.configuration)), args.ca_file)
    except (OSError, ValueError, UnicodeError, smtplib.SMTPException):
        print("SMTP relay acceptance failed; review private configuration.", file=sys.stderr)
        return 1
    print(json.dumps(result, separators=(",", ":")))
    return 0

if __name__ == "__main__":
    sys.exit(main())
