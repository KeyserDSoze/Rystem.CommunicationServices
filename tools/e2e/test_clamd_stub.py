"""The stand-in scanner speaks enough of clamd: a ping, and a verdict on a streamed file."""
import socket
import socketserver
import struct
import threading
import unittest

import clamd_stub


class Protocol(unittest.TestCase):
    def setUp(self):
        self.server = socketserver.ThreadingTCPServer(("127.0.0.1", 0), clamd_stub.Clamd)
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def talk(self, command, *chunks):
        with socket.create_connection(self.server.server_address, timeout=5) as connection:
            connection.sendall(command + b"\0")
            if chunks:
                for chunk in (*chunks, b""):
                    connection.sendall(struct.pack("!I", len(chunk)) + chunk)
            answer = b""
            while part := connection.recv(4096):
                answer += part
            return answer

    def test_it_answers_a_ping(self):
        self.assertEqual(b"PONG\0", self.talk(b"zPING"))

    def test_an_ordinary_file_is_clean(self):
        self.assertEqual(b"stream: OK\0", self.talk(b"zINSTREAM", b"quarterly ", b"report"))

    def test_the_test_file_is_found_even_across_two_chunks(self):
        eicar = clamd_stub.EICAR
        answer = self.talk(b"zINSTREAM", b"x" * 70000 + eicar[:10], eicar[10:])
        self.assertTrue(answer.startswith(b"stream: ") and answer.endswith(b" FOUND\0"), answer)

    def test_anything_else_is_not_answered_as_clean(self):
        self.assertEqual(b"", self.talk(b"zSCAN /etc/passwd"))


if __name__ == "__main__":
    unittest.main()
