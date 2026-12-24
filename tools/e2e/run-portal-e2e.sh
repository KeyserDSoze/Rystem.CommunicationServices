#!/usr/bin/env bash
# The portal against the real backend: start a disposable stack, run the browser tests, remove it.
# Arguments are passed to Playwright. Needs Docker, .NET-capable image builds, Node 22 and Chromium
# (npx playwright install chromium in src/frontend).
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
project="rystem-e2e-$$"
base="${RUNNER_TEMP:-${XDG_STATE_HOME:-$HOME/.local/state}/rystem-e2e}"
mkdir -p "$base"
state="$(mktemp -d "$base/$project.XXXXXX")"
stack=(python3 "$root/tools/e2e/stack.py")
cleanup() {
  "${stack[@]}" down --project "$project" --state "$state" >/dev/null || echo "Remove the stack with: ${stack[*]} down --project $project --state $state" >&2
}
trap cleanup EXIT
# The temporary password goes to a private file of the run, not to the log.
"${stack[@]}" up --project "$project" --state "$state" --password-file "$state/password" \
  | sed -E '/Temporary administrator password/,$d; s/(password) [A-Za-z0-9_-]{32}$/\1 (hidden)/'
cd "$root/src/frontend"
RYSTEM_E2E_STATE="$state" npx playwright test --config playwright.e2e.config.ts "$@"
