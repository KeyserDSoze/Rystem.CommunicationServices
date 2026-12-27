"""The stand-in for Licensing Hub of the local stack behaves as the hub's contract says, in what the platform uses."""
import hashlib
import hmac
import http.client
import json
import threading
import unittest
import urllib.error
import urllib.request
from http.server import ThreadingHTTPServer

import licensing_hub

API_KEY, WEBHOOK_KEY, SIGNING_SECRET = "k" * 40, "w" * 40, "s" * 40
DIRECTORY, PERSON = "d1e2c3b4-0000-4000-8000-000000000001", "a1b2c3d4-0000-4000-8000-000000000002"


class Hub(unittest.TestCase):
    def setUp(self):
        self.delivered = []
        self.hub = licensing_hub.Hub(API_KEY, WEBHOOK_KEY, SIGNING_SECRET, self.deliver, clock=lambda: 1_800_000_000)
        server = ThreadingHTTPServer(("127.0.0.1", 0), licensing_hub.handler(self.hub))
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        self.url = f"http://127.0.0.1:{server.server_port}"

    def deliver(self, headers, body):
        self.delivered.append((headers, body))
        return 200

    def ask(self, method, path, body=None, key=API_KEY, **headers):
        request = urllib.request.Request(self.url + path, method=method,
                                         data=None if body is None else json.dumps(body).encode(),
                                         headers={**({"X-API-Key": key} if key else {}), **headers})
        try:
            with urllib.request.urlopen(request, timeout=5) as response:
                return response.status, json.load(response)
        except urllib.error.HTTPError as error:
            with error:
                return error.code, json.load(error)

    def buy(self, subscription="sub-1"):
        return self.ask("POST", "/test/purchase", {"subscriptionId": subscription, "tenantId": DIRECTORY,
                                                   "objectId": PERSON, "organization": "Contoso"}, key=None)

    def report(self, key, quantity, subscription="sub-1"):
        return self.ask("POST", "/api/public/marketplace/usage/consumption",
                        {"subscriptionId": subscription, "tagCode": "email_sent", "quantity": quantity},
                        **{"Idempotency-Key": key})

    def verified(self, index=-1):
        headers, body = self.delivered[index]
        self.assertEqual(WEBHOOK_KEY, headers["X-API-Key"])
        stamp, signature = (part.split("=", 1)[1] for part in headers["X-Agic-Signature"].split(","))
        signed = f"{stamp}.{headers['X-Agic-Event-Id']}.{headers['X-Agic-Event-Type']}.".encode() + body
        self.assertEqual(hmac.new(SIGNING_SECRET.encode(), signed, hashlib.sha256).hexdigest(), signature)
        self.assertEqual("1800000000", stamp)
        return headers["X-Agic-Event-Type"], json.loads(body)

    def test_a_purchase_is_a_signed_landing_of_the_person_who_bought(self):
        status, answer = self.buy()
        self.assertEqual((200, 200), (status, answer["webhook"]))
        kind, body = self.verified()
        self.assertEqual("landing.submitted", kind)
        self.assertEqual({"objectId": PERSON, "tenantId": DIRECTORY}, body["activatedBy"])
        self.assertEqual(("sub-1", "Contoso"), (body["marketplace"]["subscriptionId"], body["tenant"]["tenantName"]))

    def test_the_platform_confirms_and_reads_the_status_with_its_key(self):
        self.buy()
        self.assertEqual(401, self.ask("POST", "/api/public/marketplace/licenses/sub-1/confirm", key="other")[0])
        status, answer = self.ask("GET", "/api/public/marketplace/licenses/status?subscriptionId=sub-1")
        self.assertEqual((200, "PendingFulfillmentStart"), (status, answer["marketplaceStatus"]))
        self.assertEqual(200, self.ask("POST", "/api/public/marketplace/licenses/sub-1/confirm")[0])
        status, answer = self.ask("GET", "/api/public/marketplace/licenses/status?subscriptionId=sub-1")
        self.assertEqual(("Subscribed", "active"), (answer["marketplaceStatus"], answer["licenseStatus"]))
        self.assertEqual(404, self.ask("POST", "/api/public/marketplace/licenses/unknown/confirm")[0])

    def test_the_status_says_the_recurring_fee(self):
        self.buy()

        answer = self.ask("GET", "/api/public/marketplace/licenses/status?subscriptionId=sub-1")[1]

        self.assertEqual({"accrual": "upfront_subscription_month", "monthlyPau": 2900, "accruedPau": 0,
                          "periodStart": answer["term"]["startDate"], "periodEnd": answer["term"]["endDate"]},
                         answer["fee"])

    def test_usage_is_counted_once_for_each_key_and_only_while_active(self):
        self.buy()
        self.ask("POST", "/api/public/marketplace/licenses/sub-1/confirm")
        self.assertEqual((202, "accepted_for_rating"), (lambda s, a: (s, a["status"]))(*self.report("batch-1", 2)))
        self.assertEqual("duplicate", self.report("batch-1", 2)[1]["status"])
        self.assertEqual((409, "idempotency_conflict"), (lambda s, a: (s, a["error"]["code"]))(*self.report("batch-1", 3)))
        status, answer = self.ask("GET", "/test/subscriptions/sub-1", key=None)
        self.assertEqual((200, 2, 1, True), (status, answer["units"], answer["reports"], answer["confirmed"]))
        allowance = self.ask("GET", "/api/public/marketplace/licenses/status?subscriptionId=sub-1")[1]["allowances"][0]
        self.assertEqual((2, 998), (allowance["usedQuantity"], allowance["remainingQuantity"]))

        self.assertEqual(200, self.ask("POST", "/test/event", {"subscriptionId": "sub-1", "action": "suspend"},
                                       key=None)[0])
        kind, body = self.verified()
        self.assertEqual("subscription.suspended", kind)
        self.assertEqual("sub-1", body["context"]["marketplace"]["subscriptionId"])
        self.assertEqual(body["eventId"], self.delivered[-1][0]["X-Agic-Event-Id"])
        self.assertEqual((409, "subscription_not_active"),
                         (lambda s, a: (s, a["error"]["code"]))(*self.report("batch-2", 1)))
        # As the hub: billed is false of whatever is not active, test purchase or not.
        days = self.ask("GET", "/api/public/marketplace/usage/reconciliation?subscriptionId=sub-1")[1]
        self.assertEqual(("Suspended", False), (days["marketplaceStatus"], days["billed"]))

    def test_a_report_is_rated_and_the_days_are_reconciled(self):
        self.buy()
        self.ask("POST", "/api/public/marketplace/licenses/sub-1/confirm")
        first = self.report("batch-1", 999)[1]
        self.assertEqual((0, 999, 0, 1), (first["ratedPau"], first["includedQuantity"], first["billableQuantity"],
                                          first["remainingIncludedQuantity"]))
        second = self.report("batch-2", 4)[1]
        self.assertEqual((6, 1, 3, 0), (second["ratedPau"], second["includedQuantity"], second["billableQuantity"],
                                        second["remainingIncludedQuantity"]))
        self.assertEqual(6, self.report("batch-2", 4)[1]["ratedPau"])

        status, answer = self.ask("GET", "/api/public/marketplace/usage/reconciliation?subscriptionId=sub-1")

        self.assertEqual((200, "sub-1", True), (status, answer["subscriptionId"], answer["billed"]))
        self.assertEqual([{"date": "2027-01-15", "usageEvent": None, "tags": [
            {"tagCode": "email_sent", "events": 2, "quantity": 1003, "includedQuantity": 1000, "billableQuantity": 3,
             "ratedPau": 6}]}], answer["days"])
        self.assertEqual(404, self.ask("GET", "/api/public/marketplace/usage/reconciliation?subscriptionId=no")[0])

    def test_a_report_sent_in_chunks_is_read_as_the_hub_reads_it(self):
        # How an HTTP client that does not know the length in advance, such as the platform's, sends a body.
        self.buy()
        self.ask("POST", "/api/public/marketplace/licenses/sub-1/confirm")
        connection = http.client.HTTPConnection("127.0.0.1", int(self.url.rsplit(":", 1)[1]), timeout=5)
        self.addCleanup(connection.close)
        body = json.dumps({"subscriptionId": "sub-1", "tagCode": "email_sent", "quantity": 2}).encode()

        connection.request("POST", "/api/public/marketplace/usage/consumption", iter([body[:10], body[10:]]),
                           {"X-API-Key": API_KEY, "Idempotency-Key": "batch-1"}, encode_chunked=True)
        response = connection.getresponse()

        self.assertEqual((202, True), (response.status, json.load(response).get("accepted")))


if __name__ == "__main__":
    unittest.main()
