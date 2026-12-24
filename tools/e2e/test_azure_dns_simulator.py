"""The simulator answers the few Azure DNS management calls the platform makes, over the stub's record file."""
import http.client
import json
import tempfile
import threading
import unittest
from pathlib import Path

import azure_dns_simulator
import dns_stub

ZONE = ("/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/local"
        "/providers/Microsoft.Network/dnsZones/example-e2e.org")


class Management(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.path = Path(folder.name) / "records.json"
        server = azure_dns_simulator.server(self.path, "127.0.0.1", 0)
        self.port = server.server_address[1]
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)

    def call(self, method, path, body=None, headers=None):
        client = http.client.HTTPConnection("127.0.0.1", self.port, timeout=3)
        self.addCleanup(client.close)
        client.request(method, path + "?api-version=2018-05-01", None if body is None else json.dumps(body), headers or {})
        response = client.getresponse()
        data = response.read()
        return response.status, json.loads(data) if data else None

    def txt(self, *values):
        return {"properties": {"TTL": 3600, "TXTRecords": [{"value": [value]} for value in values]}}

    def test_every_zone_exists_and_names_the_simulated_name_servers(self):
        status, body = self.call("GET", ZONE)
        self.assertEqual(200, status)
        self.assertEqual(["ns1.simulated.test.", "ns2.simulated.test."], body["properties"]["nameServers"])

    def test_published_records_are_read_as_record_sets(self):
        dns_stub.add(self.path, "example-e2e.org", "v=spf1 -all")
        dns_stub.add(self.path, "s1._domainkey.example-e2e.org", "p=" + "A" * 400)
        status, apex = self.call("GET", ZONE + "/TXT/@")
        self.assertEqual((200, ["v=spf1 -all"]), (status, ["".join(x["value"]) for x in apex["properties"]["TXTRecords"]]))
        _, key = self.call("GET", ZONE + "/TXT/s1._domainkey")
        parts = key["properties"]["TXTRecords"][0]["value"]
        self.assertEqual("p=" + "A" * 400, "".join(parts))
        self.assertTrue(all(len(part.encode()) <= 255 for part in parts))
        self.assertEqual(404, self.call("GET", ZONE + "/TXT/nothing")[0])
        for kind in ("MX", "CNAME", "NS"):
            self.assertEqual(404, self.call("GET", ZONE + "/" + kind + "/@")[0], kind)

    def test_writes_reach_the_record_file_and_are_conditional(self):
        status, created = self.call("PUT", ZONE + "/TXT/_dmarc", self.txt("v=DMARC1; p=none"), {"If-None-Match": "*"})
        self.assertEqual(201, status)
        self.assertEqual({"_dmarc.example-e2e.org": ["v=DMARC1; p=none"]}, dns_stub.load(self.path))
        self.assertEqual(412, self.call("PUT", ZONE + "/TXT/_dmarc", self.txt("x"), {"If-None-Match": "*"})[0])
        dns_stub.add(self.path, "_dmarc.example-e2e.org", "somebody else")
        stale = {"If-Match": '"' + created["etag"] + '"'}
        self.assertEqual(412, self.call("PUT", ZONE + "/TXT/_dmarc", self.txt("x"), stale)[0])
        self.assertEqual(412, self.call("DELETE", ZONE + "/TXT/_dmarc", headers=stale)[0])
        fresh = {"If-Match": '"' + self.call("GET", ZONE + "/TXT/_dmarc")[1]["etag"] + '"'}
        self.assertEqual(200, self.call("DELETE", ZONE + "/TXT/_dmarc", headers=fresh)[0])
        self.assertEqual({}, dns_stub.load(self.path))

    def test_anything_else_is_refused(self):
        self.assertEqual(404, self.call("GET", "/subscriptions")[0])
        self.assertEqual(405, self.call("PUT", ZONE + "/MX/@", {"properties": {}})[0])
        self.assertEqual(400, self.call("PUT", ZONE + "/TXT/@", {"properties": {"TXTRecords": [{"value": [""]}]}})[0])


if __name__ == "__main__":
    unittest.main()
