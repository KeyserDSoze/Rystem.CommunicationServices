"""Verify the synthetic copies actually delivered to both Postfix Maildirs."""
import email
import email.policy
import sys
from pathlib import Path
import dkim


def check(directory, mail, hosted=False):
    fixture = "hosted" if hosted else "postfix"
    original = (directory / (fixture + ".eml")).read_bytes()
    owner = (directory / (fixture + ".owner")).read_text().strip().encode("ascii") + b"."
    txt = (directory / (fixture + ".txt")).read_text().strip().encode("ascii")

    def dnsfunc(request, timeout=5):
        return txt if request.lower() == owner.lower() else None

    def verify(wire):
        return dkim.verify(wire, dnsfunc=dnsfunc, minkey=2048)

    if not hosted and not verify(original):
        raise AssertionError("Original synthetic message signature invalid")
    expected = email.message_from_bytes(original, policy=email.policy.default)
    for mailbox in ("first", "second"):
        files = list((mail / mailbox / "new").iterdir())
        if len(files) != 1 or not files[0].is_file():
            raise AssertionError("Expected exactly one delivered message per mailbox")
        # Maildir may use LF line endings and Postfix adds trace headers.
        wire = files[0].read_bytes().replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
        if not verify(wire):
            raise AssertionError("Delivered Postfix copy failed independent DKIM verification")
        actual = email.message_from_bytes(wire, policy=email.policy.default)
        for header in ("From", "To", "Subject", "Message-ID"):
            if actual[header] != expected[header]:
                raise AssertionError("Delivered signed header differs")
        if actual.get_payload(decode=True) != expected.get_payload(decode=True):
            raise AssertionError("Delivered payload differs")
        subject = b"Synthetic Postfix acceptance"
        if subject not in wire or verify(wire.replace(subject, b"Tampered Postfix acceptance", 1)):
            raise AssertionError("Delivered subject tamper control failed")
        headers, body = wire.split(b"\r\n\r\n", 1)
        if not body or verify(headers + b"\r\n\r\n" + (b"A" if body[:1] != b"A" else b"B") + body[1:]):
            raise AssertionError("Delivered body tamper control failed")
        print(mailbox + ": delivered Postfix copy verified independently")


if __name__ == "__main__":
    check(Path(sys.argv[1]), Path(sys.argv[2]), hosted="--hosted" in sys.argv[3:])
