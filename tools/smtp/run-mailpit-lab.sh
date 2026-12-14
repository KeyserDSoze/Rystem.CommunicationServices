#!/usr/bin/env bash
# Disposable Linux CI only. No published ports or external mail relay.
set -euo pipefail
work="$(mktemp -d)"
network="rystem-mailpit-$$"
name="rystem-mailpit-$$"
trust="/usr/local/share/ca-certificates/rystem-mailpit-$$.crt"
cleanup() {
  docker rm -f "$name" >/dev/null 2>&1 || true
  docker network rm "$network" >/dev/null 2>&1 || true
  sudo rm -f "$trust"
  sudo update-ca-certificates >/dev/null
  rm -rf "$work"
}
trap cleanup EXIT
mkdir "$work/fixtures"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj '/CN=Synthetic Mailpit lab' \
  -addext 'subjectAltName=IP:172.30.235.10' -addext 'basicConstraints=critical,CA:TRUE' \
  -keyout "$work/key.pem" -out "$work/cert.pem" >/dev/null 2>&1
# Disposable synthetic certificate accessible only inside the private lab mount.
chmod 644 "$work/key.pem"
chmod 755 "$work"
sudo install -m 0644 "$work/cert.pem" "$trust"
sudo update-ca-certificates >/dev/null
docker network create --internal --subnet 172.30.235.0/24 "$network" >/dev/null
docker run -d --name "$name" --network "$network" --ip 172.30.235.10 \
  --mount "type=bind,src=$work/cert.pem,dst=/cert.pem,readonly" \
  --mount "type=bind,src=$work/key.pem,dst=/key.pem,readonly" \
  -e MP_SMTP_TLS_CERT=/cert.pem -e MP_SMTP_TLS_KEY=/key.pem -e MP_SMTP_REQUIRE_STARTTLS=true \
  "${MAILPIT_LAB_IMAGE:-axllent/mailpit:v1.27}" >/dev/null
python3 - <<'PY'
import time, urllib.request, json
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
for _ in range(60):
    try:
        with opener.open("http://172.30.235.10:8025/api/v1/messages", timeout=1) as r:
            assert json.load(r)["total"] == 0
        break
    except OSError:
        time.sleep(.5)
else:
    raise SystemExit("Mailpit unavailable")
PY
MAILPIT_LAB_HOST=172.30.235.10 DKIM_FIXTURE_DIR="$work/fixtures" \
  dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --no-build -c Release \
  --filter FullyQualifiedName~MailpitAcceptanceTests
python3 - <<'PY'
import json, time, urllib.request
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
for _ in range(30):
    with opener.open("http://172.30.235.10:8025/api/v1/messages", timeout=2) as r:
        data = json.load(r)
    if data["total"] == 1:
        break
    time.sleep(.5)
else:
    raise SystemExit("Expected one synthetic capture")
message = data["messages"][0]
assert message["Subject"] == "Synthetic Mailpit acceptance"
assert {x["Address"] for x in message["To"]} == {"first@lab.test", "second@lab.test"}
assert message["From"]["Address"] == "sender@mail.test"
PY
