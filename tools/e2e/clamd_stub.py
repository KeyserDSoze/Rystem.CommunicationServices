"""Stands in for clamd in the local stack: it finds the standard antivirus test file and nothing else. Not a scanner."""
import socketserver
import struct

# Assembled here so that no scanner takes this source for the test file.
EICAR = b"X5O!P%@AP[4\\PZX54(P^)7CC)7}$" + b"EICAR-STANDARD-ANTIVIRUS-" + b"TEST-FILE!$H+H*"


class Clamd(socketserver.StreamRequestHandler):
    def handle(self):
        command = b""
        while (byte := self.rfile.read(1)) not in (b"", b"\0") and len(command) < 64:
            command += byte
        if command == b"zPING":
            self.wfile.write(b"PONG\0")
        elif command == b"zINSTREAM":
            found, tail = False, b""
            while True:
                header = self.rfile.read(4)
                if len(header) != 4:
                    return
                length = struct.unpack("!I", header)[0]
                if length == 0:
                    break
                chunk = self.rfile.read(length)
                found = found or EICAR in tail + chunk
                tail = (tail + chunk)[-len(EICAR):]
            self.wfile.write(b"stream: Eicar-Test-Signature FOUND\0" if found else b"stream: OK\0")


if __name__ == "__main__":
    socketserver.ThreadingTCPServer.allow_reuse_address = True
    socketserver.ThreadingTCPServer(("0.0.0.0", 3310), Clamd).serve_forever()
