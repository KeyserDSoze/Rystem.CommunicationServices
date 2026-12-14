#!/usr/bin/env python3
"""Exercise the built offline administration process with synthetic private state."""
import fcntl
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import uuid

ERROR = b"Postfix ledger administration failed; review private configuration and ledger state.\n"


class LedgerAdmin(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="rystem-ledger-admin-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.root.chmod(0o700)

    def invoke(self, command, *args, success=True, directory=None):
        completed = subprocess.run(
            [str(EXECUTABLE), command, str(directory or self.root), "feedback@lab.test", *args],
            stdin=subprocess.DEVNULL, capture_output=True, timeout=15, check=False,
        )
        self.assertEqual(completed.returncode, 0 if success else 1)
        if not success:
            self.assertTrue(completed.stdout == b"", "unexpected stdout")
            self.assertTrue(completed.stderr == ERROR, "unexpected stderr")
            return None
        self.assertTrue(completed.stderr == b"", "unexpected stderr")
        return json.loads(completed.stdout)

    @staticmethod
    def write_private(path, data):
        path.write_bytes(data)
        path.chmod(0o600)

    def snapshot(self):
        return {p.name: p.read_bytes() for p in self.root.iterdir()
                if p.name != ".generation.lock"}

    def test_protected_capture_registration(self):
        with tempfile.TemporaryDirectory(prefix="rystem-private-capture-") as directory:
            capture = Path(directory)
            capture.chmod(0o700)
            generation, token = uuid.uuid4().hex, uuid.uuid4().hex
            queue = "SYNTHETIC123"
            identity = ("lab", queue, generation, token)
            envelope = capture / "envelope.txt"
            outcome = capture / "bounce.txt"
            wire = (
                f"*** ENVELOPE RECORDS deferred/{queue} ***\n"
                f"named_attribute: envelope_id={token}\n"
                "sender: feedback@lab.test\n"
                "original_recipient: first@lab.test\nrecipient: first@lab.test\n"
                f"*** HEADER EXTRACTED deferred/{queue} ***\n"
                f"*** MESSAGE FILE END deferred/{queue} ***\n"
            ).encode()
            bounce = b"recipient=first@lab.test\noriginal_recipient=first@lab.test\nstatus=5.1.1\naction=failed\n\n"
            self.write_private(envelope, wire)
            self.write_private(outcome, bounce)
            flag = "--confirm-provenance"
            self.invoke("register-original", *identity, str(envelope), success=False)
            self.invoke("register-outcome", *identity, "bounce", "0", str(outcome), flag, success=False)
            envelope.chmod(0o644)
            self.invoke("register-original", *identity, str(envelope), flag, success=False)
            envelope.chmod(0o600)
            alias = capture / "alias"
            alias.symlink_to(envelope)
            self.invoke("register-original", *identity, str(alias), flag, success=False)
            alias.unlink()
            self.assertEqual(self.invoke("register-original", *identity, str(envelope), flag),
                             {"stored": True, "alreadyRegistered": False})
            self.assertEqual(self.invoke("register-original", *identity, str(envelope), flag),
                             {"stored": False, "alreadyRegistered": True})
            self.invoke("register-outcome", *identity, "bounce", "1", str(outcome), flag, success=False)
            self.invoke("register-outcome", *identity, "defer", "0", str(outcome), flag, success=False)
            self.assertEqual(self.invoke("register-outcome", *identity, "bounce", "0", str(outcome), flag),
                             {"stored": True, "alreadyRegistered": False})
            self.assertEqual(self.invoke("register-outcome", *identity, "bounce", "0", str(outcome), flag),
                             {"stored": False, "alreadyRegistered": True})
            self.invoke("register-outcome", *identity, "bounce", "1", str(outcome), flag, success=False)
            before = self.snapshot()
            self.write_private(outcome, b"x" * 65537)
            self.invoke("register-outcome", *identity, "bounce", "1", str(outcome), flag, success=False)
            self.write_private(outcome, bounce)
            self.assertEqual(self.snapshot(), before)
            self.assertEqual(envelope.read_bytes(), wire)
            self.assertEqual(outcome.read_bytes(), bounce)
            self.assertEqual(self.invoke("inspect")["outcomeSnapshots"], 1)

    def test_inventory_and_explicit_batch_retry(self):
        a, b = uuid.uuid4().hex, uuid.uuid4().hex
        token = uuid.uuid4().hex
        queue = "SYNTHETIC123"
        digest = "A" * 64
        legacy = self.root / (a + ".binding")
        self.write_private(legacy, f"1\nlab\n{queue}\n{a}\n{token}\n{digest}\n".encode())
        first = self.root / (a + ".defer.1.outcome.tmp")
        second = self.root / (b + ".binding.tmp")
        self.write_private(first, b"partial-one")
        self.write_private(second, b"partial-two")
        before = self.snapshot()
        aggregate = self.invoke("inspect")
        diagnostics = self.invoke("scan-diagnostics")
        elapsed = diagnostics.pop("elapsedMilliseconds")
        self.assertIsInstance(elapsed, int)
        self.assertGreaterEqual(elapsed, 0)
        self.assertEqual(diagnostics, {
            "originalBindings": 1, "outcomeSnapshots": 0, "retiredGenerations": 0,
            "sealedGenerations": 0, "reservedGenerations": 0,
            "committedBytes": legacy.stat().st_size, "hasUncertainState": True,
        })
        self.invoke("scan-diagnostics", "--private-selectors", success=False)
        self.assertEqual(self.invoke("capacity"), {
            "liveLimit": 256, "liveUsed": 1, "liveRemaining": 255,
            "retiredLimit": 4096, "retiredUsed": 0, "retiredRemaining": 4096,
            "hasUncertainState": True,
        })
        self.assertEqual(aggregate, {
            "originalBindings": 1, "legacyBindings": 1, "sealedGenerations": 0, "reservedGenerations": 0, "retiredGenerations": 0, "outcomeSnapshots": 0,
            "committedBytes": legacy.stat().st_size, "heldFiles": 0,
            "temporaryFiles": 2, "uncertainBytes": 22,
        })
        private = self.invoke("inspect", "--private-selectors")
        self.assertEqual(private["summary"], aggregate)
        self.assertEqual({entry["selector"] for entry in private["uncertainFiles"]},
                         {a + ":defer:1", b + ":binding"})
        self.assertTrue(all(not entry["held"] for entry in private["uncertainFiles"]))
        self.assertTrue(all(set(entry) == {"selector", "held", "bytes"} for entry in private["uncertainFiles"]))
        self.assertTrue(all(value not in json.dumps(private) for value in (token, queue, digest, "partial-one")))
        self.assertEqual(before, self.snapshot())
        self.invoke("hold", a + ":defer:1", success=False)
        self.assertEqual(before, self.snapshot())
        self.assertEqual(self.invoke("hold-batch", a + ":defer:1", b + ":binding"), {"moved": 2})
        self.assertEqual(self.invoke("hold-batch", a + ":defer:1", b + ":binding"), {"moved": 0})
        self.assertEqual(first.with_suffix(".held").read_bytes(), b"partial-one")
        self.assertEqual(second.with_suffix(".held").read_bytes(), b"partial-two")
        self.assertEqual(first.with_suffix(".held").stat().st_mode & 0o777, 0o600)
        self.assertEqual(legacy.read_bytes(), before[legacy.name])
        self.assertEqual(self.invoke("inspect")["heldFiles"], 2)

    def test_archive_copy_process_roundtrip(self):
        import hashlib
        import struct
        generation = uuid.uuid4().hex
        token = uuid.uuid4().hex
        queue = "SYNTHETIC123"
        envelope = (
            f"*** ENVELOPE RECORDS deferred/{queue} ***\n"
            f"named_attribute: envelope_id={token}\n"
            "sender: feedback@lab.test\n"
            "original_recipient: first@lab.test\n"
            "recipient: first@lab.test\n"
            f"*** HEADER EXTRACTED deferred/{queue} ***\n"
            f"*** MESSAGE FILE END deferred/{queue} ***\n"
        ).encode()
        digest = hashlib.sha256(envelope).hexdigest().upper()
        binding = self.root / (generation + ".binding")
        self.write_private(binding, f"2\nlab\n{queue}\n{generation}\n{token}\n{digest}\n".encode() + envelope)
        with tempfile.TemporaryDirectory(prefix="rystem-archive-") as directory:
            archive = Path(directory)
            archive.chmod(0o700)
            candidate = generation + "@2020-01-01T00:00:00Z"
            before = self.snapshot()
            self.assertEqual(self.invoke("archive-copy", str(archive), candidate),
                             {"stored": True, "alreadyArchived": False})
            target = archive / (generation + ".archive")
            data = target.read_bytes()
            self.assertEqual(target.stat().st_mode & 0o777, 0o600)
            self.assertEqual(hashlib.sha256(data[:-32]).digest(), data[-32:])
            self.assertEqual(data[:8], b"RCSARCH1")
            self.assertEqual(data[8:40], generation.encode())
            self.assertEqual(struct.unpack_from("<i", data, 48)[0], 1)
            offset = 52
            name_size = struct.unpack_from("<i", data, offset)[0]
            offset += 4
            self.assertEqual(data[offset:offset + name_size], binding.name.encode())
            offset += name_size
            size = struct.unpack_from("<i", data, offset)[0]
            offset += 4
            self.assertEqual(data[offset:offset + size], before[binding.name])
            self.assertEqual(offset + size, len(data) - 32)
            self.assertEqual(self.invoke("archive-copy", str(archive), candidate),
                             {"stored": False, "alreadyArchived": True})
            self.invoke("archive-copy", str(archive), generation + "@2019-01-01T00:00:00Z", success=False)
            self.invoke("archive-copy", str(self.root), candidate, success=False)
            self.assertEqual(target.read_bytes(), data)
            self.assertEqual(before, self.snapshot())
            self.invoke("archive-reserve", str(archive), candidate, success=False)
            self.assertEqual(self.invoke("archive-seal", str(archive), candidate),
                             {"stored": True, "alreadySealed": False})
            self.assertEqual(self.invoke("archive-seal", str(archive), candidate),
                             {"stored": False, "alreadySealed": True})
            receipt = self.root / (generation + ".receipt")
            self.assertEqual(receipt.stat().st_mode & 0o777, 0o600)
            self.assertEqual(self.invoke("inspect")["sealedGenerations"], 1)
            self.assertIn(hashlib.sha256(data).hexdigest().upper().encode(), receipt.read_bytes())
            self.assertEqual(binding.read_bytes(), before[binding.name])
            self.assertEqual(self.invoke("archive-reserve", str(archive), candidate),
                             {"stored": True, "alreadyReserved": False})
            self.assertEqual(self.invoke("archive-reserve", str(archive), candidate),
                             {"stored": False, "alreadyReserved": True})
            reservation = self.root / (generation + ".reservation")
            self.assertEqual(reservation.stat().st_mode & 0o777, 0o600)
            self.assertEqual(self.invoke("inspect")["reservedGenerations"], 1)
            self.assertIn(token.encode(), reservation.read_bytes())
            self.assertEqual(binding.read_bytes(), before[binding.name])
            self.invoke("archive-retire", str(archive), candidate, success=False)
            self.assertTrue(binding.exists())
            self.assertEqual(self.invoke("archive-retire", str(archive), candidate, "--confirm-archive-custody"),
                             {"retired": True, "alreadyRetired": False})
            self.assertEqual(self.invoke("archive-retire", str(archive), candidate, "--confirm-archive-custody"),
                             {"retired": False, "alreadyRetired": True})
            self.assertFalse(binding.exists())
            self.assertFalse(receipt.exists())
            self.assertFalse(reservation.exists())
            tombstone = self.root / (generation + ".retired")
            self.assertEqual(tombstone.stat().st_mode & 0o777, 0o600)
            self.assertIn(token.encode(), tombstone.read_bytes())
            self.assertEqual(self.invoke("inspect")["retiredGenerations"], 1)
            self.assertEqual(self.invoke("inspect")["committedBytes"], 0)
            self.assertEqual(self.invoke("capacity"), {
                "liveLimit": 256, "liveUsed": 0, "liveRemaining": 256,
                "retiredLimit": 4096, "retiredUsed": 1, "retiredRemaining": 4095,
                "hasUncertainState": False,
            })
            self.invoke("capacity", "--private-selectors", success=False)
            # Simulate a committed retirement marker with a surviving binding.
            marker = tombstone.with_suffix(".retiring")
            tombstone.rename(marker)
            self.write_private(binding, before[binding.name])
            self.invoke("inspect", success=False)
            self.invoke("archive-recover-retirement", str(archive), candidate, success=False)
            self.assertTrue(binding.exists())
            self.assertEqual(self.invoke("archive-recover-retirement", str(archive), candidate,
                                         "--confirm-archive-custody"), {"retired": True})
            self.assertFalse(binding.exists())
            self.assertFalse(marker.exists())
            self.assertEqual(self.invoke("inspect")["retiredGenerations"], 1)
            self.assertEqual(self.invoke("archive-verify", generation, directory=archive),
                             {"originalBindings": 1, "outcomeSnapshots": 0,
                              "committedBytes": len(before[binding.name])})
            self.invoke("archive-verify", generation + ":binding", directory=archive, success=False)
            corrupt = bytearray(data)
            corrupt[48:52] = struct.pack("<i", 0)
            corrupt[-32:] = hashlib.sha256(corrupt[:-32]).digest()
            self.write_private(target, corrupt)
            self.invoke("archive-verify", generation, directory=archive, success=False)
            self.assertEqual(target.read_bytes(), corrupt)
            self.write_private(target, data)
            self.assertEqual(self.invoke("archive-verify", generation, directory=archive)["originalBindings"], 1)

    def test_retention_plan_is_aggregate_only_and_read_only(self):
        generation = uuid.uuid4().hex
        token = uuid.uuid4().hex
        legacy = self.root / (generation + ".binding")
        self.write_private(legacy, f"1\nlab\nSYNTHETIC123\n{generation}\n{token}\n{'A' * 64}\n".encode())
        unknown = uuid.uuid4().hex
        first = generation + "@2020-01-01T00:00:00Z"
        second = unknown + "@2020-01-01T00:00:00Z"
        before = self.snapshot()
        plan = self.invoke("retention-plan", first, second)
        self.assertEqual(plan, {
            "requested": 2, "eligible": 0, "unknown": 1, "legacy": 1,
            "uncertain": 0, "tooRecent": 0, "eligibleLogicalBytes": 0,
            "minimumRetentionDays": 30,
        })
        self.invoke("retention-plan", first, first, success=False)
        self.invoke("retention-plan", generation + "@9999-12-31T23:59:59Z", success=False)
        self.invoke("retention-plan", generation + "@2020-01-01T00:00:00+00:00", success=False)
        self.invoke("retention-plan", generation + "@2020-02-30T00:00:00Z", success=False)
        self.invoke("retention-plan", success=False)
        self.assertEqual(before, self.snapshot())

    def test_single_and_refusals(self):
        generation = uuid.uuid4().hex
        selection = generation + ":bounce:0"
        temporary = self.root / (generation + ".bounce.outcome.tmp")
        self.write_private(temporary, b"synthetic partial")
        before = self.snapshot()
        self.invoke("hold", generation.upper() + ":bounce:0", success=False)
        self.invoke("hold", generation + ":bounce:00", success=False)
        self.invoke("hold", generation + ":bounce:3", success=False)
        self.invoke("hold", generation + ":binding:0", success=False)
        self.invoke("hold", "../" + selection, success=False)
        self.invoke("hold-batch", selection, selection, success=False)
        self.invoke("inspect", "--unknown", success=False)
        self.invoke("delete", selection, success=False)
        self.invoke("inspect", directory=Path("relative"), success=False)
        self.assertEqual(before, self.snapshot())
        temporary.chmod(0o640)
        self.invoke("inspect", success=False)
        self.invoke("hold", selection, success=False)
        temporary.chmod(0o600)
        self.assertEqual(self.invoke("hold", selection), {"moved": 1})
        self.assertEqual(self.invoke("hold", selection), {"moved": 0})
        self.assertEqual(temporary.with_suffix(".held").read_bytes(), before[temporary.name])

    def test_lock_exclusion_and_unknown_state(self):
        # .NET FileShare.None uses a nonblocking exclusive flock on Linux.
        self.invoke("inspect")
        lock = self.root / ".generation.lock"
        with lock.open("r+b") as owner:
            fcntl.flock(owner, fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.invoke("inspect", success=False)
        self.assertEqual(self.invoke("inspect")["originalBindings"], 0)
        unknown = self.root / "unknown.tmp"
        self.write_private(unknown, b"unknown")
        before = self.snapshot()
        self.invoke("inspect", success=False)
        self.assertEqual(before, self.snapshot())


if __name__ == "__main__":
    if sys.platform != "linux" or len(sys.argv) != 2:
        raise SystemExit("usage: run-ledger-admin.py <built Linux administration executable>")
    EXECUTABLE = Path(sys.argv.pop()).resolve(strict=True)
    if not EXECUTABLE.is_file() or not os.access(EXECUTABLE, os.X_OK):
        raise SystemExit("administration executable is not runnable")
    unittest.main(verbosity=2)
