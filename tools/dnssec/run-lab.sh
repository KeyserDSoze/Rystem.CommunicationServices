#!/usr/bin/env bash
# Isolated cryptographic validation fixture. Test keys never leave this temporary directory.
set -euo pipefail
umask 077
root="$(pwd)"
dir="$(mktemp -d)"
auth_dir=""
resolver_dir=""
auth_pid=""
resolver_pid=""
cleanup() {
  status=$?
  if [ "$status" -ne 0 ]; then
    tail -n 60 "$dir/named.log" "$dir/unbound.log" 2>/dev/null || true
  fi
  if [ -n "$resolver_pid" ]; then kill "$resolver_pid" 2>/dev/null || true; wait "$resolver_pid" 2>/dev/null || true; fi
  if [ -n "$auth_pid" ]; then kill "$auth_pid" 2>/dev/null || true; wait "$auth_pid" 2>/dev/null || true; fi
  if [ -n "$auth_dir" ]; then sudo rm -rf -- "$auth_dir"; fi
  if [ -n "$resolver_dir" ]; then sudo rm -rf -- "$resolver_dir"; fi
  rm -rf "$dir"
  exit "$status"
}
trap cleanup EXIT
# Use package-approved state directories; retain host AppArmor confinement.
auth_dir="$(sudo mktemp -d /var/cache/bind/rystem-lab.XXXXXX)"
resolver_dir="$(sudo mktemp -d /var/lib/unbound/rystem-lab.XXXXXX)"
sudo chown "$(id -u):$(id -g)" "$auth_dir" "$resolver_dir"
zone="rystem-dnssec.test."
cd "$dir"
cat > zone.db <<'ZONE'
$TTL 60
@ IN SOA ns hostmaster (1 60 60 3600 60)
@ IN NS ns
ns IN A 127.0.0.1
good IN TXT "signed-proof"
view IN TXT "public-view"
bogus IN TXT "bogus-original"
ZONE
ksk="$(dnssec-keygen -q -a ECDSAP256SHA256 -f KSK "$zone")"
dnssec-keygen -q -a ECDSAP256SHA256 "$zone" >/dev/null
dnssec-signzone -S -n 1 -o "$zone" -f zone.signed zone.db
# Change the TXT RDATA after signing, leaving its RRSIG intact.
python3 - <<'PY'
from pathlib import Path
p = Path("zone.signed")
data = p.read_bytes()
assert data.count(b"bogus-original") == 1
p.write_bytes(data.replace(b"bogus-original", b"bogus-tampered"))
PY
cp zone.signed "$auth_dir/zone.signed"
cp "$ksk.key" "$resolver_dir/trust.key"
cat > "$auth_dir/named.conf" <<CONF
options {
    directory "$auth_dir";
    listen-on port 15353 { 127.0.0.1; };
    listen-on-v6 { none; };
    recursion no;
    dnssec-validation no;
    allow-query { 127.0.0.1; };
    pid-file "$auth_dir/named.pid";
    session-keyfile "$auth_dir/session.key";
};
controls {};
zone "$zone" { type primary; file "$auth_dir/zone.signed"; };
CONF
cat > "$resolver_dir/unbound.conf" <<CONF
server:
    interface: 127.0.0.1
    port: 15354
    username: ""
    chroot: ""
    directory: "$resolver_dir"
    pidfile: "$resolver_dir/unbound.pid"
    use-syslog: no
    do-ip6: no
    do-not-query-localhost: no
    local-zone: "test." nodefault
    module-config: "validator iterator"
    trust-anchor-file: "$resolver_dir/trust.key"
    val-permissive-mode: no
    harden-dnssec-stripped: yes
stub-zone:
    name: "$zone"
    stub-addr: 127.0.0.1@15353
    stub-first: no
CONF
named-checkconf "$auth_dir/named.conf"
unbound-checkconf "$resolver_dir/unbound.conf"
named -g -n 1 -c "$auth_dir/named.conf" > named.log 2>&1 &
auth_pid=$!
unbound -d -c "$resolver_dir/unbound.conf" > unbound.log 2>&1 &
resolver_pid=$!
ready=0
for attempt in $(seq 1 30); do
  if dig @127.0.0.1 -p 15353 good.rystem-dnssec.test. TXT +short +time=1 +tries=1 | grep -Fxq '"signed-proof"' &&
     dig @127.0.0.1 -p 15354 good.rystem-dnssec.test. TXT +short +time=1 +tries=1 | grep -Fxq '"signed-proof"'; then
    ready=1
    break
  fi
  sleep 1
done
test "$ready" = 1
# Prove the authoritative server really serves the altered record (not NXDOMAIN).
dig @127.0.0.1 -p 15353 bogus.rystem-dnssec.test. TXT +short +time=2 +tries=1 | grep -Fxq '"bogus-tampered"'
# A checking-disabled diagnostic query sees the deliberately altered data.
# The validating adapter must reject it even with strict AD disabled.
dig @127.0.0.1 -p 15354 bogus.rystem-dnssec.test. TXT +cdflag +short +time=2 +tries=1 | grep -Fxq '"bogus-tampered"'
cd "$root"
cat > "$dir/acceptance.json" <<'JSON'
{
  "environment": "lab",
  "approved": {"address": "127.0.0.1", "port": 15354},
  "alternate": {"address": "127.0.0.1", "port": 15355},
  "signed": {"name": "good.rystem-dnssec.test.", "value": "signed-proof"},
  "negative": "absent.rystem-dnssec.test.",
  "bogus": "bogus.rystem-dnssec.test.",
  "canary": {"name": "view.rystem-dnssec.test.", "value": "public-view"}
}
JSON
# Port 15355 is intentionally unused, NOT an assertion of firewall enforcement.
python3 tools/dnssec/dns_acceptance.py --config "$dir/acceptance.json" --report "$dir/acceptance-report.json"
# Negative control: reachable authoritative server as alternate must fail.
python3 - "$dir/acceptance.json" "$dir/reachable.json" <<'PY'
import json
import sys
from pathlib import Path
config = json.loads(Path(sys.argv[1]).read_text())
config["alternate"]["port"] = 15353
Path(sys.argv[2]).write_text(json.dumps(config))
PY
if python3 tools/dnssec/dns_acceptance.py --config "$dir/reachable.json" --report "$dir/reachable-report.json"; then
  echo "Reachable alternate was incorrectly accepted" >&2
  exit 1
fi
python3 - "$dir/reachable-report.json" <<'PY'
import json
import sys
from pathlib import Path
report = json.loads(Path(sys.argv[1]).read_text())
assert not report["passed"]
assert all(c["passed"] == (c["check"] != "alternate_no_response") for c in report["checks"])
PY
if [ -n "${DNS_ACCEPTANCE_REPORT_DIR:-}" ]; then
  mkdir -p "$DNS_ACCEPTANCE_REPORT_DIR"
  cp "$dir/acceptance-report.json" "$dir/reachable-report.json" "$DNS_ACCEPTANCE_REPORT_DIR/"
fi
DNSSEC_LAB_PORT=15354 dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --configuration Release --filter FullyQualifiedName~ValidatingResolverTests --logger 'console;verbosity=normal'
