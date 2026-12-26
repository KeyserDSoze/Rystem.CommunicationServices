"""The stub answers TXT over UDP and TCP from a record file that changes while it runs."""
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path

import dns_stub

A, TXT = 1, 16


def question(name, kind=TXT, identifier=0x1234, payload=None):
    body = b"".join(bytes([len(part)]) + part.encode() for part in name.rstrip(".").split(".")) + b"\0"
    packet = struct.pack("!6H", identifier, 0x0100, 1, 0, 0, 1 if payload else 0) + body + struct.pack("!2H", kind, 1)
    if payload:
        packet += b"\0" + struct.pack("!2HIH", 41, payload, 0, 0)
    return packet


def parse(packet):
    identifier, flags, questions, answers, _, _ = struct.unpack("!6H", packet[:12])
    at = 12
    for _ in range(questions):
        while packet[at]:
            at += 1 + packet[at]
        at += 5
    records = []
    for _ in range(answers):
        owner = packet[at:at + 2]
        kind, _, _, size = struct.unpack("!2HIH", packet[at + 2:at + 12])
        data = packet[at + 12:at + 12 + size]
        strings, inside = [], 0
        while inside < len(data):
            strings.append(data[inside + 1:inside + 1 + data[inside]])
            inside += 1 + data[inside]
        records.append((owner, kind, strings))
        at += 12 + size
    return identifier, flags, records


class CommandLine(unittest.TestCase):
    def test_options_may_come_between_the_command_and_its_values(self):
        # Python 3.12.3 (Ubuntu 24.04) refuses this with a plain parse_args().
        with tempfile.TemporaryDirectory() as folder:
            records = str(Path(folder) / "records.json")
            script = str(Path(__file__).with_name("dns_stub.py"))
            run = subprocess.run([sys.executable, script, "add", "--records", records, "_a.example.org", "v=1"],
                                 capture_output=True, text=True)
            self.assertEqual(0, run.returncode, run.stderr)
            self.assertEqual({"_a.example.org": ["v=1"]}, dns_stub.load(Path(records)))
            run = subprocess.run([sys.executable, script, "add", "--records", records, "--type", "A", "a.example.org", "10.0.0.1"],
                                 capture_output=True, text=True)
            self.assertEqual(0, run.returncode, run.stderr)
            self.assertEqual(["10.0.0.1"], dns_stub.load(Path(records))["A a.example.org"])


class Records(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.path = Path(folder.name) / "records.json"

    def test_added_records_are_read_back(self):
        dns_stub.add(self.path, "_Proof.Mail.Example-E2E.org.", "one")
        dns_stub.add(self.path, "_proof.mail.example-e2e.org", "two")
        dns_stub.add(self.path, "_proof.mail.example-e2e.org", "two")
        self.assertEqual({"_proof.mail.example-e2e.org": ["one", "two"]}, dns_stub.load(self.path))
        self.assertEqual(0o644, self.path.stat().st_mode & 0o777)

    def test_a_removed_name_is_gone(self):
        dns_stub.add(self.path, "a.example-e2e.org", "one")
        dns_stub.remove(self.path, "A.example-e2e.org.")
        self.assertEqual({}, dns_stub.load(self.path))

    def test_a_missing_file_means_no_records(self):
        self.assertEqual({}, dns_stub.load(self.path))

    def test_unusable_names_and_values_are_refused(self):
        for name, value in (("", "x"), ("a..b", "x"), ("a" * 64 + ".org", "x"), ("a.org", ""), ("a.org", "è" * 3000)):
            with self.assertRaises(ValueError):
                dns_stub.add(self.path, name, value)

    def test_answer_owns_the_asked_name_and_splits_long_values(self):
        value = "v=DKIM1; k=rsa; h=sha256; p=" + "A" * 392
        dns_stub.add(self.path, "s1._domainkey.example-e2e.org", value)
        identifier, flags, records = parse(dns_stub.answer(question("S1._domainkey.Example-E2E.org"), dns_stub.load(self.path), 4096))
        self.assertEqual(0x1234, identifier)
        self.assertEqual(0x8000, flags & 0x8000)
        self.assertEqual(0, flags & 0x000F)
        [(owner, kind, strings)] = records
        self.assertEqual((b"\xc0\x0c", TXT), (owner, kind))
        self.assertEqual(value.encode(), b"".join(strings))
        self.assertTrue(all(len(part) <= 255 for part in strings))

    def test_unknown_names_do_not_exist(self):
        _, flags, records = parse(dns_stub.answer(question("nothing.example-e2e.org"), {}, 512))
        self.assertEqual((3, []), (flags & 0x000F, records))

    def test_other_types_of_a_known_name_are_empty_not_missing(self):
        records = {"example-e2e.org": ["x"]}
        _, flags, answers = parse(dns_stub.answer(question("example-e2e.org", A), records, 512))
        self.assertEqual((0, []), (flags & 0x000F, answers))

    def test_a_large_answer_is_truncated_for_small_datagrams(self):
        records = {"big.example-e2e.org": ["x" * 255] * 4}
        _, flags, answers = parse(dns_stub.answer(question("big.example-e2e.org"), records, 512))
        self.assertEqual((0x0200, []), (flags & 0x0200, answers))

    def test_name_servers_are_answered_only_when_the_stub_is_given_them(self):
        asked = question("example-e2e.org", 2)
        _, flags, answers = parse(dns_stub.answer(asked, {}, 512, ("ns1.simulated.test", "ns2.simulated.test")))
        self.assertEqual(0, flags & 0x000F)
        self.assertEqual([2, 2], [kind for _, kind, _ in answers])
        self.assertEqual([[b"ns1", b"simulated", b"test"], [b"ns2", b"simulated", b"test"]],
                         [[part for part in strings if part] for _, _, strings in answers])
        self.assertEqual((3, []), (parse(dns_stub.answer(asked, {}, 512))[1] & 0x000F, parse(dns_stub.answer(asked, {}, 512))[2]))

    def test_mail_address_and_reverse_records_are_answered_by_their_type(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "records.json"
            dns_stub.add(path, "Mail.Example-E2E.org", "10 mx.example-e2e.org", "MX")
            dns_stub.add(path, "mx.example-e2e.org", "10.213.0.15", "A")
            dns_stub.add(path, "mx.example-e2e.org", "fd00::15", "AAAA")
            dns_stub.add(path, "14.0.213.10.in-addr.arpa", "out.example-e2e.org", "PTR")
            records = dns_stub.load(path)
        expected = {("mail.example-e2e.org", 15): struct.pack("!H", 10) + b"\2mx\x0bexample-e2e\3org\0",
                    ("mx.example-e2e.org", 1): socket.inet_aton("10.213.0.15"),
                    ("mx.example-e2e.org", 28): socket.inet_pton(socket.AF_INET6, "fd00::15"),
                    ("14.0.213.10.in-addr.arpa", 12): b"\3out\x0bexample-e2e\3org\0"}
        for (name, kind), data in expected.items():
            reply = dns_stub.answer(question(name, kind), records, 512)
            self.assertEqual(0, struct.unpack("!H", reply[2:4])[0] & 0x000F, name)
            self.assertEqual(1, struct.unpack("!H", reply[6:8])[0], name)
            self.assertTrue(reply.endswith(struct.pack("!2HIH", kind, 1, 0, len(data)) + data), name)
        # A name with records of another type exists; one with none does not.
        _, flags, answers = parse(dns_stub.answer(question("mx.example-e2e.org"), records, 512))
        self.assertEqual((0, []), (flags & 0x000F, answers))
        self.assertEqual(3, parse(dns_stub.answer(question("other.example-e2e.org", A), records, 512))[1] & 0x000F)

    def test_service_records_of_mail_programs_are_answered(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "records.json"
            dns_stub.add(path, "_imaps._tcp.example-e2e.org", "0 1 993 imap.example-e2e.org", "SRV")
            records = dns_stub.load(path)
        data = struct.pack("!3H", 0, 1, 993) + b"\4imap\x0bexample-e2e\3org\0"
        reply = dns_stub.answer(question("_imaps._tcp.example-e2e.org", 33), records, 512)
        self.assertEqual((0, 1), (struct.unpack("!H", reply[2:4])[0] & 0x000F, struct.unpack("!H", reply[6:8])[0]))
        self.assertTrue(reply.endswith(struct.pack("!2HIH", 33, 1, 0, len(data)) + data))
        for value in ("imap.example-e2e.org", "0 1 70000 imap.example-e2e.org"):
            with self.assertRaises(ValueError):
                dns_stub.add(Path("unused"), "_imaps._tcp.example-e2e.org", value, "SRV")

    def test_unusable_typed_values_are_refused(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "records.json"
            for value, kind in (("mx.example-e2e.org", "MX"), ("ten mx.example-e2e.org", "MX"), ("10.0.0", "A"),
                                ("10.0.0.1", "AAAA"), ("a..b", "PTR"), ("x", "SRV")):
                with self.assertRaises(ValueError):
                    dns_stub.add(path, "example-e2e.org", value, kind)

    def test_nonsense_is_ignored(self):
        for packet in (b"", b"short", question("a.org")[:-3], struct.pack("!6H", 1, 0x8000, 1, 0, 0, 0) + b"\0\0\x10\0\1"):
            self.assertIsNone(dns_stub.answer(packet, {}, 512))


class Network(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.path = Path(folder.name) / "records.json"
        servers = dns_stub.servers(self.path, "127.0.0.1", 0)
        self.port = servers[0].server_address[1]
        for server in servers:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            self.addCleanup(server.server_close)
            self.addCleanup(server.shutdown)

    def udp(self, packet):
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as client:
            client.settimeout(3)
            client.sendto(packet, ("127.0.0.1", self.port))
            return client.recv(4096)

    def tcp(self, packet):
        with socket.create_connection(("127.0.0.1", self.port), 3) as client:
            client.sendall(struct.pack("!H", len(packet)) + packet)
            stream = client.makefile("rb")
            return stream.read(struct.unpack("!H", stream.read(2))[0])

    def test_a_record_added_while_running_is_served_on_both_transports(self):
        name = "_proof.example-e2e.org"
        self.assertEqual(3, parse(self.udp(question(name)))[1] & 0x000F)
        dns_stub.add(self.path, name, "proof")
        for send in (self.udp, self.tcp):
            [(_, _, strings)] = parse(send(question(name)))[2]
            self.assertEqual([b"proof"], strings)

    def test_tcp_and_a_larger_datagram_size_return_what_udp_truncates(self):
        dns_stub.add(self.path, "big.example-e2e.org", "x" * 900)
        self.assertEqual(0x0200, parse(self.udp(question("big.example-e2e.org")))[1] & 0x0200)
        for reply in (self.udp(question("big.example-e2e.org", payload=4096)), self.tcp(question("big.example-e2e.org"))):
            [(_, _, strings)] = parse(reply)[2]
            self.assertEqual(900, len(b"".join(strings)))


if __name__ == "__main__":
    unittest.main()
