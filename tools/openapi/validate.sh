#!/usr/bin/env bash
# Validate the published public API description with an independent, pinned validator.
# Needs python3 with venv and access to PyPI.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
python3 -m venv "$work/venv"
"$work/venv/bin/pip" install --quiet --disable-pip-version-check --no-deps -r "$root/tools/openapi/requirements.txt"
"$work/venv/bin/pip" check --disable-pip-version-check >/dev/null
"$work/venv/bin/openapi-spec-validator" --schema 3.1 "$root/src/backend/Applications/Email/openapi/email-v1.json"
