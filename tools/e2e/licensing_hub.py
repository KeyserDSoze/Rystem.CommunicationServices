"""A stand-in for Licensing Hub in the local stack (deploy/compose.e2e.yml), never a real one.

    licensing_hub.py --cert FILE --key FILE --platform HOST --platform-name NAME --ca FILE [--port 8443]

What the platform calls: confirm, status, consumption and reconciliation, with the IP API key. What a tester asks, under /test:
a purchase or a lifecycle event, sent to the platform's public edge as a signed webhook, and what was reported.
The keys come from HUB_API_KEY, HUB_WEBHOOK_KEY and HUB_SIGNING_SECRET. Standard library only; state in memory.
"""
import argparse
import datetime
import hashlib
import hmac
import http.client
import json
import os
import socket
import ssl
import threading
import time
import urllib.parse
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PREFIX = "/api/public/marketplace/"
MAXIMUM_BODY = 65536
# Emails included, and the price of each one beyond them in PAU: the stand-in's own figures.
INCLUDED = 1000
PAU_PER_EMAIL = 2
MONTHLY_PAU = 2900
# action of the tester -> (status at Microsoft, event)
ACTIONS = {"suspend": ("Suspended", "subscription.suspended"),
           "reinstate": ("Subscribed", "subscription.reinstated"),
           "unsubscribe": ("Unsubscribed", "subscription.unsubscribed")}


def error(status, code):
    return status, {"error": {"code": code, "message": "Refused by the stand-in.", "correlationId": "stand-in"}}


class Hub:
    def __init__(self, api_key, webhook_key, signing_secret, deliver, clock=time.time):
        self.api_key, self.webhook_key, self.signing_secret = api_key, webhook_key, signing_secret
        self.deliver, self.clock = deliver, clock
        self.subscriptions, self.reports = {}, {}
        self.lock = threading.Lock()

    def moment(self, seconds=None):
        value = self.clock() if seconds is None else seconds
        return datetime.datetime.fromtimestamp(value, datetime.timezone.utc).isoformat()

    def marketplace(self, identifier, item):
        return {"subscriptionId": identifier, "offerId": "stack-offer", "planId": "business", "quantity": 1,
                "status": item["status"], "isTest": True, "isFreeTrial": False,
                "term": {"startDate": item["start"], "endDate": None}}

    def send(self, kind, event_id, body):
        stamp = str(int(self.clock()))
        signature = hmac.new(self.signing_secret.encode(), f"{stamp}.{event_id}.{kind}.".encode() + body,
                             hashlib.sha256).hexdigest()
        return self.deliver({"Content-Type": "application/json", "X-API-Key": self.webhook_key,
                             "X-Agic-Signature": f"t={stamp},v1={signature}", "X-Agic-Event-Id": event_id,
                             "X-Agic-Event-Type": kind, "X-Agic-Idempotency-Key": "stand-in:" + event_id}, body)

    def purchase(self, request):
        identifier = str(request["subscriptionId"])
        with self.lock:
            item = self.subscriptions.setdefault(identifier, {
                "status": "PendingFulfillmentStart", "confirmed": False, "start": self.moment(),
                "organization": str(request["organization"])})
        body = json.dumps({
            "schemaVersion": "1.1", "submissionId": str(uuid.uuid4()), "status": "deploying",
            "generatedAt": self.moment(),
            "activatedBy": {"objectId": str(request["objectId"]), "tenantId": str(request["tenantId"])},
            "tenant": {"tenantId": str(request["tenantId"]), "tenantName": item["organization"]},
            "customer": {"tenantId": str(request["tenantId"]), "tenantName": item["organization"]},
            "marketplace": self.marketplace(identifier, item), "form": {"values": {}}, "urls": {}}).encode()
        return 200, {"webhook": self.send("landing.submitted", str(uuid.uuid4()), body)}

    def change(self, request):
        identifier = str(request["subscriptionId"])
        status, kind = ACTIONS[request["action"]]
        with self.lock:
            item = self.subscriptions.get(identifier)
            if item is None:
                return error(404, "subscription_not_found")
            item["status"] = status
        event_id = str(uuid.uuid4())
        body = json.dumps({"schemaVersion": "1.0", "eventId": event_id, "eventType": kind,
                           "occurredAt": self.moment(), "idempotencyKey": "stand-in:" + event_id,
                           "context": {"marketplace": self.marketplace(identifier, item)}}).encode()
        return 200, {"webhook": self.send(kind, event_id, body)}

    def reported(self, identifier):
        return [body for body in self.reports.values() if body["subscriptionId"] == identifier]

    def state(self, identifier):
        with self.lock:
            item = self.subscriptions.get(identifier)
            if item is None:
                return error(404, "subscription_not_found")
            reported = self.reported(identifier)
            return 200, {"status": item["status"], "confirmed": item["confirmed"], "reports": len(reported),
                         "units": sum(body["quantity"] for body in reported)}

    def confirm(self, identifier):
        with self.lock:
            item = self.subscriptions.get(identifier)
            if item is None:
                return error(404, "subscription_not_found")
            if item["status"] not in ("PendingFulfillmentStart", "Subscribed"):
                return error(409, "subscription_not_active")
            item["status"], item["confirmed"] = "Subscribed", True
            return 200, {"status": "active", "subscriptionId": identifier}

    def status(self, identifier):
        with self.lock:
            item = self.subscriptions.get(identifier)
            if item is None:
                return error(404, "license_not_found")
            used = sum(body["quantity"] for body in self.reported(identifier))
            end = self.moment(self.clock() + 30 * 86400)
            return 200, {
                "subscriptionId": identifier, "offerId": "stack-offer", "planId": "business",
                "marketplaceStatus": item["status"],
                "licenseStatus": "active" if item["status"] == "Subscribed" else "suspended" if
                item["status"] == "Suspended" else "pending",
                "allowances": [{"tagCode": "email_sent", "includedQuantity": INCLUDED, "usedQuantity": used,
                                "remainingQuantity": max(0, INCLUDED - used),
                                "billableQuantity": max(0, used - INCLUDED), "periodStart": item["start"],
                                "periodEnd": end}],
                # Charged when a day closes, which no run of the stack waits for.
                "fee": {"accrual": "upfront_subscription_month", "monthlyPau": MONTHLY_PAU, "accruedPau": 0,
                        "periodStart": item["start"], "periodEnd": end},
                "term": {"startDate": item["start"], "endDate": end}}

    def consume(self, key, body):
        with self.lock:
            identifier = str(body.get("subscriptionId"))
            item = self.subscriptions.get(identifier)
            quantity = body.get("quantity")
            if item is None:
                return error(404, "subscription_not_found")
            if not key or len(key) > 200 or body.get("tagCode") != "email_sent" or type(quantity) is not int \
                    or quantity < 1:
                return error(400, "invalid_request")
            if key in self.reports:
                kept = self.reports[key]
                if (kept["subscriptionId"], kept["quantity"]) != (identifier, quantity):
                    return error(409, "idempotency_conflict")
                return 202, {"accepted": True, "status": "duplicate", **self.rating(kept)}
            if item["status"] != "Subscribed":
                return error(409, "subscription_not_active")
            covered = min(quantity, max(0, INCLUDED - sum(body["quantity"] for body in self.reported(identifier))))
            report = self.reports[key] = {"subscriptionId": identifier, "quantity": quantity, "covered": covered,
                                          "date": self.moment()[:10]}
            used = sum(body["quantity"] for body in self.reported(identifier))
            return 202, {"accepted": True, "status": "accepted_for_rating", **self.rating(report),
                         "remainingIncludedQuantity": max(0, INCLUDED - used)}

    def rating(self, report):
        billable = report["quantity"] - report["covered"]
        return {"ratedPau": billable * PAU_PER_EMAIL, "includedQuantity": report["covered"],
                "billableQuantity": billable}

    def reconciliation(self, identifier):
        with self.lock:
            item = self.subscriptions.get(identifier)
            if item is None:
                return error(404, "subscription_not_found")
            days = []
            reported = self.reported(identifier)
            for date in sorted({body["date"] for body in reported}):
                of_day = [body for body in reported if body["date"] == date]
                totals = {name: sum(self.rating(body)[name] for body in of_day)
                          for name in ("includedQuantity", "billableQuantity", "ratedPau")}
                days.append({"date": date, "usageEvent": None, "tags": [
                    {"tagCode": "email_sent", "events": len(of_day),
                     "quantity": sum(body["quantity"] for body in of_day), **totals}]})
            return 200, {"subscriptionId": identifier, "marketplaceStatus": item["status"],
                         "billed": item["status"] == "Subscribed", "days": days}

    def answer(self, method, url, headers, body):
        path, query = url.path, dict(urllib.parse.parse_qsl(url.query))
        if path.startswith(PREFIX):
            if not hmac.compare_digest(headers.get("X-API-Key", ""), self.api_key):
                return error(401, "unauthorized")
            rest = path[len(PREFIX):].split("/")
            if method == "GET" and rest == ["licenses", "status"]:
                return self.status(query.get("subscriptionId", ""))
            if method == "POST" and len(rest) == 3 and rest[0] == "licenses" and rest[2] == "confirm":
                return self.confirm(urllib.parse.unquote(rest[1]))
            if method == "POST" and rest == ["usage", "consumption"]:
                return self.consume(headers.get("Idempotency-Key", ""), body)
            if method == "GET" and rest == ["usage", "reconciliation"]:
                return self.reconciliation(query.get("subscriptionId", ""))
        elif method == "GET" and path == "/test/health":
            return 200, {}
        elif method == "GET" and path.startswith("/test/subscriptions/"):
            return self.state(urllib.parse.unquote(path.rsplit("/", 1)[1]))
        elif method == "POST" and path == "/test/purchase":
            return self.purchase(body)
        elif method == "POST" and path == "/test/event":
            return self.change(body)
        return error(404, "not_found")


class Edge(http.client.HTTPSConnection):
    """Connects to the edge's container while verifying and naming its public host."""

    def __init__(self, address, port, name, context):
        super().__init__(name, port, context=context, timeout=15)
        self.address = address

    def connect(self):
        self.sock = self._context.wrap_socket(socket.create_connection((self.address, self.port), self.timeout),
                                              server_hostname=self.host)


def deliver_to(address, port, name, context):
    def deliver(headers, body):
        connection = Edge(address, port, name, context)
        try:
            connection.request("POST", "/api/marketplace/webhook", body, headers)
            response = connection.getresponse()
            response.read()
            return response.status
        except (OSError, http.client.HTTPException):
            return 0
        finally:
            connection.close()

    return deliver


def handler(hub):
    class Handler(BaseHTTPRequestHandler):
        def content(self):
            """The request body, sent with its length or in chunks."""
            if self.headers.get("Transfer-Encoding", "").lower() != "chunked":
                length = int(self.headers.get("Content-Length") or 0)
                if not 0 <= length <= MAXIMUM_BODY:
                    raise ValueError()
                return self.rfile.read(length)
            data = b""
            while True:
                size = int(self.rfile.readline(20).split(b";")[0], 16)
                if not 0 <= size <= MAXIMUM_BODY - len(data):
                    raise ValueError()
                if not size:
                    self.rfile.readline(200)
                    return data
                data += self.rfile.read(size)
                self.rfile.readline(2)

        def serve(self, method):
            try:
                content = self.content()
                body = json.loads(content) if content else {}
                status, answer = hub.answer(method, urllib.parse.urlsplit(self.path), self.headers, body)
            except (ValueError, KeyError, TypeError, AttributeError):
                status, answer = error(400, "invalid_request")
            data = json.dumps(answer).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self):
            self.serve("GET")

        def do_POST(self):
            self.serve("POST")

        def log_message(self, *arguments):
            # Requests carry keys.
            pass

    return Handler


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for name in ("--cert", "--key", "--platform", "--platform-name", "--ca"):
        parser.add_argument(name, required=True)
    parser.add_argument("--port", type=int, default=8443)
    parser.add_argument("--platform-port", type=int, default=8443)
    options = parser.parse_args()
    trusted = ssl.create_default_context(cafile=options.ca)
    hub = Hub(os.environ["HUB_API_KEY"], os.environ["HUB_WEBHOOK_KEY"], os.environ["HUB_SIGNING_SECRET"],
              deliver_to(options.platform, options.platform_port, options.platform_name, trusted))
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(options.cert, options.key)
    server = ThreadingHTTPServer(("0.0.0.0", options.port), handler(hub))
    server.socket = context.wrap_socket(server.socket, server_side=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
