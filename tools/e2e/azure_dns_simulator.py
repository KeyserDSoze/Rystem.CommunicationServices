"""A stand-in for the few Azure DNS management calls the platform makes, for the local end-to-end stack
only. It is not Azure: it accepts any identity, serves every zone, and keeps TXT record sets in the DNS
stub's record file, so that what the platform "writes" is what the stub then answers.

    azure_dns_simulator.py --records FILE [--address A --port N]
"""
import argparse
import hashlib
import http.server
import json
import re
import threading
import urllib.parse
from pathlib import Path

import dns_stub

NAME_SERVERS = ("ns1.simulated.test", "ns2.simulated.test")
ZONE = re.compile(r"/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\.Network/dnsZones/"
                  r"(?P<zone>[^/]+)(?:/(?P<type>[A-Za-z]+)/(?P<name>[^/]+))?", re.IGNORECASE)
MAXIMUM_BODY = 64 * 1024


def version(values):
    return hashlib.sha256(json.dumps(sorted(values)).encode()).hexdigest()


def segments(value):
    """Character-strings of at most 255 bytes, cut between characters."""
    parts, current = [], ""
    for character in value:
        if len((current + character).encode()) > 255:
            parts.append(current)
            current = ""
        current += character
    return parts + [current]


class Handler(http.server.BaseHTTPRequestHandler):
    server_version = "simulated-azure-dns"
    timeout = 10

    def reply(self, status, body=None):
        data = b"" if body is None else json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def refuse(self, status, code):
        self.reply(status, {"error": {"code": code, "message": "Simulated " + code}})

    def record_set(self, zone, name, values):
        return {"id": f"{self.path.partition('?')[0]}", "name": name, "type": "Microsoft.Network/dnszones/TXT",
                "etag": version(values), "properties": {"TTL": 3600, "targetResource": {},
                                                        "TXTRecords": [{"value": segments(x)} for x in values]}}

    def handle_request(self):
        length = int(self.headers.get("Content-Length") or 0)
        if length > MAXIMUM_BODY:
            return self.refuse(413, "RequestTooLarge")
        content = self.rfile.read(length)
        match = ZONE.fullmatch(urllib.parse.unquote(self.path.partition("?")[0]))
        if not match:
            return self.refuse(404, "ResourceNotFound")
        zone, kind, relative = match["zone"].lower(), match["type"], match["name"]
        if kind is None:
            if self.command != "GET":
                return self.refuse(405, "NotAllowed")
            return self.reply(200, {"id": self.path.partition("?")[0], "name": zone, "type": "Microsoft.Network/dnszones",
                                    "location": "global", "properties": {"zoneType": "Public",
                                    "nameServers": [server + "." for server in NAME_SERVERS]}})
        if kind.upper() != "TXT":
            return self.refuse(404 if self.command == "GET" else 405, "NotFound")
        try:
            name = dns_stub.normalize(zone if relative == "@" else relative + "." + zone)
        except ValueError:
            return self.refuse(400, "BadRequest")
        # One change at a time: the condition and the write must see the same values.
        with self.server.lock:
            records = dns_stub.load(self.server.records)
            values = records.get(name)
            if self.command == "GET":
                return (self.refuse(404, "NotFound") if values is None
                        else self.reply(200, self.record_set(zone, relative, values)))
            expected = self.headers.get("If-Match", "").strip('"')
            if (self.headers.get("If-None-Match") == "*" and values is not None
                    or expected and (values is None or version(values) != expected)):
                return self.refuse(412, "PreconditionFailed")
            if self.command == "DELETE":
                records.pop(name, None)
                dns_stub.save(self.server.records, records)
                return self.reply(200)
            try:
                wanted = ["".join(entry["value"]) for entry in json.loads(content)["properties"]["TXTRecords"]]
                if not wanted or not all(0 < len(x.encode()) <= dns_stub.MAXIMUM_VALUE for x in wanted):
                    raise ValueError()
            except (ValueError, KeyError, TypeError):
                return self.refuse(400, "BadRequest")
            records[name] = wanted
            dns_stub.save(self.server.records, records)
            return self.reply(201 if values is None else 200, self.record_set(zone, relative, wanted))

    do_GET = do_PUT = do_DELETE = handle_request


def server(records, address, port):
    running = http.server.ThreadingHTTPServer((address, port), Handler)
    running.daemon_threads = True
    running.records, running.lock = records, threading.Lock()
    return running


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--records", required=True, type=Path)
    parser.add_argument("--address", default="0.0.0.0")
    parser.add_argument("--port", default=8080, type=int)
    options = parser.parse_args()
    server(options.records, options.address, options.port).serve_forever()


if __name__ == "__main__":
    main()
