#!/usr/bin/env bash
# Isolated cryptographic validation fixture. Test keys never leave this temporary directory.
set -euo pipefail
umask 077
root="$(pwd)"
dir="$(mktemp -d)"
auth_pid=""
resolver_pid=""
cleanup() {
  status=$?
  if [ "$status" -ne 0 ]; then
    tail -n 60 "$dir/named.log" "$dir/unbound.log" 2>/dev/null || true
  fi
  if [ -n "$resolver_pid" ]; then kill "$resolver_pid" 2>/dev/null || true; wait "$resolver_pid" 2>/dev/null || true; fi
  if [ -n "$auth_pid" ]; then kill "$auth_pid" 2>/dev/null || true; wait "$auth_pid" 2>/dev/null || true; fi
  rm -rf "$dir"
  exit "$status"
}
trap cleanup EXIT
zone="rystem-dnssec.test."
cd "$dir"
cat > zone.db <<'ZONE'
$TTL 60
@ IN SOA ns hostmaster (1 60 60 3600 60)
@ IN NS ns
ns IN A 127.0.0.1
good IN TXT "signed-proof"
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
cat > named.conf <<CONF
options {
    directory "$dir";
    listen-on port 15353 { 127.0.0.1; };
    listen-on-v6 { none; };
    recursion no;
    dnssec-validation no;
    allow-query { 127.0.0.1; };
    pid-file "$dir/named.pid";
    session-keyfile "$dir/session.key";
};
controls {};
zone "$zone" { type primary; file "$dir/zone.signed"; };
CONF
cat > unbound.conf <<CONF
server:
    interface: 127.0.0.1
    port: 15354
    username: ""
    chroot: ""
    directory: "$dir"
    pidfile: "$dir/unbound.pid"
    use-syslog: no
    do-ip6: no
    do-not-query-localhost: no
    local-zone: "test." nodefault
    module-config: "validator iterator"
    trust-anchor-file: "$dir/$ksk.key"
    val-permissive-mode: no
    harden-dnssec-stripped: yes
stub-zone:
    name: "$zone"
    stub-addr: 127.0.0.1@15353
    stub-first: no
CONF
named-checkconf named.conf
unbound-checkconf unbound.conf
named -g -n 1 -c "$dir/named.conf" > named.log 2>&1 &
auth_pid=$!
unbound -d -c "$dir/unbound.conf" > unbound.log 2>&1 &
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
# A checking-disabled query exposes the deliberately bogus record; ordinary
# validating clients must never receive it as successful proof.
dig @127.0.0.1 -p 15354 bogus.rystem-dnssec.test. TXT +cdflag +short +time=2 +tries=1 | grep -Fxq '"bogus-tampered"'
cd "$root"
DNSSEC_LAB_PORT=15354 dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --configuration Release --filter FullyQualifiedName~ValidatingResolverTests --logger 'console;verbosity=normal'
