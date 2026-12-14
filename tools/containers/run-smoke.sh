#!/usr/bin/env bash
# Isolated synthetic packaging acceptance, not deployment or SMTP acceptance.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
suffix="$$"
app="rystem-app-smoke:$suffix"
collector="rystem-collector-smoke:$suffix"
container="rystem-app-smoke-$suffix"
work="$(mktemp -d)"
cleanup() {
  docker rm -f "$container" >/dev/null 2>&1 || true
  docker image rm "$app" "$collector" >/dev/null 2>&1 || true
  # The private test directories are owned by the image's non-root UID.
  sudo rm -rf -- "$work"
}
trap cleanup EXIT
docker build --file deploy/Dockerfile --target application --tag "$app" .
docker build --file deploy/Dockerfile --target collector --tag "$collector" .
common=(--read-only --cap-drop ALL --security-opt no-new-privileges --tmpfs /tmp:rw,noexec,nosuid,nodev,size=32m)
uid="$(docker run --rm --network none "${common[@]}" --entrypoint id "$collector" -u)"
app_uid="$(docker run --rm --network none "${common[@]}" --entrypoint id "$app" -u)"
test "$uid" = "$app_uid"
[[ "$uid" =~ ^[1-9][0-9]*$ ]]
gid="$(docker run --rm --network none "${common[@]}" --entrypoint id "$collector" -g)"
[[ "$gid" =~ ^[0-9]+$ ]]
mkdir "$work/spool" "$work/ledger"
chmod 0700 "$work/spool" "$work/ledger"
sudo chown "$uid:$gid" "$work/spool" "$work/ledger"
# No database or credentials are provisioned; liveness only.
docker run -d --name "$container" "${common[@]}" -p 127.0.0.1::8080 \
  -e Administration__Enabled=false -e ASPNETCORE_URLS=http://0.0.0.0:8080 "$app" >/dev/null
address="$(docker port "$container" 8080/tcp)"
[[ "$address" =~ ^127\.0\.0\.1:[0-9]+$ ]]
ready=false
for attempt in $(seq 1 50); do
  if curl --silent --fail --max-time 2 "http://$address/api/health" >/dev/null; then
    ready=true
    break
  fi
  sleep 0.2
done
test "$ready" = true
# Disabled public API must not be registered.
test "$(curl --silent --output /dev/null --write-out '%{http_code}' --max-time 2 \
  "http://$address/api/email/messages/00000000-0000-0000-0000-000000000001")" = 404
docker run --rm --network none "${common[@]}" \
  --mount "type=bind,src=$work/spool,dst=/spool" "$collector" inspect-spool /spool |
  python3 -c 'import json,sys; x=json.load(sys.stdin); assert x["outstandingPackets"] == x["appliedReceipts"] == x["retiredReceipts"] == 0; assert not x["hasUncertainState"]'
docker run --rm --network none "${common[@]}" \
  --mount "type=bind,src=$work/ledger,dst=/ledger" \
  --entrypoint /app/ledger-admin/PostfixLedgerAdmin "$collector" inspect /ledger feedback@lab.test |
  python3 -c 'import json,sys; x=json.load(sys.stdin); assert x["originalBindings"] == x["outcomeSnapshots"] == x["retiredGenerations"] == 0'
echo "Isolated non-root application and collector image smoke passed."
