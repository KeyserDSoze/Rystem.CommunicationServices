"""Disposable Postfix lab ONLY: advance the single previously captured queue to failure.

The queue identity comes from the original SMTP DATA response, never from the DSN.
The operator-controlled loopback sink and local relay log are independent of the
report; no general production provenance or remote address-existence claim.
"""
import json
import pathlib
import re
import subprocess
import sys
import time
from email import policy
from email.parser import BytesParser

MAX_WIRE = 128 * 1024
RECIPIENT = "first@lab.test"
MAILDIR = "/var/mail/lab/feedback/new"


def exact(group, name, *expected_values):
    values = group.get_all(name, [])
    if len(values) != 1 or str(values[0]).strip() not in expected_values:
        raise RuntimeError("Unexpected actual DSN field: " + name)


def exact_recipient(group, name):
    # Postfix prints Final-Recipient with a space, but Original-Recipient can
    # reproduce the exact SMTP ORCPT value (rfc822;address, without a space).
    # No case folding, address rewriting or generic whitespace normalization.
    exact(group, name, "rfc822;" + RECIPIENT, "rfc822; " + RECIPIENT)


def self_test():
    def group(value):
        return BytesParser(policy=policy.default).parsebytes(value + b"\r\n\r\n")

    for valid in (b"rfc822;first@lab.test", b"rfc822; first@lab.test"):
        exact_recipient(group(b"Original-Recipient: " + valid), "Original-Recipient")
    for invalid in (
        b"Original-Recipient: rfc822;First@lab.test",
        b"Original-Recipient: rfc822; second@lab.test",
        b"Original-Recipient: x400;first@lab.test",
        b"Original-Recipient: rfc822;  first@lab.test",
        b"Original-Recipient: rfc822;first@lab.test\r\nOriginal-Recipient: rfc822;first@lab.test",
        b"Final-Recipient: rfc822;first@lab.test",
    ):
        try:
            exact_recipient(group(invalid), "Original-Recipient")
        except RuntimeError:
            continue
        raise AssertionError("Invalid synthetic original recipient was accepted")
    print("Permanent DSN exact recipient self-test passed")


def capture(container, snapshot_directory):
    if not re.fullmatch(r"rystem-postfix-relay-[a-z0-9]+", container):
        raise RuntimeError("Not a disposable lab container name")
    directory = pathlib.Path(snapshot_directory)
    queue_id, generation, token = (directory / "identity.txt").read_text(encoding="ascii").splitlines()
    if not re.fullmatch(r"[A-Za-z0-9]{5,40}", queue_id) or not re.fullmatch(r"[0-9a-f]{32}", token):
        raise RuntimeError("Invalid original lab identity")

    def docker(*args):
        return subprocess.run(["docker", "exec", container, *args], check=True,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=5).stdout

    # Exact same original queue and unchanged captured envelope, no new submission.
    rows = [json.loads(line) for line in docker("postqueue", "-j").splitlines()]
    if (len(rows) != 1 or rows[0]["queue_id"] != queue_id
            or rows[0]["queue_name"] != "deferred"
            or rows[0]["sender"] != "feedback@lab.test"
            or [item["address"] for item in rows[0]["recipients"]] != [RECIPIENT]
            or docker("postcat", "-e", "-q", queue_id) != (directory / "envelope.txt").read_bytes()):
        raise RuntimeError("Original lab queue generation changed")
    if docker("sh", "-c", "if test -d /var/mail/lab/feedback/new; then find /var/mail/lab/feedback/new -type f; fi").strip():
        raise RuntimeError("Feedback mailbox is not empty")
    docker("touch", "/run/rystem-lab-hard")
    subprocess.run(["docker", "exec", container, "python3", "/lab-defer-sink.py", "--hard-probe"],
                   check=True, timeout=20)
    docker("postqueue", "-i", queue_id)

    deadline = time.monotonic() + 45
    while time.monotonic() < deadline:
        files = docker("sh", "-c", "if test -d /var/mail/lab/feedback/new; then find /var/mail/lab/feedback/new -type f; fi").decode("ascii").splitlines()
        if len(files) > 1:
            raise RuntimeError("Unexpected multiple feedback messages")
        if len(files) == 1 and not docker("postqueue", "-j").strip():
            path = files[0]
            if not re.fullmatch(re.escape(MAILDIR) + r"/[A-Za-z0-9._,=:-]{1,200}", path):
                raise RuntimeError("Invalid feedback Maildir entry")
            # Verify local delivery-agent outcome, not report-supplied X-Queue-ID.
            result = subprocess.run(["docker", "logs", container], check=True,
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=5)
            log = result.stdout.decode("utf-8", "replace")
            bounced = [line for line in log.splitlines()
                       if re.search(r"postfix/smtp\[\d+\]: " + re.escape(queue_id) + r": ", line)
                       and "to=<first@lab.test>" in line
                       and re.search(r"relay=[^,]*\[127\.0\.0\.1\]:2526,", line)
                       and "dsn=5.1.1, status=bounced" in line]
            if len(bounced) != 1:
                raise RuntimeError("Expected exactly one authoritative local permanent outcome")
            notices = re.findall(r"postfix/qmgr\[\d+\]: " + re.escape(queue_id) +
                                 r": sender non-delivery notification: ([A-Za-z0-9]{5,40})", log)
            # Postfix bounce(8) emits the notification ID (different process name
            # from qmgr on supported versions). Require a unique exact binding.
            notices += re.findall(r"postfix/bounce\[\d+\]: " + re.escape(queue_id) +
                                  r": sender non-delivery notification: ([A-Za-z0-9]{5,40})", log)
            if len(notices) != 1 or notices[0] == queue_id:
                raise RuntimeError("Expected a distinct locally generated notification ID")
            delivered = [line for line in log.splitlines()
                         if re.search(r"postfix/virtual\[\d+\]: " + re.escape(notices[0]) + r": ", line)
                         and "to=<feedback@lab.test>" in line
                         and "relay=virtual," in line
                         and "dsn=2.0.0, status=sent" in line]
            if len(delivered) != 1:
                raise RuntimeError("Expected locally delivered notification with matching queue ID")
            raw = docker("cat", "--", path)
            if not 0 < len(raw) <= MAX_WIRE or b"\r" in raw or not raw.endswith(b"\n"):
                raise RuntimeError("Unsupported lab Maildir line format")
            wire = raw.replace(b"\n", b"\r\n")
            if len(wire) > MAX_WIRE:
                raise RuntimeError("Oversized normalized lab DSN")
            message = BytesParser(policy=policy.default).parsebytes(wire)
            if (message.get_content_type() != "multipart/report"
                    or message.get_param("report-type") != "delivery-status"):
                raise RuntimeError("Expected actual delivery-status report")
            parts = list(message.iter_parts())
            if len(parts) != 3 or parts[1].get_content_type() != "message/delivery-status":
                raise RuntimeError("Unexpected real DSN MIME layout")
            # Only fixed structural categories, never field values, addresses,
            # tokens, boundaries or human diagnostic content. Useful if strict
            # production extraction rejects a supported Postfix package layout.
            def encoding_category(entity):
                values = entity.get_all("Content-Transfer-Encoding", [])
                if not values:
                    return "absent"
                if len(values) != 1:
                    return "duplicate"
                value = str(values[0]).strip().lower()
                return value if value in ("7bit", "8bit", "binary", "base64", "quoted-printable") else "other"

            def type_category(entity):
                value = entity.get_content_type()
                return value if value in ("multipart/report", "text/plain", "message/delivery-status",
                                          "text/rfc822-headers", "message/rfc822") else "other"

            def duplicate_categories(entity):
                names = [name.lower() for name in entity.keys()]
                duplicates = set(name for name in names if names.count(name) > 1)
                known = {"received", "return-path", "delivered-to", "x-original-to",
                         "content-type", "content-transfer-encoding", "mime-version"}
                return sorted((duplicates & known) | ({"other"} if duplicates - known else set()))

            print("DSN MIME structure:",
                  [(type_category(entity), encoding_category(entity), duplicate_categories(entity))
                   for entity in [message, *parts]])
            print("DSN wire strictly ASCII:", all(byte in (9, 10, 13) or 32 <= byte <= 126 for byte in wire))
            print("DSN boundary length:", len(message.get_boundary() or ""))
            groups = parts[1].get_payload()
            if len(groups) != 2:
                raise RuntimeError("Expected one recipient in actual DSN")

            exact(groups[0], "Original-Envelope-Id", token)
            exact_recipient(groups[1], "Final-Recipient")
            exact_recipient(groups[1], "Original-Recipient")
            exact(groups[1], "Action", "failed")
            exact(groups[1], "Status", "5.1.1")
            # The separate local evidence above fixes token, recipient and outcome;
            # only after matching the actual report expose it to the .NET test.
            (directory / "hard-dsn.eml").write_bytes(wire)
            print("Verified actual permanent DSN from the original synthetic queue generation")
            return
        time.sleep(0.5)
    raise RuntimeError("Expected exactly one local hard-bounce DSN and empty queue")


if __name__ == "__main__":
    if sys.argv[1:] == ["--self-test"]:
        self_test()
    else:
        capture(*sys.argv[1:])
