"""Test-only local failure sink; never accepts a message or listens on a public interface."""
import smtplib
import socketserver
import sys
import threading
import time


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


def require(condition, step):
    if not condition:
        raise RuntimeError("Synthetic sink check failed: " + step)


def probe(port):
    with smtplib.SMTP("127.0.0.1", port, timeout=3) as client:
        require(client.ehlo()[0] == 250, "EHLO")
        require(client.mail("feedback@lab.test")[0] == 250, "MAIL")
        code, reply = client.rcpt("first@lab.test")
        require(code == 450 and reply.startswith(b"4.2.0 "), "deferred RCPT")
        # A client attempting DATA despite the negative RCPT must still be denied.
        require(client.docmd("DATA")[0] == 503, "DATA refusal")
        require(client.rset()[0] == 250, "RSET")
        require(client.mail("unrelated@lab.test")[0] == 503, "unlisted sender")
        require(client.mail("feedback@lab.test")[0] == 250, "second MAIL")
        require(client.rcpt("second@lab.test")[0] == 503, "unlisted recipient")
        require(client.docmd("DATA")[0] == 503, "second DATA refusal")


def wait_ready():
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        try:
            probe(2526)
            print("Synthetic failure sink ready; 450 4.2.0 and DATA refusal verified")
            return
        except (ConnectionRefusedError, TimeoutError, smtplib.SMTPServerDisconnected):
            time.sleep(0.2)
    raise RuntimeError("Synthetic failure sink did not become ready")


def self_test():
    # Ephemeral port; no Postfix, Docker network, or external SMTP needed.
    with LocalServer(("127.0.0.1", 0), FailureSink) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            probe(server.server_address[1])
        finally:
            server.shutdown()
            worker.join(timeout=5)
        require(not worker.is_alive(), "self-test shutdown")
    print("Synthetic failure sink self-test passed")


if __name__ == "__main__":
    if sys.argv[1:] == ["--self-test"]:
        self_test()
    elif sys.argv[1:] == ["--probe"]:
        wait_ready()
    elif not sys.argv[1:]:
        with LocalServer(("127.0.0.1", 2526), FailureSink) as server:
            server.serve_forever()
    else:
        raise SystemExit("Unsupported synthetic sink command")
