"""Synthetic no-open-relay controls against the isolated Postfix instance."""
import smtplib
import ssl
import sys
import time

HOST = "172.30.234.10"


def connect():
    for _ in range(40):
        try:
            return smtplib.SMTP(HOST, 25, timeout=3)
        except (OSError, smtplib.SMTPException):
            time.sleep(0.5)
    raise RuntimeError("Postfix lab did not become ready")


def check(cert):
    with connect() as client:
        client.ehlo()
        code, _ = client.mail("sender@mail.test")
        if code != 530:
            raise AssertionError("Postfix accepted MAIL without mandatory TLS")

    context = ssl.create_default_context(cafile=cert)
    with connect() as client:
        client.ehlo()
        client.starttls(context=context)
        client.ehlo()
        for address in ("outside@example.org", "unknown@lab.test"):
            code, _ = client.mail("sender@mail.test")
            if code != 250:
                raise AssertionError("TLS MAIL probe failed")
            code, _ = client.rcpt(address)
            if not 500 <= code < 600:
                raise AssertionError(f"Unexpected synthetic recipient response: {address}: SMTP {code}")
            client.rset()
        # Positive recipient control: no DATA, so no additional message.
        code, _ = client.mail("sender@mail.test")
        if code != 250:
            raise AssertionError("Positive MAIL probe failed")
        for address in ("first@lab.test", "second@lab.test"):
            code, _ = client.rcpt(address)
            if code != 250:
                raise AssertionError(f"Configured synthetic recipient rejected: {address}: SMTP {code}")
        client.rset()
    print("Postfix mandatory TLS, external/unknown recipient refusal and local recipient controls passed")


if __name__ == "__main__":
    check(sys.argv[1])
