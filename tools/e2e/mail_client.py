"""Stands for a mail program of one user of the stack (deploy/compose.e2e.yml).

    mail_client.py --ca FILE < {"action": "read" | "send", "user": "...", "password": "...", ...}

"read" signs in over IMAP with implicit TLS and returns the folders and the messages of the inbox.
"send" signs in over SMTP, with implicit TLS or STARTTLS ("security": "tls" | "starttls"), writes one message
and, when it was accepted, keeps a copy in Sent over IMAP, as mail programs do.
"signin" signs in over both without writing anything, with "password" or with the "token" of an identity
provider (OAUTHBEARER over IMAP, XOAUTH2 over SMTP). The answers are printed as JSON; neither is ever printed.
"""
import argparse
import email
import email.policy
import email.utils
import imaplib
import json
import re
import smtplib
import ssl
import sys
import time
from email.message import EmailMessage

IMAP = ("imap.rystem-e2e-bounce.org", 9930)
SMTP = "smtp.rystem-e2e-bounce.org"
SMTP_PORTS = {"tls": 4650, "starttls": 5870}


def sign_in(request, context):
    """The signed-in IMAP connection, or None when the server refuses the password."""
    client = imaplib.IMAP4_SSL(*IMAP, ssl_context=context, timeout=30)
    try:
        client.login(request["user"], request["password"])
    except imaplib.IMAP4.error:
        client.shutdown()
        return None
    return client


def expect(answer):
    status, data = answer
    if status != "OK":
        raise RuntimeError(f"The IMAP server answered {status}.")
    return data


def folders(client):
    """Folder name to its attributes."""
    listed = (re.match(rb'\((?P<flags>[^)]*)\) "/" "?(?P<name>[^"]*)"?$', line) for line in expect(client.list()))
    return {item["name"].decode(): item["flags"].decode().split() for item in listed if item}


def read(request, context):
    client = sign_in(request, context)
    if client is None:
        return {"signedIn": False}
    with client:
        names = sorted(folders(client))
        expect(client.select("INBOX"))
        messages = []
        for uid in expect(client.uid("SEARCH", "ALL"))[0].split():
            wire = expect(client.uid("FETCH", uid, "(BODY.PEEK[])"))[0][1]
            message = email.message_from_bytes(wire, policy=email.policy.default)
            messages.append({"from": str(message["From"]), "subject": str(message["Subject"]),
                             "messageId": str(message["Message-ID"]),
                             "text": message.get_body(("plain",)).get_content()})
    return {"signedIn": True, "folders": names, "messages": messages}


def compose(request):
    message = EmailMessage()
    message["From"] = request["from"]
    message["To"] = request["to"]
    message["Subject"] = request["subject"]
    message["Date"] = email.utils.formatdate()
    message["Message-ID"] = email.utils.make_msgid(domain=request["from"].rsplit("@", 1)[1])
    if request.get("inReplyTo"):
        message["In-Reply-To"] = message["References"] = request["inReplyTo"]
    message.set_content(request["body"])
    return message.as_bytes(policy=message.policy.clone(linesep="\r\n"))


def sign_in_only(request, context):
    """Whether IMAP and submission accept the password or the token."""
    user, token = request["user"], request.get("token")
    reading = imaplib.IMAP4_SSL(*IMAP, ssl_context=context, timeout=30)
    try:
        if token:
            # RFC 7628: a refusal is a challenge that the client answers with a single control character.
            answers = iter([f"n,a={user},\x01auth=Bearer {token}\x01\x01".encode()])
            reading.authenticate("OAUTHBEARER", lambda _: next(answers, b"\x01"))
        else:
            reading.login(user, request["password"])
        read_access = True
    except imaplib.IMAP4.error:
        read_access = False
    reading.shutdown()
    with smtplib.SMTP_SSL(SMTP, SMTP_PORTS["tls"], local_hostname="client.example.test", timeout=30,
                          context=context) as sending:
        sending.ehlo()
        try:
            if token:
                sending.auth("XOAUTH2", lambda challenge=None:
                             "" if challenge else f"user={user}\x01auth=Bearer {token}\x01\x01")
            else:
                sending.login(user, request["password"])
            send_access = True
        except smtplib.SMTPAuthenticationError:
            send_access = False
    return {"imap": read_access, "smtp": send_access}


def reply(code, text):
    return f"{code} {text.decode('ascii', 'replace')}"


def send(request, context):
    security = request["security"]
    connect = smtplib.SMTP_SSL if security == "tls" else smtplib.SMTP
    options = {"context": context} if security == "tls" else {}
    result = {"signedIn": False, "plaintextAuth": None, "sender": None, "recipient": None, "data": None, "kept": False}
    wire = compose(request)
    with connect(SMTP, SMTP_PORTS[security], local_hostname="client.example.test", timeout=30, **options) as client:
        client.ehlo()
        if security == "starttls":
            # A password must not even be offered before the connection is encrypted.
            result["plaintextAuth"] = client.has_extn("auth")
            client.starttls(context=context)
            client.ehlo()
        try:
            client.login(request["user"], request["password"])
        except smtplib.SMTPAuthenticationError:
            return result
        result["signedIn"] = True
        code, text = client.mail(request["from"])
        result["sender"] = reply(code, text)
        if code != 250:
            return result
        code, text = client.rcpt(request["to"])
        result["recipient"] = reply(code, text)
        if code != 250:
            return result
        try:
            code, text = client.data(wire)
        except smtplib.SMTPDataError as error:
            code, text = error.smtp_code, error.smtp_error
        result["data"] = reply(code, text)
    if code == 250:
        keeper = sign_in(request, context)
        with keeper:
            sent = next(name for name, flags in folders(keeper).items() if "\\Sent" in flags)
            expect(keeper.append(sent, "(\\Seen)", imaplib.Time2Internaldate(time.time()), wire))
            result["kept"] = expect(keeper.select(sent, readonly=True))[0] != b"0"
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--ca", required=True)
    options = parser.parse_args()
    request = json.load(sys.stdin)
    context = ssl.create_default_context(cafile=options.ca)
    actions = {"read": read, "send": send, "signin": sign_in_only}
    print(json.dumps(actions[request["action"]](request, context)))


if __name__ == "__main__":
    main()
