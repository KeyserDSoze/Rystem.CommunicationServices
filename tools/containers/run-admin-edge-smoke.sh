#!/usr/bin/env bash
# Synthetic disposable CI only; no external listener or production secrets.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
work="$(mktemp -d)"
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
chmod 755 "$work/portal" "$work/portal/pwa"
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
request() {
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
assert x["peer"] is None and x["forwarded"] is None and x["proto"] is None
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
docker rm -f "$edge" >/dev/null
cp "$work/edge.crt" "$work/upstream-ca.crt"
start_edge
wait_status / 200
test "$(request -o /dev/null -w '%{http_code}' "$url/api/admin/auth/me")" = 502
echo "Isolated private admin HTTPS edge acceptance passed."
