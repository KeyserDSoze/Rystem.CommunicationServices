import datetime as dt
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import psl_snapshot as psl

ROOT = Path(__file__).resolve().parents[2]
DATA = (ROOT / "src/backend/Domains/Email/PublicSuffix/public_suffix_list.dat").read_bytes()
TODAY = dt.date(2026, 12, 6)


class SnapshotTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.directory = Path(self.temp.name)
        self.meta = psl.metadata(DATA, TODAY)
        (self.directory / "public_suffix_list.dat").write_bytes(DATA)
        self.write_meta(self.meta)

    def write_meta(self, value):
        (self.directory / "snapshot.json").write_text(json.dumps(value), encoding="utf-8")

    def test_valid_snapshot(self):
        psl.check(self.directory, TODAY)

    def test_stale_snapshot_rejected(self):
        self.write_meta(psl.metadata(DATA, TODAY - dt.timedelta(days=31)))
        with self.assertRaises(ValueError):
            psl.check(self.directory, TODAY)

    def test_thirty_day_boundary_is_allowed(self):
        self.write_meta(psl.metadata(DATA, TODAY - dt.timedelta(days=30)))
        psl.check(self.directory, TODAY)

    def test_existing_candidate_is_not_overwritten(self):
        with patch.object(psl, "download") as download:
            with self.assertRaises(ValueError):
                psl.prepare(self.directory, TODAY)
            download.assert_not_called()

    def test_redirect_is_rejected(self):
        with self.assertRaises(ValueError):
            psl.NoRedirect().redirect_request(None, None, 302, "redirect", {}, "https://untrusted.invalid/")

    def test_future_date_rejected(self):
        self.write_meta(psl.metadata(DATA, TODAY + dt.timedelta(days=1)))
        with self.assertRaises(ValueError):
            psl.check(self.directory, TODAY)

    def test_hash_mismatch_rejected(self):
        (self.directory / "public_suffix_list.dat").write_bytes(DATA + b"\n")
        with self.assertRaises(ValueError):
            psl.check(self.directory, TODAY)

    def test_wrong_source_rejected(self):
        self.meta["source"] = "https://untrusted.invalid/list"
        self.write_meta(self.meta)
        with self.assertRaises(ValueError):
            psl.check(self.directory, TODAY)

    def test_truncated_or_html_rejected(self):
        for bad in (DATA[:10000], b"<html>not a list</html>", DATA.replace(b"// ===END PRIVATE DOMAINS===", b"")):
            with self.subTest(length=len(bad)), self.assertRaises(ValueError):
                psl.metadata(bad, TODAY)

    def test_candidate_is_reviewable_and_does_not_mutate_source(self):
        candidate = self.directory / "candidate"
        with patch.object(psl, "download", return_value=DATA):
            psl.prepare(candidate, TODAY)
        psl.check(candidate, TODAY)
        self.assertEqual(DATA, (candidate / "public_suffix_list.dat").read_bytes())
        self.assertEqual(self.meta, json.loads((self.directory / "snapshot.json").read_text()))

    def test_failed_download_does_not_create_candidate(self):
        candidate = self.directory / "candidate"
        with patch.object(psl, "download", side_effect=ValueError("invalid response")):
            with self.assertRaises(ValueError):
                psl.prepare(candidate, TODAY)
        self.assertFalse(candidate.exists())


if __name__ == "__main__":
    unittest.main()
