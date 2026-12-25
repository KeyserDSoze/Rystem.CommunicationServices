"""Stands for another organization's mail server writing to a mailbox of the stack (deploy/compose.e2e.yml).

    send_mail.py --records FILE --ca FILE [--port N] < {"from": "...", "to": "...", "subject": "...", "body": "...", "via": "..."}

It finds the mail server of the recipient's domain in the records of the DNS stub and delivers over STARTTLS,
as a server would. The replies of the envelope and of the data are printed as JSON.
"""
import argparse
import email.utils
import json
import smtplib
import ssl
import sys
from email.message import EmailMessage

import dns_stub
from bounce_back import mail_server


def message(request):
    text = EmailMessage()
    text["From"] = request["from"]
    text["To"] = request["to"]
    text["Subject"] = request["subject"]
    text["Date"] = email.utils.formatdate()
    text["Message-ID"] = email.utils.make_msgid(domain=request["from"].rsplit("@", 1)[1])
    text.set_content(request["body"])
    return text.as_bytes(policy=text.policy.clone(linesep="\r\n"))


def reply(code, text):
    return f"{code} {text.decode('ascii', 'replace')}"


def deliver(request, records, ca, port):
    # "via" asks a domain's server about a recipient of another domain, as a relay attempt does.
    name, address = mail_server(records, request.get("via") or request["to"].rsplit("@", 1)[1])
    context = ssl.create_default_context(cafile=ca)
    with smtplib.SMTP(local_hostname="mx." + request["from"].rsplit("@", 1)[1], timeout=30) as client:
        client.connect(address, port)
        client._host = name
        client.starttls(context=context)
        client.ehlo()
        client.mail(request["from"])
        code, text = client.rcpt(request["to"])
        result = {"mx": name, "recipient": reply(code, text), "data": None}
        if code == 250:
            result["data"] = reply(*client.data(message(request)))
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--records", required=True)
    parser.add_argument("--ca", required=True)
    parser.add_argument("--port", type=int, default=25)
    options = parser.parse_args()
    print(json.dumps(deliver(json.load(sys.stdin), dns_stub.load(options.records), options.ca, options.port)))


if __name__ == "__main__":
    main()
