#!/usr/bin/env python3
"""Exercise the actual Linux collector process with disposable synthetic data."""
import os
import hashlib
from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import time
import unittest
import uuid

TIMEOUT = 15
ERROR = b"DSN delivery host failed; review private configuration and spool.\n"


class CollectorLifecycle(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="rystem-dsn-process-")
        self.addCleanup(self.temp.cleanup)
        root = Path(self.temp.name)
        self.spool, self.socket, self.secrets = (
            root / name for name in ("spool", "socket", "keys")
        )
        for directory in (self.spool, self.socket, self.secrets):
            directory.mkdir(mode=0o700)
            directory.chmod(0o700)
        self.key = self.secrets / "key"
        self.key.write_bytes(os.urandom(32))
        self.key.chmod(0o600)
        self.args = [
            str(EXECUTABLE), "process-lab", "feedback@lab.test",
            str(self.spool), str(self.socket), str(self.key), "1",
        ]

    def launch(self, args=None):
        process = subprocess.Popen(
            self.args if args is None else args,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            start_new_session=True,
        )
        self.addCleanup(self.cleanup_process, process)
        return process

    @staticmethod
    def cleanup_process(process):
        if process.poll() is None:
            process.kill()
        process.communicate(timeout=TIMEOUT)

    def complete(self, process, expected):
        stdout, stderr = process.communicate(timeout=TIMEOUT)
        # Compare booleans rather than echoing unexpected potentially sensitive output.
        self.assertEqual(process.returncode, expected)
        self.assertTrue(stdout == b"", "unexpected stdout")
        self.assertTrue(stderr == (ERROR if expected else b""), "unexpected stderr")

    def private_file(self, path, data):
        path.write_bytes(data)
        path.chmod(0o600)

    def start_ready(self, retained=False):
        # A fresh partial publication is quarantined only after acquiring the
        # spool lock. This is a startup witness, not a sleep-based readiness guess.
        identity = "r" + os.urandom(32).hex().upper() if retained else uuid.uuid4().hex
        stem = f"{identity}.0.0"
        temporary = self.spool / (stem + ".tmp")
        quarantine = self.spool / (stem + ".quarantine")
        marker = b"synthetic incomplete frame"
        self.private_file(temporary, marker)
        process = self.launch()
        deadline = time.monotonic() + TIMEOUT
        while not quarantine.exists():
            self.assertIsNone(process.poll(), "collector exited before readiness")
            self.assertLess(time.monotonic(), deadline, "collector startup timed out")
            time.sleep(0.02)
        self.assertIsNone(process.poll(), "collector exited after readiness")
        self.assertFalse(temporary.exists())
        self.assertTrue(quarantine.read_bytes() == marker)
        self.assertEqual(quarantine.stat().st_mode & 0o777, 0o600)
        return process, quarantine

    def test_signals_exclusive_lock_and_restart(self):
        first, retained = self.start_ready()
        # A separate OS process must be denied, not merely a second in-process object.
        self.complete(self.launch(), 1)
        self.assertIsNone(first.poll())
        first.send_signal(signal.SIGTERM)
        self.complete(first, 0)
        self.assertTrue(retained.exists())

        second, second_retained = self.start_ready(retained=True)
        self.assertTrue(retained.exists())
        second.send_signal(signal.SIGINT)
        self.complete(second, 0)
        self.assertTrue(second_retained.exists())
        self.assertEqual(len(list(self.spool.glob("*.quarantine"))), 2)
        self.assertEqual(list(self.spool.glob("*.pending")), [])

    def test_applied_receipt_startup_and_interruption_fail_closed(self):
        identity = "r" + os.urandom(32).hex().upper()
        body = f"1\n{identity}\n{'A' * 64}\n".encode("ascii")
        receipt = body + hashlib.sha256(body).hexdigest().upper().encode("ascii") + b"\n"
        applied = self.spool / (identity + ".applied")
        self.private_file(applied, receipt)
        process, retained = self.start_ready()
        process.send_signal(signal.SIGTERM)
        self.complete(process, 0)
        self.assertEqual(applied.read_bytes(), receipt)
        partial = self.spool / (identity + ".applied.tmp")
        self.private_file(partial, b"partial")
        self.complete(self.launch(), 1)
        self.assertTrue(partial.exists())
        self.assertEqual(applied.read_bytes(), receipt)
        partial.unlink()
        pending = self.spool / (identity + ".1.0.pending")
        self.private_file(pending, b"synthetic overlap")
        self.complete(self.launch(), 1)
        self.assertTrue(pending.exists())
        self.assertEqual(applied.read_bytes(), receipt)
        pending.unlink()
        self.private_file(applied, receipt[:-1] + b"X")
        self.complete(self.launch(), 1)
        self.assertTrue(applied.exists())
        self.assertTrue(retained.exists())

    def recover(self, identity, success=True, confirm=True):
        args = [str(EXECUTABLE), "recover-applied", str(self.spool), identity]
        if confirm:
            args.append("--confirm-applied")
        completed = subprocess.run(args, stdin=subprocess.DEVNULL, capture_output=True,
                                   timeout=TIMEOUT, check=False)
        self.assertEqual(completed.returncode, 0 if success else 1)
        if not success:
            self.assertTrue(completed.stdout == b"", "unexpected stdout")
            self.assertTrue(completed.stderr == ERROR, "unexpected stderr")
            return None
        self.assertTrue(completed.stderr == b"", "unexpected stderr")
        return json.loads(completed.stdout)

    def test_explicit_recovery_of_committed_receipt_overlap(self):
        # Synthetic exact bytes represent a residual packet; this offline command
        # deliberately does not authenticate a frame or infer an acknowledgement.
        # The independent operator confirmation is mandatory.
        identity = "r" + os.urandom(32).hex().upper()
        packet = b"synthetic acknowledged packet bytes"
        body = f"1\n{identity}\n{hashlib.sha256(packet).hexdigest().upper()}\n".encode("ascii")
        receipt = body + hashlib.sha256(body).hexdigest().upper().encode("ascii") + b"\n"
        applied = self.spool / (identity + ".applied")
        self.private_file(applied, receipt)
        process, retained = self.start_ready()
        self.recover(identity, success=False)  # Exclusive owner is active.
        process.send_signal(signal.SIGTERM)
        self.complete(process, 0)
        pending = self.spool / (identity + ".1.0.pending")
        self.private_file(pending, packet)
        self.complete(self.launch(), 1)  # Normal delivery refuses overlap.
        self.recover(identity, success=False, confirm=False)
        self.recover(identity.lower(), success=False)
        self.assertEqual(pending.read_bytes(), packet)
        self.private_file(pending, packet + b"!")
        self.recover(identity, success=False)
        self.assertEqual(pending.read_bytes(), packet + b"!")
        self.private_file(pending, packet)
        unattempted = self.spool / (identity + ".0.0.pending")
        pending.rename(unattempted)
        self.recover(identity, success=False)
        unattempted.rename(pending)
        quarantined = pending.with_suffix(".quarantine")
        pending.rename(quarantined)
        self.recover(identity, success=False)
        quarantined.rename(pending)
        partial = self.spool / (identity + ".applied.tmp")
        self.private_file(partial, receipt)
        self.recover(identity, success=False)
        self.assertEqual(partial.read_bytes(), receipt)
        partial.unlink()
        unrelated = self.spool / (uuid.uuid4().hex + ".0.0.tmp")
        self.private_file(unrelated, b"uncertain")
        self.recover(identity, success=False)
        self.assertTrue(unrelated.exists())
        unrelated.unlink()
        second_id = "r" + os.urandom(32).hex().upper()
        second_body = f"1\n{second_id}\n{'A' * 64}\n".encode("ascii")
        second_receipt = self.spool / (second_id + ".applied")
        self.private_file(second_receipt, second_body + hashlib.sha256(second_body).hexdigest().upper().encode("ascii") + b"\n")
        second_packet = self.spool / (second_id + ".1.0.pending")
        self.private_file(second_packet, b"other overlap")
        self.recover(identity, success=False)
        self.assertTrue(second_packet.exists())
        second_packet.unlink()
        self.private_file(applied, receipt[:-1] + b"X")
        self.recover(identity, success=False)
        self.assertEqual(pending.read_bytes(), packet)
        self.private_file(applied, receipt)
        self.assertEqual(self.recover(identity), {"removed": True})
        self.assertFalse(pending.exists())
        self.assertEqual(applied.read_bytes(), receipt)
        self.assertEqual(self.recover(identity), {"removed": False})
        self.assertTrue(retained.exists())
        self.assertTrue(second_receipt.exists())
        self.recover("r" + "0" * 64, success=False)
        restarted, another = self.start_ready()
        restarted.send_signal(signal.SIGTERM)
        self.complete(restarted, 0)
        self.assertTrue(another.exists())
        self.assertEqual(applied.read_bytes(), receipt)

    def inspect_spool(self, *extra, success=True):
        completed = subprocess.run([str(EXECUTABLE), "inspect-spool", str(self.spool), *extra],
                                   stdin=subprocess.DEVNULL, capture_output=True,
                                   timeout=TIMEOUT, check=False)
        self.assertEqual(completed.returncode, 0 if success else 1)
        if not success:
            self.assertTrue(completed.stdout == b"", "unexpected stdout")
            self.assertTrue(completed.stderr == ERROR, "unexpected stderr")
            return None
        self.assertTrue(completed.stderr == b"", "unexpected stderr")
        return json.loads(completed.stdout)

    def test_offline_inventory_preserves_interrupted_state(self):
        empty = self.inspect_spool()
        self.assertEqual(empty, {
            "outstandingLimit": 256, "outstandingPackets": 0, "outstandingRemaining": 256,
            "pendingPackets": 0, "attemptedPendingPackets": 0, "quarantinedPackets": 0,
            "temporaryPackets": 0, "retainedPackets": 0, "legacyPackets": 0, "packetBytes": 0,
            "appliedLimit": 4096, "appliedReceipts": 0, "appliedRemaining": 4096,
            "appliedReceiptBytes": 0, "retiredLimit": 16384, "retiredReceipts": 0,
            "retiredRemaining": 16384, "retiredReceiptBytes": 0,
            "temporaryReceipts": 0, "temporaryReceiptBytes": 0,
            "committedReceiptOverlaps": 0, "temporaryReceiptOverlaps": 0,
            "hasUncertainState": False,
        })
        process, retained = self.start_ready()
        self.inspect_spool(success=False)
        process.send_signal(signal.SIGTERM)
        self.complete(process, 0)
        identity = "r" + os.urandom(32).hex().upper()
        packet = b"synthetic attempted packet"
        body = f"1\n{identity}\n{hashlib.sha256(packet).hexdigest().upper()}\n".encode("ascii")
        receipt = body + hashlib.sha256(body).hexdigest().upper().encode("ascii") + b"\n"
        applied = self.spool / (identity + ".applied")
        pending = self.spool / (identity + ".2.0.pending")
        partial = self.spool / (identity + ".applied.tmp")
        unrelated_partial = self.spool / ("r" + os.urandom(32).hex().upper() + ".applied.tmp")
        temporary = self.spool / (uuid.uuid4().hex + ".0.0.tmp")
        self.private_file(applied, receipt)
        self.private_file(pending, packet)
        self.private_file(partial, b"partial")
        self.private_file(unrelated_partial, b"")
        self.private_file(temporary, b"unpublished")
        def snapshot():
            return {p.name: (p.read_bytes(), p.stat().st_mode, p.stat().st_mtime_ns)
                    for p in self.spool.iterdir() if p.name != ".collector.lock"}
        before = snapshot()
        self.assertEqual(self.inspect_spool(), {
            "outstandingLimit": 256, "outstandingPackets": 3, "outstandingRemaining": 253,
            "pendingPackets": 1, "attemptedPendingPackets": 1, "quarantinedPackets": 1,
            "temporaryPackets": 1, "retainedPackets": 1, "legacyPackets": 2,
            "packetBytes": len(packet) + retained.stat().st_size + len(b"unpublished"),
            "appliedLimit": 4096, "appliedReceipts": 1, "appliedRemaining": 4095,
            "appliedReceiptBytes": 198, "retiredLimit": 16384, "retiredReceipts": 0,
            "retiredRemaining": 16384, "retiredReceiptBytes": 0,
            "temporaryReceipts": 2, "temporaryReceiptBytes": 7,
            "committedReceiptOverlaps": 1, "temporaryReceiptOverlaps": 1,
            "hasUncertainState": True,
        })
        self.assertEqual(snapshot(), before)
        self.complete(self.launch(), 1)
        self.assertEqual(snapshot(), before)
        self.inspect_spool("--private-selectors", success=False)
        self.private_file(partial, b"x" * 199)
        self.inspect_spool(success=False)
        self.private_file(partial, b"partial")
        self.private_file(applied, receipt[:-1] + b"X")
        self.inspect_spool(success=False)
        self.private_file(applied, receipt)
        unknown = self.spool / "unknown"
        self.private_file(unknown, b"invalid")
        self.inspect_spool(success=False)
        unknown.unlink()
        partial.chmod(0o644)
        self.inspect_spool(success=False)
        partial.chmod(0o600)
        partial.unlink()
        partial.symlink_to(applied)
        self.inspect_spool(success=False)
        self.assertTrue(partial.is_symlink())
        partial.unlink()
        self.private_file(partial, b"partial")
        self.assertEqual(self.inspect_spool()["committedReceiptOverlaps"], 1)

    def retention_plan(self, *candidates, success=True, confirm=True):
        args = [str(EXECUTABLE), "receipt-retention-plan", str(self.spool)]
        if confirm:
            args.append("--confirm-closed")
        completed = subprocess.run(args + list(candidates), stdin=subprocess.DEVNULL,
                                   capture_output=True, timeout=TIMEOUT, check=False)
        self.assertEqual(completed.returncode, 0 if success else 1)
        if not success:
            self.assertTrue(completed.stdout == b"", "unexpected stdout")
            self.assertTrue(completed.stderr == ERROR, "unexpected stderr")
            return None
        self.assertTrue(completed.stderr == b"", "unexpected stderr")
        return json.loads(completed.stdout)

    def test_receipt_retention_plan_never_releases_identity(self):
        def receipt(identity):
            body = f"1\n{identity}\n{'A' * 64}\n".encode("ascii")
            path = self.spool / (identity + ".applied")
            self.private_file(path, body + hashlib.sha256(body).hexdigest().upper().encode("ascii") + b"\n")
            return path

        def selection(identity, days):
            closed = datetime.now(timezone.utc) - timedelta(days=days)
            return identity + "@" + closed.strftime("%Y-%m-%dT%H:%M:%SZ")

        first, second, unknown = ["r" + os.urandom(32).hex().upper() for _ in range(3)]
        applied, recent = receipt(first), receipt(second)
        old, young, absent = selection(first, 31), selection(second, 29), selection(unknown, 40)
        # Fresh file mtime is deliberately unrelated to independently supplied closure.
        before = {p.name: (p.read_bytes(), p.stat().st_mtime_ns) for p in (applied, recent)}
        self.assertEqual(self.retention_plan(old, young, absent), {
            "requested": 3, "eligible": 1, "unknown": 1, "uncertain": 0,
            "tooRecent": 1, "eligibleLogicalBytes": 198, "minimumRetentionDays": 30,
        })
        self.retention_plan(old, confirm=False, success=False)
        self.retention_plan(success=False)
        self.retention_plan(old, old, success=False)
        self.retention_plan(old, selection(first, 35), success=False)
        self.retention_plan(old.lower(), success=False)
        self.retention_plan(selection(first, -1), success=False)
        self.retention_plan(first + "@1970-01-01T00:00:00Z", success=False)
        self.retention_plan(old[:-1] + "+00:00", success=False)
        self.retention_plan(*[selection("r" + f"{i:064X}", 40) for i in range(17)], success=False)
        pending = self.spool / (uuid.uuid4().hex + ".0.0.pending")
        self.private_file(pending, b"unrelated packet")
        blocked = {"requested": 3, "eligible": 0, "unknown": 1, "uncertain": 2,
                   "tooRecent": 0, "eligibleLogicalBytes": 0, "minimumRetentionDays": 30}
        self.assertEqual(self.retention_plan(old, young, absent), blocked)
        pending.unlink()
        partial = self.spool / (first + ".applied.tmp")
        self.private_file(partial, b"partial")
        self.assertEqual(self.retention_plan(old, young, absent), blocked)
        self.assertEqual(partial.read_bytes(), b"partial")
        partial.unlink()
        self.assertEqual({p.name: (p.read_bytes(), p.stat().st_mtime_ns) for p in (applied, recent)}, before)
        self.assertEqual(self.inspect_spool()["appliedReceipts"], 2)
        original = applied.read_bytes()
        self.private_file(applied, original[:-1] + b"X")
        self.retention_plan(old, success=False)
        self.assertEqual(applied.read_bytes(), original[:-1] + b"X")
        self.private_file(applied, original)
        process, retained = self.start_ready()
        self.retention_plan(old, success=False)
        process.send_signal(signal.SIGTERM)
        self.complete(process, 0)
        self.assertEqual(self.retention_plan(old, young, absent), blocked)
        self.assertTrue(retained.exists())

    def test_receipt_archive_copy_is_deterministic_and_preserves_source(self):
        archive = self.spool.parent / "archive"
        archive.mkdir(mode=0o700)
        archive.chmod(0o700)
        identity = "r" + os.urandom(32).hex().upper()
        body = f"1\n{identity}\n{'B' * 64}\n".encode("ascii")
        receipt = body + hashlib.sha256(body).hexdigest().upper().encode("ascii") + b"\n"
        source = self.spool / (identity + ".applied")
        self.private_file(source, receipt)
        closed = datetime.now(timezone.utc).replace(microsecond=0) - timedelta(days=31)
        def selection(when):
            return identity + "@" + when.strftime("%Y-%m-%dT%H:%M:%SZ")
        old = selection(closed)
        def copy(candidate=old, destination=archive, confirm=True, success=True):
            args = [str(EXECUTABLE), "receipt-archive-copy", str(self.spool), str(destination)]
            if confirm:
                args.append("--confirm-closed")
            result = subprocess.run(args + [candidate], stdin=subprocess.DEVNULL,
                                    capture_output=True, timeout=TIMEOUT, check=False)
            self.assertEqual(result.returncode, 0 if success else 1)
            if not success:
                self.assertEqual(result.stdout, b"")
                self.assertEqual(result.stderr, ERROR)
                return None
            self.assertEqual(result.stderr, b"")
            return json.loads(result.stdout)
        before = (source.read_bytes(), source.stat().st_mtime_ns, source.stat().st_mode)
        target = archive / (identity + ".archive")
        temporary = target.with_suffix(".archive.tmp")
        copy(confirm=False, success=False)
        copy(selection(closed + timedelta(days=3)), success=False)
        copy("r" + "0" * 64 + old[65:], success=False)
        copy(destination=self.spool, success=False)
        copy(destination=self.spool.parent, success=False)
        archive.chmod(0o755)
        copy(success=False)
        archive.chmod(0o700)
        alias = archive.parent / "archive-alias"
        alias.symlink_to(archive, target_is_directory=True)
        copy(destination=alias, success=False)
        alias.unlink()
        partial = self.spool / (identity + ".applied.tmp")
        self.private_file(partial, b"partial")
        copy(success=False)
        partial.unlink()
        pending = self.spool / (uuid.uuid4().hex + ".0.0.pending")
        self.private_file(pending, b"unrelated packet")
        copy(success=False)
        pending.unlink()
        self.private_file(temporary, b"partial")
        copy(success=False)
        self.assertEqual(temporary.read_bytes(), b"partial")
        temporary.unlink()
        self.assertEqual(list(archive.iterdir()), [])
        self.assertEqual(copy(), {"stored": True, "alreadyArchived": False})
        delta = closed - datetime(1, 1, 1, tzinfo=timezone.utc)
        ticks = (delta.days * 86400 + delta.seconds) * 10000000
        expected_body = b"RDSNARC1" + ticks.to_bytes(8, "little", signed=True) + receipt
        expected = expected_body + hashlib.sha256(expected_body).digest()
        self.assertEqual(target.read_bytes(), expected)
        self.assertEqual(len(expected), 246)
        self.assertEqual(target.stat().st_mode & 0o777, 0o600)
        timestamp = target.stat().st_mtime_ns
        self.assertEqual(copy(), {"stored": False, "alreadyArchived": True})
        self.assertEqual(target.stat().st_mtime_ns, timestamp)
        copy(selection(closed - timedelta(days=1)), success=False)
        self.assertEqual(target.read_bytes(), expected)
        self.private_file(temporary, expected)
        copy(success=False)
        temporary.unlink()
        self.private_file(target, expected[:-1] + bytes([expected[-1] ^ 1]))
        copy(success=False)
        self.assertNotEqual(target.read_bytes(), expected)
        self.private_file(target, expected)
        target.chmod(0o640)
        copy(success=False)
        target.chmod(0o600)
        target.unlink()
        target.symlink_to(source)
        copy(success=False)
        self.assertTrue(target.is_symlink())
        target.unlink()
        self.assertEqual(copy(), {"stored": True, "alreadyArchived": False})
        self.assertEqual((source.read_bytes(), source.stat().st_mtime_ns, source.stat().st_mode), before)
        self.assertEqual(self.inspect_spool()["appliedReceipts"], 1)
        process, retained = self.start_ready()
        copy(success=False)
        process.send_signal(signal.SIGTERM)
        self.complete(process, 0)
        self.assertTrue(retained.exists())
        self.assertEqual(target.read_bytes(), expected)

    def test_receipt_archive_verification_is_independent_and_strict(self):
        archive = self.spool.parent / "archive"
        archive.mkdir(mode=0o700)
        archive.chmod(0o700)
        identity = "r" + os.urandom(32).hex().upper()
        def receipt_for(value):
            body = f"1\n{value}\n{'B' * 64}\n".encode("ascii")
            return body + hashlib.sha256(body).hexdigest().upper().encode("ascii") + b"\n"
        source = self.spool / (identity + ".applied")
        self.private_file(source, receipt_for(identity))
        closed = datetime.now(timezone.utc).replace(microsecond=0) - timedelta(days=31)
        candidate = identity + "@" + closed.strftime("%Y-%m-%dT%H:%M:%SZ")
        copied = subprocess.run([str(EXECUTABLE), "receipt-archive-copy", str(self.spool),
                                 str(archive), "--confirm-closed", candidate],
                                capture_output=True, timeout=TIMEOUT, check=False)
        self.assertEqual(copied.returncode, 0)
        self.assertEqual(json.loads(copied.stdout), {"stored": True, "alreadyArchived": False})
        target = archive / (identity + ".archive")
        original = target.read_bytes()
        source.unlink()  # Synthetic fixture only: independent archive custody.
        self.key.unlink()
        self.spool.rename(self.spool.parent / "unavailable-spool")
        def verify(value=identity, directory=archive, extra=(), success=True):
            result = subprocess.run([str(EXECUTABLE), "receipt-archive-verify", str(directory), value, *extra],
                                    stdin=subprocess.DEVNULL, capture_output=True, timeout=TIMEOUT, check=False)
            self.assertEqual(result.returncode, 0 if success else 1)
            if success:
                self.assertEqual(result.stderr, b"")
                self.assertEqual(json.loads(result.stdout),
                                 {"receipts": 1, "receiptBytes": 198, "archiveBytes": 246})
            else:
                self.assertEqual(result.stdout, b"")
                self.assertEqual(result.stderr, ERROR)

        before = (target.read_bytes(), target.stat().st_mtime_ns, target.stat().st_mode)
        verify()
        verify()
        self.assertEqual((target.read_bytes(), target.stat().st_mtime_ns, target.stat().st_mode), before)
        self.assertEqual(list(archive.iterdir()), [target])
        verify(value=identity.lower(), success=False)
        verify(value="../" + identity, success=False)
        verify(value="r" + "0" * 64, success=False)
        verify(extra=("unexpected",), success=False)
        archive.chmod(0o755)
        verify(success=False)
        archive.chmod(0o700)
        alias = archive.parent / "archive-alias"
        alias.symlink_to(archive, target_is_directory=True)
        verify(directory=alias, success=False)
        alias.unlink()
        temporary = target.with_suffix(".archive.tmp")
        self.private_file(temporary, original)
        verify(success=False)
        self.assertEqual(temporary.read_bytes(), original)
        temporary.unlink()
        temporary.mkdir()
        verify(success=False)
        temporary.rmdir()
        temporary.symlink_to(archive / "missing")
        verify(success=False)
        temporary.unlink()
        def rehash(body):
            return body + hashlib.sha256(body).digest()
        wrong_id = "r" + "0" * 64
        bad_inner = bytearray(original[:-32])
        bad_inner[16 + 197] ^= 1
        # The outer checksum is deliberately recomputed for semantic corruption.
        for invalid in (
            original[:-1], original + b"x",
            original[:-1] + bytes([original[-1] ^ 1]),
            rehash(b"WRONGMAG" + original[8:-32]),
            rehash(original[:8] + (0).to_bytes(8, "little", signed=True) + original[16:-32]),
            rehash(original[:8] + (2**63 - 1).to_bytes(8, "little", signed=True) + original[16:-32]),
            rehash(original[:16] + receipt_for(wrong_id)),
            rehash(bytes(bad_inner)),
        ):
            self.private_file(target, invalid)
            verify(success=False)
            self.assertEqual(target.read_bytes(), invalid)
        self.private_file(target, original)
        target.chmod(0o640)
        verify(success=False)
        target.chmod(0o600)
        target.unlink()
        elsewhere = archive.parent / "external"
        self.private_file(elsewhere, original)
        target.symlink_to(elsewhere)
        verify(success=False)
        self.assertTrue(target.is_symlink())
        target.unlink()
        self.private_file(target, original)
        verify()
        self.assertEqual(target.read_bytes(), original)

    def test_receipt_retirement_preserves_identity_and_refuses_conflicts(self):
        archive = self.spool.parent / "archive"
        archive.mkdir(mode=0o700)
        archive.chmod(0o700)
        identity = "r" + os.urandom(32).hex().upper()
        body = f"1\n{identity}\n{'B' * 64}\n".encode("ascii")
        receipt = body + hashlib.sha256(body).hexdigest().upper().encode("ascii") + b"\n"
        source = self.spool / (identity + ".applied")
        retired = source.with_suffix(".retired")
        self.private_file(source, receipt)
        closed = datetime.now(timezone.utc).replace(microsecond=0) - timedelta(days=31)
        candidate = identity + "@" + closed.strftime("%Y-%m-%dT%H:%M:%SZ")
        def retire(selection=candidate, confirm=True, success=True):
            args = [str(EXECUTABLE), "receipt-archive-retire", str(self.spool), str(archive)]
            if confirm:
                args.append("--confirm-archive-custody")
            result = subprocess.run(args + [selection], stdin=subprocess.DEVNULL,
                                    capture_output=True, timeout=TIMEOUT, check=False)
            self.assertEqual(result.returncode, 0 if success else 1)
            if success:
                self.assertEqual(result.stderr, b"")
                return json.loads(result.stdout)
            self.assertEqual(result.stdout, b"")
            self.assertEqual(result.stderr, ERROR)

        retire(success=False)  # No archive yet.
        copied = subprocess.run([str(EXECUTABLE), "receipt-archive-copy", str(self.spool),
                                 str(archive), "--confirm-closed", candidate],
                                capture_output=True, timeout=TIMEOUT, check=False)
        self.assertEqual(copied.returncode, 0)
        target = archive / (identity + ".archive")
        archived = target.read_bytes()
        before = (source.read_bytes(), source.stat().st_mode, source.stat().st_mtime_ns)
        retire(confirm=False, success=False)
        retire(identity + "@" + (closed - timedelta(days=1)).strftime("%Y-%m-%dT%H:%M:%SZ"), success=False)
        partial = target.with_suffix(".archive.tmp")
        self.private_file(partial, archived)
        retire(success=False)
        partial.unlink()
        self.private_file(target, archived[:-1] + bytes([archived[-1] ^ 1]))
        retire(success=False)
        self.private_file(target, archived)
        pending = self.spool / (uuid.uuid4().hex + ".0.0.pending")
        self.private_file(pending, b"unrelated packet")
        retire(success=False)
        pending.unlink()
        temporary = source.with_suffix(".applied.tmp")
        self.private_file(temporary, b"partial")
        retire(success=False)
        temporary.unlink()
        self.assertEqual((source.read_bytes(), source.stat().st_mode, source.stat().st_mtime_ns), before)
        self.assertFalse(retired.exists())
        self.assertEqual(retire(), {"retired": True, "alreadyRetired": False})
        self.assertFalse(source.exists())
        self.assertEqual((retired.read_bytes(), retired.stat().st_mode, retired.stat().st_mtime_ns), before)
        self.assertEqual(target.read_bytes(), archived)
        self.assertEqual(retire(), {"retired": False, "alreadyRetired": True})
        inventory = self.inspect_spool()
        self.assertEqual(inventory["appliedReceipts"], 0)
        self.assertEqual(inventory["appliedRemaining"], 4096)
        self.assertEqual(inventory["retiredReceipts"], 1)
        self.assertEqual(inventory["retiredRemaining"], 16383)
        self.assertEqual(inventory["retiredReceiptBytes"], 198)
        self.private_file(source, receipt)
        self.inspect_spool(success=False)
        retire(success=False)
        self.assertEqual(source.read_bytes(), receipt)
        source.unlink()
        collision = self.spool / (identity + ".1.0.pending")
        self.private_file(collision, b"unexpected replay")
        self.complete(self.launch(), 1)
        self.assertTrue(collision.exists())
        collision.unlink()
        self.private_file(retired, receipt[:-1] + b"X")
        self.complete(self.launch(), 1)
        self.private_file(retired, receipt)
        process, retained = self.start_ready()
        retire(success=False)
        process.send_signal(signal.SIGTERM)
        self.complete(process, 0)
        self.assertTrue(retained.exists())
        self.assertEqual(retired.read_bytes(), receipt)

    def test_offline_stage_retained_uses_only_exact_evidence(self):
        ledger = self.spool.parent / "ledger"
        capture = self.spool.parent / "capture"
        for directory in (ledger, capture):
            directory.mkdir(mode=0o700)
            directory.chmod(0o700)
        generation, token = uuid.uuid4().hex, uuid.uuid4().hex
        queue = "SYNTHETIC123"
        envelope = (
            f"*** ENVELOPE RECORDS deferred/{queue} ***\n"
            f"named_attribute: envelope_id={token}\n"
            "sender: feedback@lab.test\n"
            "original_recipient: first@lab.test\nrecipient: first@lab.test\n"
            f"*** HEADER EXTRACTED deferred/{queue} ***\n"
            f"*** MESSAGE FILE END deferred/{queue} ***\n"
        ).encode()
        # Use the explicitly supplied built administration executable.
        admin = ADMIN_EXECUTABLE
        original = capture / "envelope.txt"
        outcome = capture / "bounce.txt"
        report = capture / "report.eml"
        self.private_file(original, envelope)
        bounce = b"recipient=first@lab.test\noriginal_recipient=first@lab.test\nstatus=5.1.1\naction=failed\n\n"
        self.private_file(outcome, bounce)
        flag = "--confirm-provenance"
        prefix = [str(admin), "register-original", str(ledger), "feedback@lab.test", "lab", queue, generation, token]
        registered = subprocess.run(prefix + [str(original), flag], capture_output=True, timeout=TIMEOUT, check=False)
        self.assertEqual(registered.returncode, 0)
        prefix[1] = "register-outcome"
        registered = subprocess.run(prefix + ["bounce", "0", str(outcome), flag], capture_output=True, timeout=TIMEOUT, check=False)
        self.assertEqual(registered.returncode, 0)
        def wire(envid=token, status="5.1.1"):
            return (
                "MIME-Version: 1.0\r\nContent-Type: multipart/report; report-type=delivery-status; boundary=lab-boundary\r\n\r\n"
                "--lab-boundary\r\nContent-Type: text/plain\r\n\r\nSynthetic report\r\n"
                "--lab-boundary\r\nContent-Type: message/delivery-status\r\n\r\n"
                f"Reporting-MTA: dns; relay.lab.test\r\nOriginal-Envelope-Id: {envid}\r\n\r\n"
                f"Final-Recipient: rfc822; first@lab.test\r\nAction: failed\r\nStatus: {status}\r\n--lab-boundary--\r\n"
            ).encode()
        self.private_file(report, wire())
        args = [str(EXECUTABLE), "stage-retained", "process-lab", "feedback@lab.test",
                str(self.spool), str(self.socket), str(self.key), str(ledger), "lab",
                queue, generation, token, "bounce", "0", str(report), flag]
        def stage(command=args, success=True):
            result = subprocess.run(command, stdin=subprocess.DEVNULL, capture_output=True,
                                    timeout=TIMEOUT, check=False)
            self.assertEqual(result.returncode, 0 if success else 1)
            if success:
                self.assertEqual(result.stderr, b"")
                return json.loads(result.stdout)
            self.assertEqual(result.stdout, b"")
            self.assertEqual(result.stderr, ERROR)

        stage(args[:-1], success=False)
        self.private_file(report, wire(uuid.uuid4().hex))
        stage(success=False)
        self.private_file(report, wire(status="5.7.1"))
        stage(success=False)
        self.private_file(report, wire())
        wrong = args.copy()
        wrong[13] = "1"
        stage(wrong, success=False)
        report.chmod(0o644)
        stage(success=False)
        report.chmod(0o600)
        self.assertEqual(list(self.spool.glob("*.pending")), [])
        self.assertEqual(stage(), {"stored": True, "duplicate": False})
        pending, = self.spool.glob("*.pending")
        frame = pending.read_bytes()
        self.assertEqual(pending.stat().st_mode & 0o777, 0o600)
        import hmac
        self.assertEqual(hmac.digest(self.key.read_bytes(), frame[:-32], "sha256"), frame[-32:])
        self.assertIn(wire(), frame)
        self.assertEqual(stage(), {"stored": False, "duplicate": True})
        self.assertEqual(pending.read_bytes(), frame)
        self.assertEqual(list(self.spool.glob("*.pending")), [pending])
        self.assertEqual(report.read_bytes(), wire())
        self.assertEqual(original.read_bytes(), envelope)
        self.assertEqual(outcome.read_bytes(), bounce)
        self.assertEqual(list(self.socket.iterdir()), [])
        # Exercise the actual supervised producer/consumer path with the same
        # retained evidence and existing pending reservation (no second packet).
        inbox = self.spool.parent / "inbox"
        inbox.mkdir(mode=0o700)
        inbox.chmod(0o700)
        capture_id = uuid.uuid4().hex
        publish = [str(EXECUTABLE), "publish-capture", str(inbox), capture_id,
                   "lab", queue, generation, token, "bounce", "0", str(report),
                   "--immutable-report", flag]
        self.assertEqual(stage(publish), {"stored": True, "alreadyPublished": False})
        ready = inbox / (capture_id + ".ready")
        staged = inbox / (capture_id + ".staged")
        original_package = ready.read_bytes()
        inspect = [str(EXECUTABLE), "inspect-inbox", str(inbox)]
        self.assertEqual(stage(inspect), {
            "limit": 64, "ready": 1, "staged": 0, "temporary": 0, "remaining": 63,
            "completeBytes": len(original_package), "temporaryBytes": 0, "hasUncertainState": False
        })
        self.assertEqual(stage(publish), {"stored": False, "alreadyPublished": True})
        run = [str(EXECUTABLE), "run-inbox", "process-lab", "feedback@lab.test",
               str(self.spool), str(self.socket), str(self.key), str(ledger), str(inbox),
               "1", "--trust-protected-producer"]
        self.complete(self.launch(run[:-1]), 1)
        process = self.launch(run)
        deadline = time.monotonic() + TIMEOUT
        while not staged.exists():
            self.assertIsNone(process.poll(), "inbox consumer failed")
            self.assertLess(time.monotonic(), deadline, "inbox staging timed out")
            time.sleep(0.02)
        process.send_signal(signal.SIGTERM)
        self.complete(process, 0)
        self.assertFalse(ready.exists())
        self.assertEqual(staged.read_bytes(), original_package)
        archive = self.spool.parent / "capture-archive"
        archive.mkdir(mode=0o700)
        archive.chmod(0o700)
        copy = [str(EXECUTABLE), "capture-archive-copy", str(inbox), str(archive), capture_id]
        verify = [str(EXECUTABLE), "capture-archive-verify", str(archive), capture_id]
        self.assertEqual(stage(copy), {"stored": True, "alreadyArchived": False})
        target = archive / (capture_id + ".capture")
        self.assertEqual(target.read_bytes(), original_package)
        self.assertEqual(target.stat().st_mode & 0o777, 0o600)
        self.assertEqual(stage(verify), {"packages": 1, "bytes": len(original_package)})
        self.assertEqual(stage(copy), {"stored": False, "alreadyArchived": True})
        temporary_archive = target.with_suffix(".capture.tmp")
        self.private_file(temporary_archive, b"partial")
        stage(copy, success=False)
        stage(verify, success=False)
        self.assertEqual(temporary_archive.read_bytes(), b"partial")
        temporary_archive.unlink()
        self.private_file(target, original_package[:-1] + bytes([original_package[-1] ^ 1]))
        stage(copy, success=False)
        stage(verify, success=False)
        self.private_file(target, original_package)
        # Verification is independent of the inbox and archive copy cannot select ready.
        staged.rename(ready)
        self.assertEqual(stage(verify), {"packages": 1, "bytes": len(original_package)})
        stage(copy, success=False)
        ready.rename(staged)
        self.assertEqual(staged.read_bytes(), original_package)
        self.assertEqual(stage(publish), {"stored": False, "alreadyPublished": True})
        packets = list(self.spool.glob("*.pending"))
        self.assertEqual(len(packets), 1)
        self.assertEqual(packets[0].read_bytes(), frame)
        # Simulate crash before ready->staged rename, in disposable fixture only.
        staged.rename(ready)
        process = self.launch(run)
        deadline = time.monotonic() + TIMEOUT
        while not staged.exists():
            self.assertIsNone(process.poll())
            self.assertLess(time.monotonic(), deadline)
            time.sleep(0.02)
        process.send_signal(signal.SIGTERM)
        self.complete(process, 0)
        self.assertEqual(staged.read_bytes(), original_package)
        partial = inbox / (uuid.uuid4().hex + ".tmp")
        self.private_file(partial, b"interrupted")
        self.complete(self.launch(run), 1)
        self.assertEqual(partial.read_bytes(), b"interrupted")
        self.assertEqual(stage(inspect), {
            "limit": 64, "ready": 0, "staged": 1, "temporary": 1, "remaining": 62,
            "completeBytes": len(original_package), "temporaryBytes": 11, "hasUncertainState": True
        })
        partial.unlink()
        malformed = inbox / (uuid.uuid4().hex + ".ready")
        self.private_file(malformed, original_package[:-1] + bytes([original_package[-1] ^ 1]))
        self.complete(self.launch(run), 1)
        self.assertTrue(malformed.exists())
        stage(inspect, success=False)
        self.assertEqual(staged.read_bytes(), original_package)
        malformed.unlink()
        # Validate staged contents as well, even though no automatic replay is allowed.
        self.private_file(staged, original_package[:-1] + bytes([original_package[-1] ^ 1]))
        stage(inspect, success=False)
        self.private_file(staged, original_package)
        # Fill the structural bound with valid synthetic packages.
        for i in range(63):
            self.private_file(inbox / (uuid.uuid4().hex + ".staged"), original_package)
        self.assertEqual(stage(inspect)["remaining"], 0)
        new_publish = publish.copy()
        new_publish[3] = uuid.uuid4().hex
        stage(new_publish, success=False)
        self.assertEqual(stage(publish), {"stored": False, "alreadyPublished": True})
        overflow = inbox / (uuid.uuid4().hex + ".staged")
        self.private_file(overflow, original_package)
        stage(inspect, success=False)
        overflow.unlink()  # Synthetic fixture only.
        release = [str(EXECUTABLE), "capture-archive-release", str(inbox), str(archive),
                   capture_id, "--confirm-archive-custody"]
        stage(release[:-1], success=False)
        staged.rename(ready)
        stage(release, success=False)
        ready.rename(staged)
        self.private_file(temporary_archive, b"partial")
        stage(release, success=False)
        temporary_archive.unlink()
        self.private_file(target, original_package[:-1] + bytes([original_package[-1] ^ 1]))
        stage(release, success=False)
        self.private_file(target, original_package)
        self.assertEqual(staged.read_bytes(), original_package)
        self.assertEqual(stage(release), {"removed": True})
        self.assertFalse(staged.exists())
        self.assertEqual(stage(release), {"removed": False})
        self.assertEqual(stage(inspect)["remaining"], 1)
        self.assertEqual(target.read_bytes(), original_package)
        self.assertEqual(report.read_bytes(), wire())
        self.assertEqual(original.read_bytes(), envelope)
        self.assertEqual(outcome.read_bytes(), bounce)
        self.assertEqual(len(list(self.spool.glob("*.pending"))), 1)
        # Reclaimed capacity may be used for a fresh capture ID; old source
        # report identity remains reserved by the spool, not by the inbox.
        self.assertEqual(stage(new_publish), {"stored": True, "alreadyPublished": False})
        self.assertEqual(stage(inspect)["remaining"], 0)

    def test_restored_collector_verification_never_replays_or_repairs(self):
        ledger = self.spool.parent / "restored-ledger"
        inbox = self.spool.parent / "restored-inbox"
        for directory in (ledger, inbox):
            directory.mkdir(mode=0o700)
            directory.chmod(0o700)
        args = [str(EXECUTABLE), "verify-restored-state", str(self.spool),
                str(ledger), str(inbox), "feedback@lab.test", "--confirm-offline"]
        def verify(command=args, success=True):
            result = subprocess.run(command, stdin=subprocess.DEVNULL, capture_output=True,
                                    timeout=TIMEOUT, check=False)
            self.assertEqual(result.returncode, 0 if success else 1)
            if success:
                self.assertEqual(result.stderr, b"")
                return json.loads(result.stdout)
            self.assertEqual(result.stdout, b"")
            self.assertEqual(result.stderr, ERROR)

        self.assertEqual(verify(), {"verified": True, "appliedReceipts": 0,
                                    "retiredReceipts": 0, "originalBindings": 0,
                                    "outcomeSnapshots": 0, "retiredGenerations": 0,
                                    "stagedPackages": 0})
        verify(args[:-1], success=False)
        same = args.copy()
        same[4] = same[3]
        verify(same, success=False)
        pending = self.spool / (uuid.uuid4().hex + ".1.0.pending")
        self.private_file(pending, b"ambiguous residual")
        verify(success=False)
        self.assertEqual(pending.read_bytes(), b"ambiguous residual")
        pending.unlink()
        partial = inbox / (uuid.uuid4().hex + ".tmp")
        self.private_file(partial, b"partial")
        verify(success=False)
        self.assertEqual(partial.read_bytes(), b"partial")
        partial.unlink()
        generation = uuid.uuid4().hex
        temporary = ledger / (generation + ".binding.tmp")
        self.private_file(temporary, b"partial evidence")
        verify(success=False)
        self.assertEqual(temporary.read_bytes(), b"partial evidence")
        temporary.unlink()
        identity = "r" + os.urandom(32).hex().upper()
        body = f"1\n{identity}\n{'B' * 64}\n".encode("ascii")
        receipt = body + hashlib.sha256(body).hexdigest().upper().encode("ascii") + b"\n"
        applied = self.spool / (identity + ".applied")
        self.private_file(applied, receipt)
        self.assertEqual(verify()["appliedReceipts"], 1)
        process, retained = self.start_ready()
        verify(success=False)
        process.send_signal(signal.SIGTERM)
        self.complete(process, 0)
        verify(success=False)
        retained.unlink()  # Disposable fixture only.
        self.key.unlink()
        self.assertEqual(verify()["appliedReceipts"], 1)
        self.assertEqual(applied.read_bytes(), receipt)
        self.assertEqual(list(self.socket.iterdir()), [])

    def test_invalid_key_fails_before_ownership(self):
        self.private_file(self.key, os.urandom(31))
        self.complete(self.launch(), 1)
        self.assertEqual(list(self.spool.iterdir()), [])
        self.private_file(self.key, os.urandom(32))
        self.key.chmod(0o640)
        self.complete(self.launch(), 1)
        self.assertEqual(list(self.spool.iterdir()), [])
        self.key.chmod(0o600)
        alias = self.secrets / "alias"
        alias.symlink_to(self.key)
        args = self.args.copy()
        args[-2] = str(alias)
        self.complete(self.launch(args), 1)
        self.assertEqual(list(self.spool.iterdir()), [])

    def test_running_spool_fault_fails_closed_and_retains_evidence(self):
        process, retained = self.start_ready()
        unexpected = self.spool / "unexpected"
        self.private_file(unexpected, b"synthetic fault witness")
        self.complete(process, 1)
        self.assertTrue(unexpected.exists())
        self.assertTrue(retained.exists())
        # Only the test/operator resolves the fault. No automatic deletion or restart.
        unexpected.unlink()
        restarted, another = self.start_ready()
        restarted.send_signal(signal.SIGTERM)
        self.complete(restarted, 0)
        self.assertTrue(retained.exists())
        self.assertTrue(another.exists())


if __name__ == "__main__":
    if sys.platform != "linux" or len(sys.argv) not in (2, 3):
        raise SystemExit("usage: run-lifecycle.py <built Linux collector executable> [built ledger admin executable]")
    EXECUTABLE = Path(sys.argv[1]).resolve(strict=True)
    ADMIN_EXECUTABLE = (Path(sys.argv[2]) if len(sys.argv) == 3 else
                        EXECUTABLE.parents[4] / "PostfixLedgerAdmin/bin/Release/net11.0/PostfixLedgerAdmin").resolve(strict=True)
    del sys.argv[1:]
    if any(not path.is_file() or not os.access(path, os.X_OK) for path in (EXECUTABLE, ADMIN_EXECUTABLE)):
        raise SystemExit("collector or ledger admin executable is not runnable")
    unittest.main(verbosity=2)
