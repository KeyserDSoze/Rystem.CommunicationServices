"""Disposable lab ONLY: capture one synthetic queue generation and local defer record.

No shell interpolation, external SMTP, arbitrary mailbox acquisition, production privilege
helper or log-derived trust. The fresh isolated container and controlled submission
are the lab provenance. Never use this script on a real mail queue.
"""
import json
import pathlib
import re
import smtplib
import ssl
import subprocess
import sys
import time
import uuid

HOST = "172.30.234.10"
RECIPIENT = "first@lab.test"
RETURN_PATH = "feedback@lab.test"
MAX_BYTES = 65536


def capture(container, cert, directory):
    if not re.fullmatch(r"rystem-postfix-relay-[a-z0-9]+", container):
        raise RuntimeError("Not a disposable lab container name")
    directory = pathlib.Path(directory)
    if not directory.is_dir() or any(directory.iterdir()):
        raise RuntimeError("Expected empty lab snapshot directory")

    def docker(*args):
        return subprocess.run(
            ["docker", "exec", container, *args], check=True,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=5
        ).stdout

    # Assert a fresh queue and the intended synthetic transport before submission.
    if (docker("postconf", "-h", "virtual_transport").strip() != b"virtual"
            or docker("postconf", "-h", "transport_maps").strip() != b"hash:/etc/postfix/lab-transport"
            or docker("postmap", "-q", RECIPIENT, "hash:/etc/postfix/lab-transport").strip()
            != b"smtp:[127.0.0.1]:2526"
            or docker("postconf", "-h", "backwards_bounce_logfile_compatibility").strip() != b"no"):
        raise RuntimeError("Unexpected lab transport")
    # Confirm the loopback sink is available and returns the intended response
    # before queueing anything. No DATA is accepted by the sink.
    docker("python3", "-c",
           "import smtplib; c=smtplib.SMTP('127.0.0.1',2526,timeout=5); "
           "assert c.ehlo()[0]==250; assert c.mail('feedback@lab.test')[0]==250; "
           "code, reply=c.rcpt('first@lab.test'); assert code==450 and reply.startswith(b'4.2.0 '); c.quit()")
    if docker("postqueue", "-j").strip():
        raise RuntimeError("Expected empty lab queue")
    token = uuid.uuid4().hex
    generation = str(uuid.uuid4())
    context = ssl.create_default_context(cafile=cert)
    with smtplib.SMTP(HOST, 25, timeout=5) as client:
        client.ehlo()
        client.starttls(context=context)
        client.ehlo()
        if not client.has_extn("dsn"):
            raise RuntimeError("Lab relay lacks DSN")
        code, _ = client.mail(RETURN_PATH, ["RET=HDRS", "ENVID=" + token])
        if code != 250:
            raise RuntimeError("Synthetic MAIL rejected")
        code, _ = client.rcpt(RECIPIENT, ["NOTIFY=FAILURE,DELAY", "ORCPT=rfc822;" + RECIPIENT])
        if code != 250:
            raise RuntimeError("Synthetic RCPT rejected")
        code, response = client.data(
            "From: sender@mail.test\r\nTo: first@lab.test\r\n"
            "Subject: Synthetic defer capture\r\n"
            "Message-ID: <" + uuid.uuid4().hex + "@mail.test>\r\n\r\n"
            "Synthetic laboratory content.\r\n")
        match = re.fullmatch(rb"2\.0\.0 Ok: queued as ([A-Za-z0-9]{5,40})", response)
        if code != 250 or match is None:
            raise RuntimeError("Expected single queue ID from DATA acceptance")
        queue_id = match.group(1).decode("ascii")

    # Wait for the original queue generation to settle in deferred, with a matching
    # local delivery-agent outcome; a long backoff prevents another delivery cycle.
    deadline = time.monotonic() + 40
    while time.monotonic() < deadline:
        rows = [json.loads(line) for line in docker("postqueue", "-j").splitlines()]
        if len(rows) == 1 and rows[0]["queue_id"] == queue_id and rows[0]["queue_name"] == "deferred":
            row = rows[0]
            if row["sender"] != RETURN_PATH or [r["address"] for r in row["recipients"]] != [RECIPIENT]:
                raise RuntimeError("Unexpected original envelope")
            paths = docker("find", "/var/spool/postfix/defer", "-type", "f", "-name", queue_id).decode("ascii").splitlines()
            if len(paths) == 1:
                path = paths[0]
                if not re.fullmatch(r"/var/spool/postfix/defer/(?:[A-Za-z0-9]/)?" + re.escape(queue_id), path):
                    raise RuntimeError("Unexpected defer path")
                envelope = docker("postcat", "-e", "-q", queue_id)
                outcome = docker("cat", "--", path)
                if not 0 < len(envelope) <= MAX_BYTES or not 0 < len(outcome) <= MAX_BYTES:
                    raise RuntimeError("Snapshot size out of bounds")
                # Detect concurrent changes; this is a controlled lab, not a general
                # safe live-capture protocol. No log or queue ID from the DSN is used.
                if envelope != docker("postcat", "-e", "-q", queue_id) or outcome != docker("cat", "--", path):
                    raise RuntimeError("Unstable lab snapshot")
                (directory / "envelope.txt").write_bytes(envelope)
                (directory / "defer.txt").write_bytes(outcome)
                (directory / "identity.txt").write_text(queue_id + "\n" + generation + "\n" + token + "\n", encoding="ascii")
                # Structural diagnostics only: never emit token, queue ID, recipient
                # or diagnostic text. Helpful if a package update changes the format.
                def field_name(line, separator):
                    name = line.split(separator, 1)[0]
                    if not re.fullmatch(rb"[a-z_]{1,40}", name):
                        return "unrecognized-record"
                    return name.decode("ascii")

                envelope_fields = [
                    field_name(line, b":")
                    if not line.startswith(b"***") else "marker"
                    for line in envelope.splitlines() if line
                ]
                outcome_fields = [
                    field_name(line, b" = ")
                    if b" = " in line else "unrecognized-record"
                    for line in outcome.splitlines() if line
                ]
                print("Captured one stable synthetic deferred queue generation")
                print("Envelope field types:", envelope_fields)
                print("Defer field types:", outcome_fields)
                return
        time.sleep(0.5)
    raise RuntimeError("Synthetic Postfix message did not settle in deferred queue")


if __name__ == "__main__":
    capture(*sys.argv[1:])
