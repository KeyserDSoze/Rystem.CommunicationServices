#!/usr/bin/env bash
# Synthetic disposable CI only; no external listener or production secrets.
set -Eeuo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
work="$(mktemp -d)"
# Most expectations are bare tests: a failed one must still say which, and what was observed.
exec 9>"$work/trace"
BASH_XTRACEFD=9
set -x
failed() {
  set +x
  printf 'Admin edge acceptance failed. Last steps:\n' >&2
  tail -n 20 "$work/trace" | cut -c1-300 >&2
  docker logs --tail 5 "$edge" >&2 || true
}
trap failed ERR
network="rystem-admin-edge-$$"
edge="rystem-admin-edge-$$"
upstream="rystem-admin-upstream-$$"
cleanup() {
  docker rm -f "$edge" "$upstream" >/dev/null 2>&1 || true
  docker network rm "$network" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT
for target in edge upstream; do
  host=admin.example.test
  if [ "$target" = upstream ]; then host=application.internal; fi
  openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=$host" \
    -addext "subjectAltName=DNS:$host" -addext 'basicConstraints=critical,CA:TRUE' \
    -keyout "$work/$target.key" -out "$work/$target.crt" >/dev/null 2>&1
  chmod 644 "$work/$target.key"
done
cp "$work/upstream.crt" "$work/upstream-ca.crt"
# The private parent on the host remains 0700. Bind individual synthetic files.
docker network create --internal --subnet 172.30.237.0/24 "$network" >/dev/null
docker run -d --name "$upstream" --network "$network" --network-alias application \
  --mount "type=bind,src=$work/upstream.crt,dst=/tls/upstream.crt,readonly" \
  --mount "type=bind,src=$work/upstream.key,dst=/tls/upstream.key,readonly" \
  --mount "type=bind,src=$root/tools/containers/edge-upstream.py,dst=/mock.py,readonly" \
  python:3.13-alpine python /mock.py >/dev/null
mkdir -p "$work/portal/pwa"
printf 'synthetic portal' > "$work/portal/index.html"
printf '{"display":"standalone"}' > "$work/portal/pwa/manifest.webmanifest"
printf '// synthetic worker' > "$work/portal/sw.js"
mkdir -p "$work/portal/_expo/static/js"
printf '// synthetic bundle' > "$work/portal/_expo/static/js/app.js"
chmod 755 "$work/portal" "$work/portal/pwa" "$work/portal/_expo" "$work/portal/_expo/static" "$work/portal/_expo/static/js"
start_edge() {
  docker run -d --name "$edge" --network "$network" --ip 172.30.237.10 \
    --user 101:101 --read-only --cap-drop ALL --security-opt no-new-privileges \
    --tmpfs /tmp:rw,noexec,nosuid,nodev,size=32m \
    --mount "type=bind,src=$root/deploy/nginx/admin-nginx.conf,dst=/etc/nginx/nginx.conf,readonly" \
    --mount "type=bind,src=$root/deploy/nginx/admin-proxy.conf,dst=/etc/nginx/admin-proxy.conf,readonly" \
    --mount "type=bind,src=$work/portal,dst=/portal,readonly" \
    --mount "type=bind,src=$work/edge.crt,dst=/tls/edge.crt,readonly" \
    --mount "type=bind,src=$work/edge.key,dst=/tls/edge.key,readonly" \
    --mount "type=bind,src=$work/upstream-ca.crt,dst=/tls/upstream-ca.crt,readonly" \
    --entrypoint nginx nginx:stable-alpine -g 'daemon off;' >/dev/null
}
start_edge
url=https://admin.example.test:8443
pace=0
request() {
  sleep "$pace"
  curl --noproxy '*' --silent --show-error --max-time 5 --cacert "$work/edge.crt" \
    --resolve admin.example.test:8443:172.30.237.10 "$@"
}
# A TLS connection to NGINX alone is not upstream readiness. Wait for
# the synthetic backend to respond successfully, not an arbitrary 502.
wait_status() {
  local path="$1" expected="$2" code=""
  for i in $(seq 1 40); do
    code="$(request -o /dev/null -w '%{http_code}' "$url$path" 2>/dev/null)" || code=""
    if [ "$code" = "$expected" ]; then return 0; fi
    sleep .5
  done
  printf 'Admin edge readiness failed: expected HTTP %s, observed %s\n' "$expected" "${code:-transport-error}" >&2
  return 1
}
wait_status /api/admin/profile 200
test "$(request "$url/")" = 'synthetic portal'
# Normal use is never limited: two administrators behind one address moving quickly through the
# portal, with the parallel connections of their browsers. CSRF tokens make every change two requests.
for i in $(seq 1 60); do
  (request -o /dev/null -w '%{http_code}' "$url/api/admin/email/readiness" > "$work/journey-$i") &
  if [ $((i % 12)) = 0 ]; then wait; fi
done
python3 - "$work" <<'PY'
from collections import Counter
from pathlib import Path
import sys
codes = Counter(p.read_text() for p in Path(sys.argv[1]).glob("journey-*"))
if codes != {"200": 60}:
    sys.exit(f"Normal portal use was limited by the edge: {dict(codes)}")
PY
# Let the request budget of the journey drain before the other probes.
sleep 4
# Those probes are about routes, not about the budget, and go one at a time: a quick machine would send them faster
# than the 20 a second a client may, and be refused. So they keep below it.
pace=0.05
# Every protective header exactly once, whatever the upstream sends.
require_headers() {
  local expected="$1"; shift
  local status
  status="$(request -D "$work/security" -o /dev/null -w '%{http_code}' "$@")"
  if [ "$status" != "$expected" ]; then
    printf 'Admin edge header probe: expected HTTP %s, observed %s for %s\n' "$expected" "$status" "${*: -1}" >&2
    return 1
  fi
  python3 - "$work/security" "$status ${*: -1}" <<'PY'
import sys
expected = {
    "strict-transport-security": "max-age=31536000",
    "content-security-policy": "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
        "img-src 'self' data:; font-src 'self'; connect-src 'self'; manifest-src 'self'; worker-src 'self'; "
        "base-uri 'none'; form-action 'none'; frame-ancestors 'none'; object-src 'none'",
    "permissions-policy": "camera=(), microphone=(), geolocation=(), payment=(), usb=()",
    "cross-origin-opener-policy": "same-origin",
    "cross-origin-resource-policy": "same-origin",
    "cache-control": "no-store",
    "x-content-type-options": "nosniff",
    "x-frame-options": "DENY",
    "referrer-policy": "no-referrer",
}
lines = open(sys.argv[1]).read().splitlines()
starts = [i for i, line in enumerate(lines) if line.startswith("HTTP/")]
headers = [line.split(":", 1) for line in lines[starts[-1] + 1:] if ":" in line]
wrong = []
for name, value in expected.items():
    found = [v.strip() for k, v in headers if k.strip().lower() == name]
    if found != [value]:
        wrong.append(f"{name}={found}")
if wrong:
    sys.exit(f"Admin edge headers wrong on {sys.argv[2]}: " + "; ".join(wrong))
PY
}
# Documents and assets.
require_headers 200 "$url/"
require_headers 200 "$url/index.html"
require_headers 200 "$url/sw.js"
require_headers 200 "$url/pwa/manifest.webmanifest"
require_headers 200 "$url/_expo/static/js/app.js"
# API answers and edge errors.
require_headers 200 "$url/api/admin/profile"
require_headers 404 "$url/api/admin/unknown"
require_headers 404 "$url/assets/missing.png"
require_headers 404 "$url/other"
require_headers 405 -X POST "$url/index.html"
require_headers 400 "$url/?synthetic=1"
require_headers 400 --path-as-is "$url/api/admin//auth/me"
require_headers 421 -H 'Host: wrong.test' "$url/"
head -c 65537 /dev/zero > "$work/oversize"
require_headers 413 --data-binary @"$work/oversize" "$url/api/admin/auth/login"
request -D "$work/headers" -o /dev/null "$url/pwa/manifest.webmanifest"
grep -qi '^Content-Type: application/manifest+json' "$work/headers"
grep -qi '^Cache-Control: no-store' "$work/headers"
for path in /api/email/messages /api/ready /api/health /api/admin/unknown /other; do
  test "$(request -o /dev/null -w '%{http_code}' "$url$path")" = 404
done
for path in '/api/admin/auth/%6de' '/api/admin//auth/me' '/api/admin/auth/me?secret=synthetic' '/api/admin/organizations?limit=101' '/api/admin/organizations?limit=50&limit=50'; do
  test "$(request --path-as-is -o /dev/null -w '%{http_code}' "$url$path")" = 400
done
test "$(request -o /dev/null -w '%{http_code}' -X POST "$url/api/admin/auth/me")" = 404
test "$(request -o /dev/null -w '%{http_code}' -H 'Host: wrong.test' "$url/")" = 421
login_code="$(request -D "$work/headers" -o "$work/result.json" -w '%{http_code}' -X POST -H 'Cookie: synthetic=present' \
  -H 'X-CSRF-TOKEN: synthetic-csrf' -H 'Authorization: Bearer synthetic' \
  -H 'X-Forwarded-For: 203.0.113.99' -H 'Forwarded: for=203.0.113.99' \
  -H 'X-Forwarded-Proto: http' -d '{}' "$url/api/admin/auth/login")"
if [ "$login_code" != 200 ]; then
  printf 'Synthetic admin login forwarding failed: HTTP %s\n' "$login_code" >&2
  exit 1
fi
python3 - "$work/result.json" <<'PY'
import json, sys
x=json.load(open(sys.argv[1]))
assert x["path"] == "/api/admin/auth/login" and x["method"] == "POST"
assert x["host"] == "admin.example.test"
# The edge overwrites the forwarding header with its own peer (the host side of the isolated network).
assert x["peer"] == "172.30.237.1", "forwarded client address"
assert x["forwarded"] is None and x["proto"] is None
assert x["cookie"] == "synthetic=present" and x["csrf"] == "synthetic-csrf"
assert x["authorization"] is None
PY
grep -qi '^Set-Cookie: synthetic=ignored' "$work/headers"
grep -qi '^Cache-Control: no-store' "$work/headers"
test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/organizations?limit=50&after=00000000-0000-0000-0000-000000000001")" = 200
# Exact admin route parity: release is an authenticated backend operation;
# synthetic upstream confirms forwarding only, not authorization.
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$url/api/admin/email/domains/00000000-0000-0000-0000-000000000001/release")" = 200
test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/email/domains/00000000-0000-0000-0000-000000000001/release")" = 404
test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/organizations/current/AUDIT")" = 404
# DNS records are read with GET; checking them and saving their settings are POST only.
records="$url/api/admin/email/domains/00000000-0000-0000-0000-000000000001/dns"
test "$(request -o /dev/null -w '%{http_code}' "$records")" = 200
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$records")" = 404
for action in verify settings; do
  test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$records/$action")" = 200
  test "$(request -o /dev/null -w '%{http_code}' "$records/$action")" = 404
done
for path in /user /api/user/session /api/user/oidc/callback /autodiscover/autodiscover.xml /mail/config-v1.1.xml; do
  test "$(request -o /dev/null -w '%{http_code}' "$url$path")" = 404
done
reset="$url/api/admin/organizations/current/administrators/00000000-0000-0000-0000-000000000001/reset"
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$reset")" = 200
test "$(request -o /dev/null -w '%{http_code}' "$reset")" = 404
# Second factor: the status is read only, the three changes are POST only.
test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/auth/mfa")" = 200
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$url/api/admin/auth/mfa")" = 404
for action in enrollment confirm recovery-codes; do
  test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$url/api/admin/auth/mfa/$action")" = 200
  test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/auth/mfa/$action")" = 404
done
# Azure Marketplace (013). The portal document takes one fixed word from the Microsoft sign-in, and nothing else.
for outcome in signed-in code choose unknown failed; do
  require_headers 200 "$url/?entra=$outcome"
done
for query in 'entra=other' 'entra=failed&x=1' 'x=1&entra=failed' 'entra=' 'entra=fail%65d'; do
  require_headers 400 "$url/?$query"
done
# Where Microsoft sends the browser back: a long code is normal.
callback="$url/api/admin/auth/entra/callback"
long="$(head -c 3000 /dev/zero | tr '\0' a)"
request -o "$work/callback.json" "$callback?code=0.AXoA-$long&state=synthetic_state&session_state=00000000-0000-0000-0000-000000000001"
python3 - "$work/callback.json" <<'PY'
import json, sys
x=json.load(open(sys.argv[1]))
assert x["path"].startswith("/api/admin/auth/entra/callback?code=0.AXoA-") and x["method"] == "GET"
PY
test "$(request -o /dev/null -w '%{http_code}' "$callback?error=access_denied&error_description=The+user%3a+declined.&state=x")" = 200
test "$(request -o /dev/null -w '%{http_code}' "$callback?code=$long$long")" = 400
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$callback")" = 404
for path in entra entra/pending; do
  test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/auth/$path")" = 200
  test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$url/api/admin/auth/$path")" = 404
  test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/auth/$path?synthetic=1")" = 400
done
for action in start select second-factor; do
  test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$url/api/admin/auth/entra/$action")" = 200
  test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/auth/entra/$action")" = 404
done
colleague="$url/api/admin/organizations/current/administrators/entra"
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$colleague")" = 200
test "$(request -o /dev/null -w '%{http_code}' "$colleague")" = 404
for view in subscription subscriptions; do
  test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/marketplace/$view")" = 200
  test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$url/api/admin/marketplace/$view")" = 404
done
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$url/api/marketplace/webhook")" = 404
test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/email/readiness")" = 200
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$url/api/admin/email/readiness")" = 404
test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/email/readiness?tenant=synthetic")" = 400
# Messages: only the list filters are admitted, in one order, and never an address; the test send is POST only.
messages="$url/api/admin/email/messages"
id=00000000-0000-0000-0000-000000000001
for query in '' '?limit=25' "?limit=25&after=$id&state=sending&sender=$id&from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z" \
  '?limit=25&state=accepted_by_transport'; do
  test "$(request -o /dev/null -w '%{http_code}' "$messages$query")" = 200
done
for query in 'state=failed' 'limit=101' 'limit=25&recipient=owner@example.org' 'limit=25&state=delivered' 'limit=25&from=2026-01-01' \
  "limit=25&sender=$id&state=failed" 'limit=25&limit=25'; do
  test "$(request -o /dev/null -w '%{http_code}' "$messages?$query")" = 400
done
test "$(request -o /dev/null -w '%{http_code}' "$messages/$id")" = 200
test "$(request -o /dev/null -w '%{http_code}' "$messages/$id?limit=1")" = 400
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$messages/test")" = 200
test "$(request -o /dev/null -w '%{http_code}' "$messages/test")" = 404
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$messages")" = 404
# Webhooks (003): the endpoints, their actions and a page of deliveries; nothing else.
hooks="$url/api/admin/email/webhooks"
test "$(request -o /dev/null -w '%{http_code}' "$hooks")" = 200
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$hooks")" = 200
for action in '' /enabled /delete /test /rotate-secret /replay "/deliveries/$id/redeliver"; do
  test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$hooks/$id$action")" = 200
done
for query in '' '?limit=50' "?limit=50&state=failed&before=$id"; do
  test "$(request -o /dev/null -w '%{http_code}' "$hooks/$id/deliveries$query")" = 200
done
for query in 'limit=101' 'state=failed' 'limit=50&url=https://example.test'; do
  test "$(request -o /dev/null -w '%{http_code}' "$hooks/$id/deliveries?$query")" = 400
done
test "$(request -o /dev/null -w '%{http_code}' "$hooks/$id")" = 404
# Direct delivery: platform settings, addresses, checks and pause; sender readiness of the organization.
platform="$url/api/admin/email/delivery"
test "$(request -o /dev/null -w '%{http_code}' "$platform/settings")" = 200
for path in "$platform/settings" "$platform/settings/enabled" "$platform/addresses" "$platform/preflight" \
  "$platform/organizations/$id/pause"; do
  test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$path")" = 200
done
for path in "$platform/settings/enabled" "$platform/addresses" "$platform/preflight" "$platform/organizations/$id/pause"; do
  test "$(request -o /dev/null -w '%{http_code}' "$path")" = 404
done
readiness="$url/api/admin/email/sender-readiness"
test "$(request -o /dev/null -w '%{http_code}' "$readiness")" = 200
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$readiness/$id/check")" = 200
test "$(request -o /dev/null -w '%{http_code}' "$readiness/$id/check")" = 404
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$readiness")" = 404
test "$(request -o /dev/null -w '%{http_code}' "$readiness?tenant=synthetic")" = 400
# Templates: reads, writes and versions are exact, and only saving and previewing a draft accept a larger body.
templates="$url/api/admin/email/templates"
for path in "$templates" "$templates?limit=25&after=$id" "$templates/$id" "$templates/$id/versions/12"; do
  test "$(request -o /dev/null -w '%{http_code}' "$path")" = 200
done
for path in "$templates" "$templates/$id/draft" "$templates/$id/draft/save" "$templates/$id/draft/delete" \
  "$templates/$id/draft/publish" "$templates/$id/versions/12/activate" "$templates/$id/versions/12/retire" \
  "$templates/$id/usage" "$templates/$id/archive" "$templates/$id/preview" "$templates/$id/test-send"; do
  test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$path")" = 200
done
for path in "$templates/$id/draft/save" "$templates/$id/draft/publish" "$templates/$id/versions/0" \
  "$templates/$id/preview" "$templates/$id/test-send"; do
  test "$(request -o /dev/null -w '%{http_code}' "$path")" = 404
done
test "$(request -o /dev/null -w '%{http_code}' "$templates/$id?limit=1")" = 400
head -c 262144 /dev/zero > "$work/draft"
head -c 262145 /dev/zero > "$work/draft-oversize"
test "$(request -o /dev/null -w '%{http_code}' --data-binary @"$work/draft" "$templates/$id/draft/save")" = 200
require_headers 413 --data-binary @"$work/draft-oversize" "$templates/$id/draft/save"
test "$(request -o /dev/null -w '%{http_code}' --data-binary @"$work/draft" "$templates/$id/preview")" = 200
require_headers 413 --data-binary @"$work/draft-oversize" "$templates/$id/preview"
require_headers 413 --data-binary @"$work/oversize" "$templates/$id/test-send"
require_headers 413 --data-binary @"$work/oversize" "$templates/$id/draft/publish"
require_headers 413 --data-binary @"$work/oversize" "$templates"
# Mailbox administration: exact reads and changes, nothing else.
mail="$url/api/admin/mail"
for path in "$mail/domains" "$mail/mailboxes" "$mail/mailboxes/$id" "$mail/aliases" "$mail/users" "$mail/settings" \
  "$mail/connection" "$mail/users/$id/app-passwords" "$mail/identity-providers" "$mail/users/$id/identities"; do
  test "$(request -o /dev/null -w '%{http_code}' "$path")" = 200
done
for path in "$mail/mailboxes" "$mail/mailboxes/$id" "$mail/mailboxes/$id/delete" "$mail/mailboxes/$id/access" \
  "$mail/aliases" "$mail/aliases/$id" "$mail/aliases/$id/delete" "$mail/users" "$mail/users/$id" "$mail/settings" \
  "$mail/domains/$id/enable" "$mail/domains/$id/check" "$mail/domains/$id/disable" "$mail/domains/$id/catch-all" \
  "$mail/users/$id/app-passwords" "$mail/app-passwords/$id/revoke" "$mail/users/$id/invitations" "$mail/users/$id/identities" \
  "$mail/identity-providers" "$mail/identity-providers/$id" "$mail/identity-providers/$id/check" \
  "$mail/identity-providers/$id/delete" "$mail/identities/$id/delete"; do
  test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$path")" = 200
done
for path in "$mail/mailboxes/$id/delete" "$mail/mailboxes/$id/messages" "$mail/domains/$id/enable"; do
  test "$(request -o /dev/null -w '%{http_code}' "$path")" = 404
done
test "$(request -o /dev/null -w '%{http_code}' -X POST -d '{}' "$mail/domains")" = 404
test "$(request -o /dev/null -w '%{http_code}' "$mail/mailboxes?tenant=synthetic")" = 400
# A fixed synthetic flood: it is still refused, and rejections carry the same headers and when to retry.
pace=0
for i in $(seq 1 300); do
  (request -D "$work/burst-$i" -o /dev/null "$url/api/admin/profile") &
done
wait
python3 - "$work" <<'PY'
from pathlib import Path
import sys
limited = [t for t in (p.read_text() for p in Path(sys.argv[1]).glob("burst-*")) if t.split(None, 2)[1] == "429"]
assert limited, "no rejected request in the burst"
for name in ("strict-transport-security", "content-security-policy", "cross-origin-resource-policy", "retry-after"):
    assert sum(line.lower().startswith(name + ":") for line in limited[0].splitlines()) == 1, name
PY
docker rm -f "$edge" >/dev/null
cp "$work/edge.crt" "$work/upstream-ca.crt"
start_edge
wait_status / 200
require_headers 502 "$url/api/admin/auth/me"
echo "Isolated private admin HTTPS edge acceptance passed."
