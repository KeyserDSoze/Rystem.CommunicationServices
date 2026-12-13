"""Finish only the disposable mixed queue previously captured by the native bounce lab."""
import json
import pathlib
import re
import subprocess
import sys
import time
from email import policy
from email.parser import BytesParser

MAX_WIRE = 128 * 1024
MAILDIR = "/var/mail/lab/feedback/new"


def complete(container, directory):
    if not re.fullmatch(r"rystem-postfix-relay-[a-z0-9]+", container):
        raise RuntimeError("Not a disposable lab container")
    directory = pathlib.Path(directory)
    queue_id, generation, token = (directory / "identity.txt").read_text(encoding="ascii").splitlines()
    if not re.fullmatch(r"[A-Za-z0-9]{5,40}", queue_id) or not re.fullmatch(r"[0-9a-f]{32}", token):
        raise RuntimeError("Invalid original lab identity")
    if not (directory / "bounce.txt").is_file() or not (directory / "envelope.txt").is_file():
        raise RuntimeError("Native evidence must precede completion")

    def docker(*args):
        return subprocess.run(["docker", "exec", container, *args], check=True,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=5).stdout

    def rows():
        return [json.loads(line) for line in docker("postqueue", "-j").splitlines()]

    def mailbox(path):
        # Both path values are fixed lab constants, not report-derived.
        return docker("sh", "-c", 'if test -d "$1"; then find "$1" -type f; fi', "lab", path).decode("ascii").splitlines()

    if docker("postconf", "-h", "virtual_transport").strip() != b"virtual":
        raise RuntimeError("Unexpected local mailbox transport")
    if docker("postmap", "-q", "second@lab.test", "hash:/etc/postfix/lab-transport").strip() != b"smtp:[127.0.0.1]:2527":
        raise RuntimeError("Unexpected original secondary route")
    # After releasing the bounded gate, only the original second recipient may
    # remain deferred. A locally generated first-recipient DSN may already have
    # been delivered; do not assume when Postfix flushes its bounce record.
    deadline = time.monotonic() + 40
    while time.monotonic() < deadline:
        pending = rows()
        if len(pending) == 1 and pending[0]["queue_name"] == "deferred":
            row = pending[0]
            if (row["queue_id"] != queue_id or row["sender"] != "feedback@lab.test"
                    or [item["address"] for item in row["recipients"]] != ["second@lab.test"]):
                raise RuntimeError("Unexpected remaining queue identity")
            break
        time.sleep(0.25)
    else:
        raise RuntimeError("Expected sole original remaining deferred recipient")
    if mailbox("/var/mail/lab/second/new") or mailbox("/var/mail/lab/first/new"):
        raise RuntimeError("Unexpected prior local recipient delivery")
    # Fixed local-only lab route change. Keep the failed first recipient mapped
    # to its loopback failure sink; the listed second mailbox uses virtual.
    docker("sh", "-c", "printf '%s\\n' 'first@lab.test smtp:[127.0.0.1]:2526' > /etc/postfix/lab-transport")
    docker("postmap", "/etc/postfix/lab-transport")
    docker("postfix", "reload")
    docker("postqueue", "-i", queue_id)

    deadline = time.monotonic() + 60
    while time.monotonic() < deadline:
        notices = mailbox(MAILDIR)
        successful = mailbox("/var/mail/lab/second/new")
        if len(notices) > 1 or len(successful) > 1 or mailbox("/var/mail/lab/first/new"):
            raise RuntimeError("Unexpected duplicate or wrong local delivery")
        if len(notices) == 1 and len(successful) == 1 and not rows():
            path = notices[0]
            if not re.fullmatch(re.escape(MAILDIR) + r"/[A-Za-z0-9._,=:-]{1,200}", path):
                raise RuntimeError("Invalid feedback Maildir entry")
            result = subprocess.run(["docker", "logs", container], check=True,
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=5)
            log = result.stdout.decode("utf-8", "replace")
            bounced = [line for line in log.splitlines()
                       if re.search(r"postfix/smtp\[\d+\]: " + re.escape(queue_id) + r": ", line)
                       and "to=<first@lab.test>" in line
                       and re.search(r"relay=[^,]*\[127\.0\.0\.1\]:2526,", line)
                       and "dsn=5.1.1, status=bounced" in line]
            delivered = [line for line in log.splitlines()
                         if re.search(r"postfix/virtual\[\d+\]: " + re.escape(queue_id) + r": ", line)
                         and "to=<second@lab.test>" in line
                         and "relay=virtual," in line and "dsn=2.0.0, status=sent" in line]
            ids = re.findall(r"postfix/(?:qmgr|bounce)\[\d+\]: " + re.escape(queue_id) +
                             r": sender non-delivery notification: ([A-Za-z0-9]{5,40})", log)
            if len(bounced) != 1 or len(delivered) != 1 or len(ids) != 1 or ids[0] == queue_id:
                raise RuntimeError("Missing exact independent local outcomes and notification identity")
            feedback = [line for line in log.splitlines()
                        if re.search(r"postfix/virtual\[\d+\]: " + re.escape(ids[0]) + r": ", line)
                        and "to=<feedback@lab.test>" in line
                        and "relay=virtual," in line and "dsn=2.0.0, status=sent" in line]
            if len(feedback) != 1:
                raise RuntimeError("Missing exact local notification delivery")
            raw = docker("cat", "--", path)
            if not 0 < len(raw) <= MAX_WIRE or b"\r" in raw or not raw.endswith(b"\n"):
                raise RuntimeError("Unsupported lab Maildir line format")
            wire = raw.replace(b"\n", b"\r\n")
            if len(wire) > MAX_WIRE:
                raise RuntimeError("Oversized normalized lab DSN")
            message = BytesParser(policy=policy.default).parsebytes(wire)
            if message.get_content_type() != "multipart/report" or message.get_param("report-type") != "delivery-status":
                raise RuntimeError("Expected actual delivery-status report")
            parts = list(message.iter_parts())
            if len(parts) != 3 or parts[1].get_content_type() != "message/delivery-status":
                raise RuntimeError("Unexpected real DSN MIME layout")
            groups = parts[1].get_payload()
            if len(groups) != 2:
                raise RuntimeError("Expected only the permanently failed recipient")
            for group, field, expected in (
                (groups[0], "Original-Envelope-Id", (token,)),
                (groups[1], "Original-Recipient", ("rfc822;first@lab.test", "rfc822; first@lab.test")),
                (groups[1], "Final-Recipient", ("rfc822;first@lab.test", "rfc822; first@lab.test")),
                (groups[1], "Action", ("failed",)),
                (groups[1], "Status", ("5.1.1",)),
            ):
                values = group.get_all(field, [])
                if len(values) != 1 or str(values[0]).strip() not in expected:
                    raise RuntimeError("Unexpected actual mixed DSN field: " + field)
            target = directory / "hard-dsn.eml"
            with target.open("xb") as file:
                file.write(wire)
            target.chmod(0o600)
            print("Verified actual mixed-recipient DSN and successful local second delivery")
            return
        time.sleep(0.25)
    raise RuntimeError("Mixed original queue did not complete with one local DSN")


if __name__ == "__main__":
    complete(*sys.argv[1:])
