"""Offline PSL release gate and reviewed HTTPS candidate preparation."""
import argparse
import datetime as dt
import hashlib
import json
from pathlib import Path
import tempfile
import urllib.request

SOURCE = "https://publicsuffix.org/list/public_suffix_list.dat"
MAX_AGE_DAYS = 30
MAX_BYTES = 2 * 1024 * 1024
DATA_FILE = "public_suffix_list.dat"
META_FILE = "snapshot.json"
DEFAULT_DIRECTORY = Path("src/backend/Domains/Email/PublicSuffix")
MARKERS = (
    "// ===BEGIN ICANN DOMAINS===",
    "// ===END ICANN DOMAINS===",
    "// ===BEGIN PRIVATE DOMAINS===",
    "// ===END PRIVATE DOMAINS===",
)


def validate(data):
    if not 100_000 <= len(data) <= MAX_BYTES:
        raise ValueError("PSL size outside expected bounds")
    lines = data.decode("utf-8", errors="strict").splitlines()
    if not any("Mozilla Public" in line for line in lines[:10]):
        raise ValueError("PSL license notice missing")
    if any(lines.count(marker) != 1 for marker in MARKERS):
        raise ValueError("PSL section markers missing or duplicated")
    start, end, private_start, private_end = [lines.index(marker) for marker in MARKERS]
    if not start < end < private_start < private_end:
        raise ValueError("PSL sections out of order")

    def rules(part):
        return [line.strip() for line in part if line.strip() and not line.lstrip().startswith("//")]

    icann = rules(lines[start + 1:end])
    private = rules(lines[private_start + 1:private_end])
    if len(icann) < 5000 or len(private) < 1000 or "co.uk" not in icann or "blogspot.com" not in private:
        raise ValueError("PSL appears incomplete")
    if any(any(c.isspace() for c in rule) or "/" in rule or "<" in rule or ">" in rule
           for rule in icann + private):
        raise ValueError("Malformed PSL rule")
    if rules(lines[:start] + lines[end + 1:private_start] + lines[private_end + 1:]):
        raise ValueError("Unexpected content outside PSL sections")


def blob_id(data):
    # Git blob object ID for byte-for-byte reproducibility, not a signature.
    return hashlib.sha1(f"blob {len(data)}\0".encode("ascii") + data).hexdigest()


def metadata(data, today):
    validate(data)
    return {
        "source": SOURCE,
        "checked_on": today.isoformat(),
        "git_blob_sha1": blob_id(data),
        "acquisition": "official-https",
    }


def check(directory, today):
    data = (directory / DATA_FILE).read_bytes()
    validate(data)
    meta = json.loads((directory / META_FILE).read_text(encoding="utf-8"))
    if meta["source"] != SOURCE or meta["acquisition"] not in ("official-https", "upstream-git"):
        raise ValueError("PSL provenance is not recognized")
    if meta["git_blob_sha1"] != blob_id(data):
        raise ValueError("PSL metadata does not match the data bytes")
    checked = dt.date.fromisoformat(meta["checked_on"])
    age = (today - checked).days
    if age < 0 or age > MAX_AGE_DAYS:
        raise ValueError(f"PSL snapshot check age {age} days is outside 0..{MAX_AGE_DAYS}; review a fresh candidate")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ValueError("PSL download redirect rejected")


def download():
    request = urllib.request.Request(SOURCE, headers={"User-Agent": "Rystem-PSL-maintenance/1.0"})
    opener = urllib.request.build_opener(NoRedirect())
    with opener.open(request, timeout=30) as response:
        if response.status != 200 or response.geturl() != SOURCE:
            raise ValueError("Unexpected PSL download response")
        data = response.read(MAX_BYTES + 1)
    validate(data)
    return data


def prepare(directory, today):
    if directory.exists():
        raise ValueError("Candidate directory must not already exist")
    data = download()
    meta = metadata(data, today)
    directory.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=directory.parent) as temp:
        staging = Path(temp) / "candidate"
        staging.mkdir()
        (staging / DATA_FILE).write_bytes(data)
        (staging / META_FILE).write_text(json.dumps(meta, indent=2) + "\n", encoding="utf-8")
        check(staging, today)
        staging.rename(directory)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    verify = sub.add_parser("check")
    verify.add_argument("--directory", type=Path, default=DEFAULT_DIRECTORY)
    candidate = sub.add_parser("prepare")
    candidate.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    today = dt.datetime.now(dt.timezone.utc).date()
    if args.command == "check":
        check(args.directory, today)
        print("PSL snapshot integrity and freshness verified.")
    else:
        prepare(args.output, today)
        print(f"Review candidate at {args.output}; no tracked files changed.")


if __name__ == "__main__":
    main()
