#!/usr/bin/env bash
# Synthetic disposable CI only; no external listener or production secrets.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
work="$(mktemp -d)"
network="rystem-edge-$$"
edge="rystem-edge-$$"
upstream="rystem-upstream-$$"
cleanup() {
  docker rm -f "$edge" "$upstream" >/dev/null 2>&1 || true
  docker network rm "$network" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT
for target in edge upstream; do
  host=mail.example.test
  if [ "$target" = upstream ]; then host=application.internal; fi
  openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=$host" \
    -addext "subjectAltName=DNS:$host" -addext 'basicConstraints=critical,CA:TRUE' \
    -keyout "$work/$target.key" -out "$work/$target.crt" >/dev/null 2>&1
  chmod 644 "$work/$target.key"
done
cp "$work/upstream.crt" "$work/upstream-ca.crt"
# The private parent on the host remains 0700. Bind individual synthetic files.
docker network create --internal --subnet 172.30.236.0/24 "$network" >/dev/null
docker run -d --name "$upstream" --network "$network" --network-alias application \
  --mount "type=bind,src=$work/upstream.crt,dst=/tls/upstream.crt,readonly" \
  --mount "type=bind,src=$work/upstream.key,dst=/tls/upstream.key,readonly" \
  --mount "type=bind,src=$root/tools/containers/edge-upstream.py,dst=/mock.py,readonly" \
  python:3.13-alpine python /mock.py >/dev/null
start_edge() {
  docker run -d --name "$edge" --network "$network" --ip 172.30.236.10 \
    --user 101:101 --read-only --cap-drop ALL --security-opt no-new-privileges \
    --tmpfs /tmp:rw,noexec,nosuid,nodev,size=32m \
    --mount "type=bind,src=$root/deploy/nginx/nginx.conf,dst=/etc/nginx/nginx.conf,readonly" \
    --mount "type=bind,src=$root/deploy/nginx/email-proxy.conf,dst=/etc/nginx/email-proxy.conf,readonly" \
    --mount "type=bind,src=$root/deploy/nginx/upload-proxy.conf,dst=/etc/nginx/upload-proxy.conf,readonly" \
    --mount "type=bind,src=$work/edge.crt,dst=/tls/edge.crt,readonly" \
    --mount "type=bind,src=$work/edge.key,dst=/tls/edge.key,readonly" \
    --mount "type=bind,src=$work/upstream-ca.crt,dst=/tls/upstream-ca.crt,readonly" \
    --entrypoint nginx nginx:stable-alpine -g 'daemon off;' >/dev/null
}
start_edge
url=https://mail.example.test:8443
request() {
  curl --noproxy '*' --silent --show-error --max-time 5 --cacert "$work/edge.crt" \
    --resolve mail.example.test:8443:172.30.236.10 "$@"
}
# A proxied route: the edge and the synthetic backend are both listening. The pause lets the allowance refill.
ready() {
  for i in $(seq 1 60); do
    if [ "$(request -o /dev/null -w '%{http_code}' "$url/api/email/openapi.json" 2>/dev/null)" = 200 ]; then break; fi
    sleep .5
  done
  sleep 1
}
ready
# HSTS and nosniff exactly once, whatever the upstream sends.
check_headers() {
  python3 - "$1" "$2" <<'PY'
import sys
expected = {"strict-transport-security": "max-age=31536000", "x-content-type-options": "nosniff",
            "cache-control": "no-store"}
lines = open(sys.argv[1]).read().splitlines()
starts = [i for i, line in enumerate(lines) if line.startswith("HTTP/")]
headers = [line.split(":", 1) for line in lines[starts[-1] + 1:] if ":" in line]
wrong = []
for name, value in expected.items():
    found = [v.strip() for k, v in headers if k.strip().lower() == name]
    if found != [value]:
        wrong.append(f"{name}={found}")
if wrong:
    sys.exit(f"Email edge headers wrong on {sys.argv[2]}: " + "; ".join(wrong))
PY
}
require_headers() {
  local expected="$1"; shift
  local status
  status="$(request -D "$work/security" -o /dev/null -w '%{http_code}' "$@")"
  if [ "$status" != "$expected" ]; then
    printf 'Email edge header probe: expected HTTP %s, observed %s for %s\n' "$expected" "$status" "${*: -1}" >&2
    return 1
  fi
  check_headers "$work/security" "$status ${*: -1}"
}
require_headers 404 "$url/api/admin/profile"
require_headers 405 "$url/api/email/messages"
require_headers 421 -H 'Host: wrong.test' "$url/api/email/messages"
require_headers 400 "$url/api/email/messages?unused=1"
require_headers 200 -d '{}' "$url/api/email/messages"
require_headers 200 "$url/api/email/messages/00000000-0000-0000-0000-000000000001"
require_headers 200 "$url/api/email/openapi.json"
test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/profile")" = 404
test "$(request -o /dev/null -w '%{http_code}' "$url/api/ready")" = 404
test "$(request -o /dev/null -w '%{http_code}' "$url/api/email/messages")" = 405
test "$(request -o /dev/null -w '%{http_code}' -H 'Host: wrong.test' "$url/api/email/messages")" = 421
for path in '/api/email/%6dessages' '/api/email//messages' '/api/email/messages?unused=1' '/api/email/messages/../admin'; do
  test "$(request --path-as-is -o /dev/null -w '%{http_code}' "$url$path")" = 400
done
request -D "$work/denied-headers" -o /dev/null "$url/api/admin/profile"
grep -qi '^Cache-Control: no-store' "$work/denied-headers"
request -D "$work/headers" -o "$work/result.json" -X POST -H 'Authorization: Bearer synthetic' \
  -H 'Idempotency-Key: synthetic' -H 'X-Forwarded-For: 203.0.113.99' \
  -H 'Forwarded: for=203.0.113.99' -H 'X-Forwarded-Proto: http' -H 'Cookie: synthetic=ignored' \
  -d '{}' "$url/api/email/messages"
python3 - "$work/result.json" <<'PY'
import ipaddress, json, sys
x=json.load(open(sys.argv[1]))
assert x["path"] == "/api/email/messages" and x["method"] == "POST"
assert ipaddress.ip_address(x["peer"]) != ipaddress.ip_address("203.0.113.99")
assert x["host"] == "mail.example.test"
assert x["forwarded"] is None and x["proto"] is None and x["cookie"] is None
assert x["authorization"] == "Bearer synthetic" and x["idempotency"] == "synthetic"
PY
! grep -qi '^Set-Cookie:' "$work/headers"
test "$(request -o /dev/null -w '%{http_code}' "$url/api/email/messages/00000000-0000-0000-0000-000000000001")" = 200
# The public API description is the only other admitted path, and only for GET.
request -o "$work/description.json" "$url/api/email/openapi.json"
python3 - "$work/description.json" <<'PY'
import json, sys
x=json.load(open(sys.argv[1]))
assert x["path"] == "/api/email/openapi.json" and x["method"] == "GET" and x["cookie"] is None
PY
test "$(request -o /dev/null -w '%{http_code}' -X POST "$url/api/email/openapi.json")" = 405
# Event polling is the one path with parameters: a sequence and a page size.
events="$url/api/email/messages/00000000-0000-0000-0000-000000000001/events"
require_headers 200 "$events"
require_headers 200 "$events?after=12&limit=100"
require_headers 405 -X POST "$events"
for query in 'unused=1' 'after=1&unused=1' 'after=x' 'limit=1;x' 'after=%31'; do
  require_headers 400 "$events?$query"
done
test "$(request -o /dev/null -w '%{http_code}' "$events/")" = 404
# Hosted unsubscribe links: the confirmation page and the one-click POST, nothing else.
unsubscribe="$url/api/email/unsubscribe/$(printf 'A%.0s' $(seq 1 43))"
require_headers 200 "$unsubscribe"
require_headers 200 -d 'List-Unsubscribe=One-Click' "$unsubscribe"
require_headers 405 -X DELETE "$unsubscribe"
require_headers 400 "$unsubscribe?unused=1"
for path in '/api/email/unsubscribe' '/api/email/unsubscribe/' '/api/email/unsubscribe/a/b' '/api/email/unsubscribe/a.b'; do
  test "$(request -o /dev/null -w '%{http_code}' "$url$path")" = 404
done
# The hub's webhook: one path, POST only, its own larger body and its own limits.
webhook="$url/api/marketplace/webhook"
require_headers 200 -d '{}' "$webhook"
require_headers 405 "$webhook"
require_headers 400 -d '{}' "$webhook?unused=1"
for path in '/api/marketplace' '/api/marketplace/webhook/' '/api/marketplace/webhook/a'; do
  test "$(request -o /dev/null -w '%{http_code}' -d '{}' "$url$path")" = 404
done
head -c 204800 /dev/zero > "$work/large"
require_headers 200 --data-binary @"$work/large" "$webhook"
head -c 262145 /dev/zero > "$work/too-large"
require_headers 413 --data-binary @"$work/too-large" "$webhook"
request -o "$work/webhook.json" -X POST -H 'X-API-Key: synthetic-key' -H 'X-Agic-Signature: t=1,v1=synthetic' \
  -H 'X-Agic-Event-Id: synthetic-event' -H 'Cookie: synthetic=ignored' -H 'X-Forwarded-For: 203.0.113.99' \
  --data-binary '{"synthetic":true}' "$webhook"
python3 - "$work/webhook.json" <<'PY'
import json, sys
x=json.load(open(sys.argv[1]))
assert x["path"] == "/api/marketplace/webhook" and x["method"] == "POST" and x["length"] == 18
assert x["apiKey"] == "synthetic-key" and x["signature"] == "t=1,v1=synthetic" and x["eventId"] == "synthetic-event"
assert x["cookie"] is None and x["peer"] != "203.0.113.99"
PY
# A hub sends bursts of events from one address: faster than sending is allowed, and leaving sending alone.
sleep 3
for i in $(seq 1 30); do
  request -o /dev/null -w '%{http_code}' -d '{}' "$webhook" > "$work/event-$i"
done
python3 - "$work" <<'PY'
from pathlib import Path
import sys
results = [p.read_text() for p in Path(sys.argv[1]).glob("event-[0-9]*")]
assert results == ["200"] * 30, sorted(results)
PY
require_headers 200 "$url/api/email/messages/00000000-0000-0000-0000-000000000001"
head -c 65537 /dev/zero > "$work/oversize"
require_headers 413 --data-binary @"$work/oversize" "$url/api/email/messages"
# Uploads: one file per request, up to 50 MiB, passed through without a copy. The edge's /tmp is smaller
# than the largest file, so a buffered body could not be answered with 200.
uploads="$url/api/email/uploads"
upload_id=00000000-0000-0000-0000-000000000002
upload() {
  curl --noproxy '*' --silent --show-error --max-time 60 --cacert "$work/edge.crt" \
    --resolve mail.example.test:8443:172.30.236.10 -H 'Content-Type: application/pdf' "$@"
}
sleep 3
head -c 52428800 /dev/zero > "$work/file"
test "$(upload -o "$work/upload.json" -w '%{http_code}' -H 'Authorization: Bearer synthetic' \
  -H 'Idempotency-Key: synthetic' -H 'Rystem-Sender-Id: synthetic-sender' -H 'Rystem-From: a@example.test' \
  -H 'Rystem-File-Name: caf%C3%A9.pdf' -H 'Rystem-Content-SHA256: synthetic-digest' \
  -H 'X-Forwarded-For: 203.0.113.99' -H 'Cookie: synthetic=ignored' --data-binary @"$work/file" "$uploads")" = 200
python3 - "$work/upload.json" <<'PY'
import json, sys
x=json.load(open(sys.argv[1]))
assert x["path"] == "/api/email/uploads" and x["method"] == "POST" and x["length"] == 52428800
assert x["host"] == "mail.example.test" and x["cookie"] is None and x["forwarded"] is None
assert x["peer"] != "203.0.113.99" and x["authorization"] == "Bearer synthetic"
assert x["idempotency"] == "synthetic" and x["senderId"] == "synthetic-sender"
assert x["from"] == "a@example.test" and x["fileName"] == "caf%C3%A9.pdf" and x["digest"] == "synthetic-digest"
PY
head -c 1 /dev/zero >> "$work/file"
test "$(upload -o /dev/null -w '%{http_code}' --data-binary @"$work/file" "$uploads")" = 413
rm "$work/file"
require_headers 405 "$uploads"
require_headers 400 -d 'x' "$uploads?unused=1"
require_headers 200 "$uploads/$upload_id"
require_headers 200 -X DELETE "$uploads/$upload_id"
require_headers 405 -X PUT "$uploads/$upload_id"
for path in '/api/email/uploads/' '/api/email/uploads/a' "/api/email/uploads/$upload_id/a"; do
  test "$(request -o /dev/null -w '%{http_code}' -X POST -d x "$url$path")" = 404
done
# Every refusal of an upload says once when to try again, whether the edge or the application refused.
# status, the Retry-After expected ("-" for none), headers of the answer
retry_after() {
  python3 - "$@" <<'PY'
import sys
status, expected, path = sys.argv[1:]
lines = open(path).read().splitlines()
start = [i for i, line in enumerate(lines) if line.startswith("HTTP/")][-1]
found = [v.strip() for k, v in (line.split(":", 1) for line in lines[start + 1:] if ":" in line)
         if k.strip().lower() == "retry-after"]
if lines[start].split()[1] != status or found != ([] if expected == "-" else [expected]):
    sys.exit(f"Upload refusal: expected {status} with Retry-After {expected}, got {lines[start]} with {found}")
PY
}
for refusal in 429 503; do
  upload -D "$work/refused" -o /dev/null -H "X-Mock-Status: $refusal" -d x "$uploads"
  retry_after "$refusal" 5 "$work/refused"
  upload -D "$work/refused" -o /dev/null -H "X-Mock-Status: $refusal" -H 'X-Mock-Retry-After: 60' -d x "$uploads"
  retry_after "$refusal" 60 "$work/refused"
done
upload -D "$work/refused" -o /dev/null -d x "$uploads"
retry_after 200 - "$work/refused"
# Faster than the upload allowance of one address, one after the other: the edge refuses.
for i in $(seq 1 40); do
  upload -D "$work/rate-$i" -o /dev/null -w '%{http_code}' -d x "$uploads" > "$work/rated-$i"
done
refused=0
for i in $(seq 1 40); do
  if [ "$(cat "$work/rated-$i")" = 429 ]; then retry_after 429 5 "$work/rate-$i"; refused=$((refused + 1)); fi
done
test "$refused" -gt 0
# Files take minutes to send: they have their own allowance, so they cannot starve sending and status.
sleep 3
head -c 2097152 /dev/zero > "$work/slow"
for i in 1 2 3 4; do
  upload -o /dev/null -w '%{http_code}' --limit-rate 512k --data-binary @"$work/slow" "$uploads" > "$work/slow-$i" &
done
sleep 1.5
# More uploads at once than one address may have.
upload -D "$work/refused" -o /dev/null -d x "$uploads"
retry_after 429 5 "$work/refused"
test "$(request -o /dev/null -w '%{http_code}' "$url/api/email/messages/00000000-0000-0000-0000-000000000001")" = 200
wait
for i in 1 2 3 4; do test "$(cat "$work/slow-$i")" = 200; done
sleep 3
# Fixed synthetic burst from the same runner. At least one request must be
# rejected by edge admission; never use real API credentials.
for i in $(seq 1 24); do
  (request -D "$work/burst-headers-$i" -o /dev/null -w '%{http_code}' "$url/api/email/messages/00000000-0000-0000-0000-000000000001" > "$work/burst-$i") &
done
wait
python3 - "$work" <<'PY'
from pathlib import Path
import sys
results = [p.read_text() for p in Path(sys.argv[1]).glob("burst-[0-9]*")]
assert len(results) == 24 and set(results) <= {"200", "429"} and "429" in results
PY
for i in $(seq 1 24); do
  if [ "$(cat "$work/burst-$i")" = 429 ]; then check_headers "$work/burst-headers-$i" "429 burst"; break; fi
done
# Mail providers post for many recipients from few addresses: the send limits do not apply to unsubscribing,
# and its own limits leave sending alone.
# One after the other, faster than the send limits allow.
for i in $(seq 1 30); do
  request -o /dev/null -w '%{http_code}' -d 'List-Unsubscribe=One-Click' "$unsubscribe" > "$work/clicks-$i"
done
python3 - "$work" <<'PY'
from pathlib import Path
import sys
results = [p.read_text() for p in Path(sys.argv[1]).glob("clicks-[0-9]*")]
assert results == ["200"] * 30, sorted(results)
PY
sleep 3
for i in $(seq 1 150); do
  (request -o /dev/null -w '%{http_code}' "$unsubscribe" > "$work/flood-$i") &
done
wait
python3 - "$work" <<'PY'
from pathlib import Path
import sys
results = [p.read_text() for p in Path(sys.argv[1]).glob("flood-[0-9]*")]
assert len(results) == 150 and "429" in results, sorted(set(results))
PY
require_headers 200 "$url/api/email/messages/00000000-0000-0000-0000-000000000001"
docker rm -f "$edge" >/dev/null
# Present a different CA. Backend verification must fail, never silently downgrade.
cp "$work/edge.crt" "$work/upstream-ca.crt"
start_edge
ready
require_headers 502 -d '{}' "$url/api/email/messages"
echo "Isolated HTTPS edge acceptance passed."
