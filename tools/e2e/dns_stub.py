"""DNS records for the local end-to-end stack, standing in for the domains' DNS. Not a DNS server
for anything else: it answers only what was added to its record file, and the name servers it is
given for the simulated DNS provider.

    dns_stub.py serve  --records FILE [--address A --port N] [--name-server HOST ...]
    dns_stub.py add    --records FILE [--type TXT|MX|A|AAAA|PTR|SRV] NAME VALUE
    dns_stub.py remove --records FILE NAME
    dns_stub.py list   --records FILE

An MX value is "preference host", an SRV value "priority weight port target". The file maps a name to its TXT values and "TYPE name" to the others.
"""
import argparse
import ipaddress
import json
import os
import socketserver
import struct
import tempfile
import threading
from pathlib import Path

NS, TXT, OPT = 2, 16, 41
TYPES = {1: "A", 12: "PTR", 15: "MX", 28: "AAAA", 33: "SRV"}
KINDS = ("TXT", *TYPES.values())
NXDOMAIN, TRUNCATED = 3, 0x0200
MAXIMUM_VALUE = 4096


def normalize(name):
    name = name.strip().rstrip(".").lower()
    labels = name.split(".")
    if not name.isascii() or len(name) > 253 or any(not 0 < len(label) < 64 for label in labels):
        raise ValueError("Not a DNS name.")
    return name


def load(path):
    try:
        return json.loads(Path(path).read_text())
    except FileNotFoundError:
        return {}


def save(path, records):
    path = Path(path)
    # Replaced in one step: the server never reads a half-written file.
    handle, temporary = tempfile.mkstemp(dir=path.parent)
    with os.fdopen(handle, "w") as stream:
        json.dump(records, stream)
    os.chmod(temporary, 0o644)
    os.replace(temporary, path)


def encode_name(name):
    return b"".join(bytes([len(label)]) + label.encode() for label in name.split(".")) + b"\0"


def data_of(kind, value):
    """The wire form of one value of a type other than TXT."""
    if kind == "A":
        return ipaddress.IPv4Address(value).packed
    if kind == "AAAA":
        return ipaddress.IPv6Address(value).packed
    if kind == "PTR":
        return encode_name(normalize(value))
    if kind == "SRV":
        priority, weight, port, target = value.split(" ")
        return struct.pack("!3H", int(priority), int(weight), int(port)) + encode_name(normalize(target))
    preference, host = value.split(" ")
    return struct.pack("!H", int(preference)) + encode_name(normalize(host))


def key_of(name, kind):
    return normalize(name) if kind == "TXT" else f"{kind} {normalize(name)}"


def add(path, name, value, kind="TXT"):
    if kind not in KINDS:
        raise ValueError("The types are " + ", ".join(KINDS) + ".")
    if kind == "TXT":
        if not 0 < len(value.encode()) <= MAXIMUM_VALUE:
            raise ValueError("A TXT value needs 1 to 4096 bytes.")
    else:
        try:
            data_of(kind, value)
        except (struct.error, ipaddress.AddressValueError) as error:
            raise ValueError(f"Not a {kind} value.") from error
    records = load(path)
    values = records.setdefault(key_of(name, kind), [])
    if value not in values:
        values.append(value)
    save(path, records)


def remove(path, name):
    records = load(path)
    for kind in KINDS:
        records.pop(key_of(name, kind), None)
    save(path, records)


def lines(records):
    for key, values in sorted(records.items()):
        kind, _, name = key.rpartition(" ")
        for value in values:
            yield f"{name}  {kind or 'TXT'}  {value}"


def read_question(packet):
    """Identifier, flags, question bytes, name, type and the datagram size the caller accepts."""
    identifier, flags, questions, answers, authorities, additional = struct.unpack("!6H", packet[:12])
    if flags & 0x8000 or questions != 1:
        raise ValueError()
    at, labels = 12, []
    while packet[at]:
        if packet[at] > 63:
            raise ValueError()
        labels.append(packet[at + 1:at + 1 + packet[at]].decode("ascii"))
        at += 1 + packet[at]
    end = at + 5
    kind, _ = struct.unpack("!2H", packet[at + 1:end])
    size = 512
    if additional == 1 and not answers and not authorities and packet[end:end + 1] == b"\0":
        option, payload = struct.unpack("!2H", packet[end + 1:end + 5])
        if option == OPT:
            size = max(size, payload)
    return identifier, flags, packet[12:end], ".".join(labels).lower(), kind, size


def answer(packet, records, limit=None, name_servers=()):
    """The reply to one query, or None. A limit of 65535 is what TCP carries."""
    try:
        identifier, flags, question, name, kind, size = read_question(packet)
    except (ValueError, IndexError, struct.error):
        return None
    limit = size if limit is None else limit
    values = records.get(name)
    exists = values is not None or any(f"{other} {name}" in records for other in TYPES.values())
    body, count = b"", 0
    if kind == TXT:
        for value in values or []:
            data = value.encode()
            strings = b"".join(bytes([len(data[i:i + 255])]) + data[i:i + 255] for i in range(0, len(data), 255))
            body += b"\xc0\x0c" + struct.pack("!2HIH", TXT, 1, 0, len(strings)) + strings
            count += 1
    for value in records.get(f"{TYPES[kind]} {name}", []) if kind in TYPES else []:
        data = data_of(TYPES[kind], value)
        body += b"\xc0\x0c" + struct.pack("!2HIH", kind, 1, 0, len(data)) + data
        count += 1
    if kind == NS and name_servers:
        exists = True
        for server in name_servers:
            data = encode_name(server)
            body += b"\xc0\x0c" + struct.pack("!2HIH", NS, 1, 0, len(data)) + data
            count += 1
    # Response, authoritative, recursion available; the caller's recursion bit is echoed.
    reply = 0x8480 | (flags & 0x0100) | (0 if exists else NXDOMAIN)
    if 12 + len(question) + len(body) > limit:
        reply, body, count = reply | TRUNCATED, b"", 0
    return struct.pack("!6H", identifier, reply, 1, count, 0, 0) + question + body


class Udp(socketserver.BaseRequestHandler):
    def handle(self):
        packet, channel = self.request
        reply = answer(packet, load(self.server.records), name_servers=self.server.name_servers)
        if reply:
            channel.sendto(reply, self.client_address)


class Tcp(socketserver.StreamRequestHandler):
    timeout = 10

    def handle(self):
        while len(header := self.rfile.read(2)) == 2:
            reply = answer(self.rfile.read(struct.unpack("!H", header)[0]), load(self.server.records), 0xFFFF,
                           self.server.name_servers)
            if not reply:
                return
            self.wfile.write(struct.pack("!H", len(reply)) + reply)


class UdpServer(socketserver.ThreadingUDPServer):
    daemon_threads = True


class TcpServer(socketserver.ThreadingTCPServer):
    daemon_threads = True
    allow_reuse_address = True


def servers(records, address, port, name_servers=()):
    udp = UdpServer((address, port), Udp)
    tcp = TcpServer((address, udp.server_address[1]), Tcp)
    udp.records = tcp.records = records
    udp.name_servers = tcp.name_servers = tuple(name_servers)
    return udp, tcp


def serve(records, address, port, name_servers=()):
    udp, tcp = servers(records, address, port, name_servers)
    threading.Thread(target=udp.serve_forever, daemon=True).start()
    tcp.serve_forever()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("command", choices=("serve", "add", "remove", "list"))
    parser.add_argument("values", nargs="*")
    parser.add_argument("--records", required=True, type=Path)
    parser.add_argument("--address", default="0.0.0.0")
    parser.add_argument("--port", default=5353, type=int)
    parser.add_argument("--name-server", action="append", default=[], type=normalize)
    parser.add_argument("--type", default="TXT", choices=KINDS)
    options = parser.parse_intermixed_args()
    expected = {"serve": 0, "add": 2, "remove": 1, "list": 0}[options.command]
    if len(options.values) != expected:
        parser.error(f"{options.command} takes {expected} values")
    if options.command == "serve":
        serve(options.records, options.address, options.port, options.name_server)
    elif options.command == "add":
        add(options.records, *options.values, options.type)
    elif options.command == "remove":
        remove(options.records, *options.values)
    else:
        for line in lines(load(options.records)):
            print(line)


if __name__ == "__main__":
    main()
