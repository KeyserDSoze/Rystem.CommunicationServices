#!/usr/bin/env bash
# Synthetic disposable CI only; no external listener or production secrets.
# The public edge of the mail settings page: its routes and nothing of the administration.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
work="$(mktemp -d)"
network="rystem-user-edge-$$"
edge="rystem-user-edge-$$"
upstream="rystem-user-upstream-$$"
cleanup() {
  docker rm -f "$edge" "$upstream" >/dev/null 2>&1 || true
  docker network rm "$network" >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT
for target in edge upstream; do
  host=user.example.test
  if [ "$target" = upstream ]; then host=application.internal; fi
  openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=$host" \
    -addext "subjectAltName=DNS:$host" -addext 'basicConstraints=critical,CA:TRUE' \
    -keyout "$work/$target.key" -out "$work/$target.crt" >/dev/null 2>&1
  chmod 644 "$work/$target.key"
done
cp "$work/upstream.crt" "$work/upstream-ca.crt"
docker network create --internal --subnet 172.30.238.0/24 "$network" >/dev/null
docker run -d --name "$upstream" --network "$network" --network-alias application \
  --mount "type=bind,src=$work/upstream.crt,dst=/tls/upstream.crt,readonly" \
  --mount "type=bind,src=$work/upstream.key,dst=/tls/upstream.key,readonly" \
  --mount "type=bind,src=$root/tools/containers/edge-upstream.py,dst=/mock.py,readonly" \
  python:3.13-alpine python /mock.py >/dev/null
mkdir -p "$work/portal/_expo/static/js"
printf 'synthetic page' > "$work/portal/index.html"
printf '// synthetic bundle' > "$work/portal/_expo/static/js/app.js"
chmod 755 "$work/portal" "$work/portal/_expo" "$work/portal/_expo/static" "$work/portal/_expo/static/js"
docker run -d --name "$edge" --network "$network" --ip 172.30.238.10 \
  --user 101:101 --read-only --cap-drop ALL --security-opt no-new-privileges \
  --tmpfs /tmp:rw,noexec,nosuid,nodev,size=32m \
  --mount "type=bind,src=$root/deploy/nginx/user-nginx.conf,dst=/etc/nginx/nginx.conf,readonly" \
  --mount "type=bind,src=$root/deploy/nginx/user-proxy.conf,dst=/etc/nginx/user-proxy.conf,readonly" \
  --mount "type=bind,src=$work/portal,dst=/portal,readonly" \
  --mount "type=bind,src=$work/edge.crt,dst=/tls/edge.crt,readonly" \
  --mount "type=bind,src=$work/edge.key,dst=/tls/edge.key,readonly" \
  --mount "type=bind,src=$work/upstream-ca.crt,dst=/tls/upstream-ca.crt,readonly" \
  --entrypoint nginx nginx:stable-alpine -g 'daemon off;' >/dev/null
url=https://user.example.test:8443
request() {
  curl --noproxy '*' --silent --show-error --max-time 5 --cacert "$work/edge.crt" \
    --resolve user.example.test:8443:172.30.238.10 "$@"
}
code=""
for i in $(seq 1 40); do
  code="$(request -o /dev/null -w '%{http_code}' "$url/api/user/session" 2>/dev/null)" || code=""
  if [ "$code" = 200 ]; then break; fi
  sleep .5
done
test "$code" = 200
status() { request -o /dev/null -w '%{http_code}' "$@"; }
# Paced under the edge's own limit.
expect() {
  local expected="$1"; shift
  local observed
  observed="$(status "$@")"
  if [ "$observed" != "$expected" ]; then
    printf 'User edge: expected HTTP %s, observed %s for %s\n' "$expected" "$observed" "${*: -1}" >&2
    return 1
  fi
  sleep .05
}
id=00000000-0000-0000-0000-000000000001
test "$(request "$url/user")" = 'synthetic page'
expect 302 "$url/"
expect 200 "$url/_expo/static/js/app.js"
for path in "$url/api/user/session" "$url/api/user/app-passwords" "$url/api/user/oidc/unlinked" "$url/api/user/oidc/callback?code=a&state=b&session_state=c" \
  "$url/.well-known/autoconfig/mail/config-v1.1.xml?emailaddress=anna%40mail.test" "$url/mail/config-v1.1.xml"; do
  expect 200 "$path"
done
for path in sign-in/options invitation oidc/start sign-out app-passwords "app-passwords/$id/revoke"; do
  expect 200 -X POST -d '{}' "$url/api/user/$path"
done
expect 200 -X POST -d '<a/>' "$url/autodiscover/autodiscover.xml"
expect 200 -X POST -d '<a/>' "$url/Autodiscover/Autodiscover.xml"
# Nothing of the administration, the public sending API or the health of the application.
for path in /api/admin /api/admin/profile /api/admin/auth/csrf /api/admin/organizations/current /api/admin/mail/users \
  /api/health /api/ready /api/email/openapi.json /api/user /api/user/unknown /index.html /other /.env; do
  expect 404 "$url$path"
done
expect 404 -X POST -d '{}' "$url/api/admin/auth/login"
expect 404 -X POST -d '{}' "$url/api/email/messages"
expect 404 "$url/api/user/oidc/start"
expect 404 "$url/autodiscover/autodiscover.xml"
for path in '/api/user/session?x=1' '/api/user/%73ession' '/api//user/session' '/user?x=1' \
  '/mail/config-v1.1.xml?emailaddress=a&x=1'; do
  expect 400 --path-as-is "$url$path"
done
expect 421 -H 'Host: wrong.test' "$url/user"
head -c 16385 /dev/zero > "$work/oversize"
expect 413 --data-binary @"$work/oversize" "$url/api/user/invitation"
code="$(request -D "$work/headers" -o "$work/result.json" -w '%{http_code}' -X POST -H 'Cookie: synthetic=present' \
  -H 'X-CSRF-TOKEN: synthetic-csrf' -H 'Origin: https://user.example.test:8443' -H 'Authorization: Bearer synthetic' \
  -H 'X-Forwarded-For: 203.0.113.99' -H 'Forwarded: for=203.0.113.99' -H 'X-Forwarded-Proto: http' \
  -d '{}' "$url/api/user/invitation")"
test "$code" = 200
python3 - "$work/result.json" <<'PY'
import json, sys
x = json.load(open(sys.argv[1]))
assert x["path"] == "/api/user/invitation" and x["method"] == "POST"
assert x["host"] == "user.example.test"
assert x["peer"] == "172.30.238.1", "forwarded client address"
assert x["forwarded"] is None and x["proto"] is None and x["authorization"] is None
assert x["cookie"] == "synthetic=present" and x["csrf"] == "synthetic-csrf"
assert x["origin"] == "https://user.example.test:8443"
PY
grep -qi '^Set-Cookie: synthetic=ignored' "$work/headers"
request -D "$work/headers" -o /dev/null "$url/user"
for name in strict-transport-security content-security-policy x-frame-options x-content-type-options referrer-policy cache-control; do
  test "$(grep -ci "^$name:" "$work/headers")" = 1
done
# A flood is refused with the headers of every answer.
for i in $(seq 1 300); do
  (request -D "$work/burst-$i" -o /dev/null "$url/api/user/session") &
done
wait
grep -lq '429' "$work"/burst-*
echo "Public mail settings edge acceptance passed."
