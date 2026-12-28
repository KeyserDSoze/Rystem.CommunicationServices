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
status=0
RYSTEM_E2E_STATE="$state" npx playwright test --config playwright.e2e.config.ts "$@" || status=$?
if [ "$status" != 0 ]; then
  # What the page showed and what the services said, before the stack is removed. All of it is synthetic; what has
  # the shape of a credential of the platform is masked all the same.
  mask() { sed -E 's/(whsec_|rymi_|rym_)[A-Za-z0-9+/=]+/\1(hidden)/g'; }
  find "$state/results" -name error-context.md -exec head -n 200 {} + 2>/dev/null | mask >&2 || true
  docker compose -p "$project" logs --no-color --tail 40 application admin-portal webhooks delivery 2>&1 | mask >&2 || true
fi
exit "$status"
