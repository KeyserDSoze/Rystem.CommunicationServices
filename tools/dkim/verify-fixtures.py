"""Independently verify synthetic .NET DKIM wire fixtures; no network lookups."""
import argparse
from pathlib import Path
import dkim


def check(directory):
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


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    check(parser.parse_args().directory)
