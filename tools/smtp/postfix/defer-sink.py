"""Test-only local failure sink; never accepts a message or listens on a public interface."""
import socketserver


class FailureSink(socketserver.StreamRequestHandler):
    def handle(self):
        self.connection.settimeout(5)

        def reply(line):
            self.wfile.write(line + b"\r\n")
            self.wfile.flush()

        reply(b"220 loopback.lab.test ESMTP synthetic failure sink")
        greeted = False
        sender = False
        for _ in range(16):
            raw = self.rfile.readline(1025)
            if not raw or len(raw) > 1024 or not raw.endswith(b"\r\n"):
                return
            command = raw[:-2]
            upper = command.upper()
            if upper.startswith((b"EHLO ", b"HELO ")):
                greeted = True
                sender = False
                reply(b"250 loopback.lab.test")
            elif upper == b"QUIT":
                reply(b"221 2.0.0 closing")
                return
            elif upper == b"RSET":
                sender = False
                reply(b"250 2.0.0 reset")
            elif upper == b"NOOP":
                reply(b"250 2.0.0 ok")
            elif greeted and upper == b"MAIL FROM:<FEEDBACK@LAB.TEST>":
                sender = True
                reply(b"250 2.1.0 sender ok")
            elif sender and upper == b"RCPT TO:<FIRST@LAB.TEST>":
                reply(b"450 4.2.0 synthetic temporary lab failure")
            else:
                reply(b"503 5.5.1 unsupported synthetic command")
        # No DATA path, relay, message storage or forwarding.


class LocalServer(socketserver.TCPServer):
    allow_reuse_address = True


if __name__ == "__main__":
    with LocalServer(("127.0.0.1", 2526), FailureSink) as server:
        server.serve_forever()
