"""Independently verify synthetic .NET DKIM wire fixtures; no network lookups."""
import argparse
from pathlib import Path
import dkim


def tamper_name(wire):
    # A character well inside the sender name, in a quoted string or an encoded word.
    at = (b"\r\n" + wire).index(b"\r\nFrom: ") + len(b"From: ") + 12
    return wire[:at] + (b"A" if wire[at:at + 1] != b"A" else b"B") + wire[at + 1:]


def check_names(directory):
    for name in ("name-ascii", "name-unicode"):
        message = (directory / (name + ".eml")).read_bytes()
        owner = (directory / (name + ".owner")).read_text().strip().encode("ascii") + b"."
        txt = (directory / (name + ".txt")).read_text().strip().encode("ascii")

        def dnsfunc(request, timeout=5):
            return txt if request.lower() == owner.lower() else None

        if not dkim.verify(message, dnsfunc=dnsfunc, minkey=2048):
            raise AssertionError(name + ": independent DKIM verification failed")
        if dkim.verify(tamper_name(message), dnsfunc=dnsfunc, minkey=2048):
            raise AssertionError(name + ": sender name tamper control failed")
        print(name + ": independent DKIM verification and sender name tamper control passed")


def check_attachments(directory):
    message = (directory / "attachments.eml").read_bytes()
    owner = (directory / "attachments.owner").read_text().strip().encode("ascii") + b"."
    txt = (directory / "attachments.txt").read_text().strip().encode("ascii")

    def dnsfunc(request, timeout=5):
        return txt if request.lower() == owner.lower() else None

    if not dkim.verify(message, dnsfunc=dnsfunc, minkey=2048):
        raise AssertionError("attachments: independent DKIM verification failed")
    # One character of a file, halfway through the message.
    at = message.index(b"\r\n", len(message) // 2) + 2
    if message.index(b"\r\n", at) - at != 76:
        raise AssertionError("attachments: no line of a file halfway through")
    other = b"A" if message[at:at + 1] != b"A" else b"B"
    if dkim.verify(message[:at] + other + message[at + 1:], dnsfunc=dnsfunc, minkey=2048):
        raise AssertionError("attachments: file tamper control failed")
    print(f"attachments: {len(message)} bytes independently verified; file tamper control passed")


def check(directory):
    check_names(directory)
    for name in ("plain", "multipart"):
        message = (directory / (name + ".eml")).read_bytes()
        owner = (directory / (name + ".owner")).read_text().strip().encode("ascii") + b"."
        txt = (directory / (name + ".txt")).read_text().strip().encode("ascii")

        def dnsfunc(request, timeout=5):
            return txt if request.lower() == owner.lower() else None

        def verify(wire):
            return dkim.verify(wire, dnsfunc=dnsfunc, minkey=2048)

        if not verify(message):
            raise AssertionError(name + ": independent DKIM verification failed")
        for before, after in (
            (b"Synthetic body", b"Tampered body"),
            (b"Synthetic DKIM test", b"Tampered subject"),
            (b"sender@mail.example.net", b"other@mail.example.net"),
        ):
            if before not in message or verify(message.replace(before, after, 1)):
                raise AssertionError(name + ": tamper control failed")
        if name == "multipart":
            if b"AQIDBA==" not in message or verify(message.replace(b"AQIDBA==", b"AQIDBQ==", 1)):
                raise AssertionError("multipart: attachment tamper control failed")
        if dkim.verify(message, dnsfunc=lambda *a, **k: None, minkey=2048):
            raise AssertionError(name + ": missing DNS key accepted")
        # A valid signature must not verify against the other fixture\'s key.
        other = "multipart" if name == "plain" else "plain"
        wrong_txt = (directory / (other + ".txt")).read_text().strip().encode("ascii")
        if dkim.verify(message, dnsfunc=lambda *a, **k: wrong_txt, minkey=2048):
            raise AssertionError(name + ": unrelated DNS key accepted")
        print(name + ": independent DKIM verification and tamper controls passed")


def check_smtp(directory):
    for name in ("smtp-starttls", "smtp-implicit", "smtp-dsn", "smtp-html", "smtp-alternative", "smtp-roles", "smtp-hosted-roles", "smtp-idn",
                 "smtp-name", "smtp-name-unicode"):
        wire = (directory / (name + ".eml")).read_bytes()
        owner = (directory / (name + ".owner")).read_text().strip().encode("ascii") + b"."
        txt = (directory / (name + ".txt")).read_text().strip().encode("ascii")

        def dnsfunc(request, timeout=5):
            return txt if request.lower() == owner.lower() else None

        def verify(message):
            return dkim.verify(message, dnsfunc=dnsfunc, minkey=2048)

        if not verify(wire):
            raise AssertionError(name + ": received wire failed independent DKIM verification")
        subject = b"Synthetic SMTP acceptance"
        if subject not in wire or verify(wire.replace(subject, b"Tampered SMTP acceptance", 1)):
            raise AssertionError(name + ": subject tamper control failed")
        # Alter a base64 body character without altering MIME framing.
        headers, body = wire.split(b"\r\n\r\n", 1)
        if not body or verify(headers + b"\r\n\r\n" + (b"A" if body[:1] != b"A" else b"B") + body[1:]):
            raise AssertionError(name + ": body tamper control failed")
        if dkim.verify(wire, dnsfunc=lambda *a, **k: None, minkey=2048):
            raise AssertionError(name + ": missing DNS key accepted")
        if name.startswith("smtp-name") or name == "smtp-hosted-roles":
            if verify(tamper_name(wire)):
                raise AssertionError(name + ": sender name tamper control failed")
        if name.endswith("-roles"):
            headers = wire.split(b"\r\n\r\n", 1)[0].lower()
            if b"\r\nbcc:" in headers or b"hidden@" in wire or b"secret@" in wire:
                raise AssertionError(name + ": Bcc recipient disclosed")
            for before, after in ((b"copy@example.org", b"othr@example.org"), (b"replies@example.net", b"tampers@example.net")):
                if before not in wire or verify(wire.replace(before, after, 1)):
                    raise AssertionError(name + ": address header tamper control failed")
        print(name + ": received wire independently verified; tamper controls passed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--smtp", action="store_true", help="require TLS and DSN capture fixtures")
    parser.add_argument("--attachments", action="store_true", help="require the message with 50 MiB of files too")
    args = parser.parse_args()
    (check_smtp if args.smtp else check)(args.directory)
    if args.attachments:
        check_attachments(args.directory)
