#!/usr/bin/env bash
# Isolated Linux CI runner only; never install a lab certificate on a production host.
set -euo pipefail
work="$(mktemp -d)"
trust="/usr/local/share/ca-certificates/rystem-smtp-lab-$(basename "$work").crt"
cleanup() {
  sudo rm -f -- "$trust"
  sudo update-ca-certificates >/dev/null
  rm -rf -- "$work"
}
trap cleanup EXIT
mkdir -p "$work/fixtures"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 \
  -subj '/CN=Rystem synthetic loopback SMTP lab' \
  -addext 'subjectAltName=IP:127.0.0.1' \
  -addext 'basicConstraints=critical,CA:TRUE' \
  -addext 'keyUsage=critical,digitalSignature,keyEncipherment,keyCertSign,cRLSign' \
  -addext 'extendedKeyUsage=serverAuth' \
  -keyout "$work/relay.key" -out "$work/relay.crt" >/dev/null 2>&1
chmod 600 "$work/relay.key"
openssl pkcs12 -export -inkey "$work/relay.key" -in "$work/relay.crt" \
  -out "$work/relay.pfx" -passout pass:synthetic-lab
sudo install -m 0644 "$work/relay.crt" "$trust"
sudo update-ca-certificates >/dev/null
export SMTP_TLS_PFX="$work/relay.pfx"
export DKIM_FIXTURE_DIR="$work/fixtures"
dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --no-build --configuration Release \
  --filter 'FullyQualifiedName~SmtpTlsAcceptanceTests|FullyQualifiedName~Hosted_address_roles' --logger trx
/usr/bin/python3 tools/dkim/verify-fixtures.py "$DKIM_FIXTURE_DIR" --smtp
