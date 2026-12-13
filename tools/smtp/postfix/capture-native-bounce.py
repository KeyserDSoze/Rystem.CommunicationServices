"""Disposable isolated mixed-recipient lab only. No production queue acquisition."""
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
RETURN_PATH = "feedback@lab.test"
RECIPIENTS = ["first@lab.test", "second@lab.test"]
MAX_BYTES = 65536


def capture(container, cert, directory, existing_token=None):
    if not re.fullmatch(r"rystem-postfix-relay-[a-z0-9]+", container):
        raise RuntimeError("Not a disposable lab container")
    directory = pathlib.Path(directory)
    if not directory.is_dir() or directory.stat().st_mode & 0o777 != 0o700 or any(directory.iterdir()):
        raise RuntimeError("Expected empty private lab directory")

    def docker(*args):
        return subprocess.run(["docker", "exec", container, *args], check=True,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=5).stdout

    def rows():
        return [json.loads(line) for line in docker("postqueue", "-j").splitlines()]

    def private_write(name, data):
        with (directory / name).open("xb") as file:
            file.write(data)
        (directory / name).chmod(0o600)

    if existing_token is None and rows():
        raise RuntimeError("Expected fresh isolated queue")
    for address, port in zip(RECIPIENTS, (2526, 2527)):
        if docker("postmap", "-q", address, "hash:/etc/postfix/lab-transport").strip() != f"smtp:[127.0.0.1]:{port}".encode():
            raise RuntimeError("Unexpected mixed lab transport")
    if docker("postconf", "-h", "backwards_bounce_logfile_compatibility").strip() != b"no":
        raise RuntimeError("Unexpected bounce format")
    generation = str(uuid.uuid4())
    if existing_token is not None:
        # Positive SMTP acceptance and empty initial queue established by the
        # native outbox test. No second submission or report-derived token.
        if not re.fullmatch(r"[0-9a-f]{32}", existing_token):
            raise RuntimeError("Invalid native lab token")
        token = existing_token
        queue_id = None
    else:
        token = uuid.uuid4().hex
        with smtplib.SMTP(HOST, 25, timeout=5) as client:
            client.ehlo()
            client.starttls(context=ssl.create_default_context(cafile=cert))
            client.ehlo()
            if not client.has_extn("dsn"):
                raise RuntimeError("Expected DSN support")
            if client.mail(RETURN_PATH, ["RET=HDRS", "ENVID=" + token])[0] != 250:
                raise RuntimeError("Synthetic MAIL rejected")
            for recipient in RECIPIENTS:
                if client.rcpt(recipient, ["NOTIFY=FAILURE,DELAY", "ORCPT=rfc822;" + recipient])[0] != 250:
                    raise RuntimeError("Synthetic RCPT rejected")
            code, response = client.data(
                "From: sender@mail.test\r\nTo: first@lab.test, second@lab.test\r\n"
                "Subject: Synthetic mixed permanent outcome\r\n"
                "Message-ID: <" + uuid.uuid4().hex + "@mail.test>\r\n\r\nSynthetic content.\r\n")
            match = re.fullmatch(rb"2\.0\.0 Ok: queued as ([A-Za-z0-9]{5,40})", response)
            if code != 250 or match is None:
                raise RuntimeError("Expected original DATA queue ID")
            queue_id = match.group(1).decode("ascii")

    deadline = time.monotonic() + 40
    envelope = None
    while time.monotonic() < deadline:
        pending = rows()
        if len(pending) > 1:
            raise RuntimeError("Unexpected mixed lab queue")
        if len(pending) == 1 and pending[0]["queue_name"] == "deferred":
            row = pending[0]
            if queue_id is None:
                queue_id = row["queue_id"]
                if not re.fullmatch(r"[A-Za-z0-9]{5,40}", queue_id):
                    raise RuntimeError("Invalid native queue identity")
            if (row["queue_id"] != queue_id or row["sender"] != RETURN_PATH
                    or sorted(item["address"] for item in row["recipients"]) != RECIPIENTS):
                raise RuntimeError("Unexpected initial queue identity")
            envelope = docker("postcat", "-e", "-q", queue_id)
            if (not 0 < len(envelope) <= MAX_BYTES
                    or [line for line in envelope.splitlines() if line.startswith(b"named_attribute: envelope_id=")]
                    != [b"named_attribute: envelope_id=" + token.encode()]
                    or envelope != docker("postcat", "-e", "-q", queue_id)):
                raise RuntimeError("Unstable or mismatched original envelope")
            break
        time.sleep(0.25)
    if envelope is None:
        raise RuntimeError("Both original recipients did not defer")

    docker("touch", "/run/rystem-lab-hard")
    try:
        docker("postqueue", "-i", queue_id)
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            ready = docker("sh", "-c", "if test -f /run/rystem-lab-secondary-ready; then echo ready; fi").strip()
            paths = docker("find", "/var/spool/postfix/bounce", "-type", "f", "-name", queue_id).decode("ascii").splitlines()
            if len(paths) > 1:
                raise RuntimeError("Unexpected multiple bounce records")
            if ready == b"ready" and len(paths) == 1:
                path = paths[0]
                if not re.fullmatch(r"/var/spool/postfix/bounce/(?:[A-Za-z0-9]/)?" + re.escape(queue_id), path):
                    raise RuntimeError("Unexpected native bounce path")
                outcome = docker("cat", "--", path)
                if not 0 < len(outcome) <= MAX_BYTES or outcome != docker("cat", "--", path):
                    raise RuntimeError("Unstable native bounce record")
                active = rows()
                if not any(row["queue_id"] == queue_id and row["queue_name"] == "active" for row in active):
                    raise RuntimeError("Original queue no longer active")
                result = subprocess.run(["docker", "logs", container], check=True,
                                        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=5)
                log = result.stdout.decode("utf-8", "replace")
                bounced = [line for line in log.splitlines()
                           if re.search(r"postfix/smtp\[\d+\]: " + re.escape(queue_id) + r": ", line)
                           and "to=<first@lab.test>" in line
                           and re.search(r"relay=[^,]*\[127\.0\.0\.1\]:2526,", line)
                           and "dsn=5.1.1, status=bounced" in line]
                if len(bounced) != 1:
                    time.sleep(0.25)
                    continue
                private_write("envelope.txt", envelope)
                private_write("bounce.txt", outcome)
                private_write("identity.txt", (queue_id + "\n" + generation + "\n" + token + "\n").encode())
                print("Captured stable native permanent bounce while original mixed queue remained active")
                return
            time.sleep(0.25)
        raise RuntimeError("Native bounce capture did not complete before bounded gate")
    finally:
        docker("touch", "/run/rystem-lab-secondary-release")


if __name__ == "__main__":
    capture(*sys.argv[1:])
