"""Stands for a receiving server that took a message and returns it later (deploy/compose.e2e.yml).

    bounce_back.py --records FILE --ca FILE [--port N] < captured message

It writes a delivery status report as Postfix does, addressed to the message's Return-Path, finds the mail
server of that name in the records of the DNS stub and delivers the report over STARTTLS with the null sender.
It also offers an address that is not the platform's, which must be refused. The result is printed as JSON.
"""
import argparse
import email
import email.utils
import json
import smtplib
import ssl
import sys

import dns_stub

REPORTER = "mx.rystem-e2e-receiver.org"
STRANGER = "someone@rystem-e2e-elsewhere.org"


def report(wire):
    """The report about a captured message: (the address it goes to, its text)."""
    message = email.message_from_string(wire)
    return_path = email.utils.parseaddr(message.get("Return-Path", ""))[1]
    recipient = email.utils.parseaddr(message.get("To", ""))[1]
    if "@" not in return_path or "@" not in recipient:
        raise ValueError("The message has no return path or recipient.")
    lines = [
        f"From: MAILER-DAEMON@{REPORTER} (Mail Delivery System)",
        f"To: {return_path}",
        "Subject: Undelivered Mail Returned to Sender",
        "MIME-Version: 1.0",
        "Auto-Submitted: auto-replied",
        'Content-Type: multipart/report; report-type=delivery-status; boundary="returned"',
        "",
        "--returned",
        "Content-Type: text/plain; charset=us-ascii",
        "",
        f"This is the mail system at host {REPORTER}. The mailbox does not exist.",
        "",
        "--returned",
        "Content-Type: message/delivery-status",
        "",
        f"Reporting-MTA: dns; {REPORTER}",
        "",
        f"Final-Recipient: rfc822; {recipient}",
        "Action: failed",
        "Status: 5.1.1",
        f"Diagnostic-Code: smtp; 550 5.1.1 <{recipient}>: Recipient address",
        "    rejected: User unknown",
        "",
        "--returned",
        "Content-Type: text/rfc822-headers",
        "",
        f"To: {recipient}",
        "",
        "--returned--",
        "",
    ]
    return return_path, "\r\n".join(lines)


def mail_server(records, domain):
    """The name and address of the best published mail exchanger of a domain."""
    exchangers = records.get(dns_stub.key_of(domain, "MX"), [])
    if not exchangers:
        raise ValueError("No MX record is published for " + domain)
    host = min(exchangers, key=lambda value: int(value.split(" ")[0])).split(" ")[1]
    addresses = records.get(dns_stub.key_of(host, "A"), [])
    if not addresses:
        raise ValueError("No address record is published for " + host)
    return dns_stub.normalize(host), addresses[0]


def deliver(wire, records, ca, port):
    return_path, text = report(wire)
    name, address = mail_server(records, return_path.rsplit("@", 1)[1])
    context = ssl.create_default_context(cafile=ca)
    with smtplib.SMTP(local_hostname=REPORTER, timeout=30) as client:
        client.connect(address, port)
        # The certificate is checked against the name of the mail exchanger, not the address connected to.
        client._host = name
        client.starttls(context=context)
        version = client.sock.version()
        client.ehlo()
        client.mail("")
        refused = client.rcpt(STRANGER)[0] == 550
        client.rset()
        client.mail("")
        code, _ = client.rcpt(return_path)
        if code == 250:
            code, _ = client.data(text.encode("ascii"))
    return {"mx": name, "tls": version, "reply": code, "relayRefused": refused}


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--records", required=True)
    parser.add_argument("--ca", required=True)
    parser.add_argument("--port", type=int, default=25)
    options = parser.parse_args()
    wire = sys.stdin.buffer.read().decode("utf-8", "replace")
    print(json.dumps(deliver(wire, dns_stub.load(options.records), options.ca, options.port)))


if __name__ == "__main__":
    main()
