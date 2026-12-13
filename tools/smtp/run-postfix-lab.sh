#!/usr/bin/env bash
# Run only on a disposable Linux CI runner with Docker and sudo.
set -euo pipefail
work="$(mktemp -d)"
suffix="$(basename "$work" | tr '[:upper:]' '[:lower:]' | tr -cd 'a-z0-9')"
network="rystem-postfix-$suffix"
relay="rystem-postfix-relay-$suffix"
image="rystem-postfix-lab:$suffix"
trust="/usr/local/share/ca-certificates/rystem-postfix-$suffix.crt"
cleanup() {
  set +e
  docker rm -f "$relay" >/dev/null 2>&1
  docker network rm "$network" >/dev/null 2>&1
  docker image rm "$image" >/dev/null 2>&1
  sudo rm -f -- "$trust"
  sudo update-ca-certificates >/dev/null
  rm -rf -- "$work"
}
trap cleanup EXIT
mkdir -p "$work/cert" "$work/fixtures" "$work/mail"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 \
  -subj '/CN=Rystem synthetic Postfix lab' \
  -addext 'subjectAltName=IP:172.30.234.10' \
  -addext 'basicConstraints=critical,CA:TRUE' \
  -addext 'keyUsage=critical,digitalSignature,keyEncipherment,keyCertSign,cRLSign' \
  -addext 'extendedKeyUsage=serverAuth' \
  -keyout "$work/cert/relay.key" -out "$work/cert/relay.crt" >/dev/null 2>&1
chmod 600 "$work/cert/relay.key"
sudo install -m 0644 "$work/cert/relay.crt" "$trust"
sudo update-ca-certificates >/dev/null
# A fast isolated protocol check also runs on the host before Docker setup.
python3 tools/smtp/postfix/defer-sink.py --self-test
python3 tools/smtp/postfix/capture-hard-bounce.py --self-test
docker build -t "$image" tools/smtp/postfix
# No published SMTP port, no external routing. A conflicting subnet fails closed.
docker network create --internal --subnet 172.30.234.0/24 "$network" >/dev/null
docker run -d --name "$relay" --network "$network" --ip 172.30.234.10 \
  --mount "type=bind,src=$work/cert,dst=/lab,readonly" "$image" >/dev/null
python3 tools/smtp/postfix/probe.py "$work/cert/relay.crt"
export POSTFIX_LAB_HOST=172.30.234.10
export DKIM_FIXTURE_DIR="$work/fixtures"
dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --no-build --configuration Release \
  --filter FullyQualifiedName~PostfixRelayAcceptanceTests --logger trx
ready=false
for attempt in $(seq 1 40); do
  if docker exec "$relay" sh -c 'test -d /var/mail/lab/first/new && test -d /var/mail/lab/second/new &&
      test "$(find /var/mail/lab/first/new -type f | wc -l)" -eq 1 &&
      test "$(find /var/mail/lab/second/new -type f | wc -l)" -eq 1'; then
    ready=true
    break
  fi
  sleep 0.5
done
if [ "$ready" != true ]; then
  echo "Postfix did not deliver both synthetic mailboxes" >&2
  docker logs --tail 60 "$relay" >&2
  exit 1
fi
docker cp "$relay:/var/mail/lab/." "$work/mail/"
/usr/bin/python3 tools/smtp/postfix/verify-delivery.py "$work/fixtures" "$work/mail"

# Keep the original direct-transport acceptance, then exercise the hosted pipeline separately.
docker exec "$relay" sh -c 'find /var/mail/lab/first/new /var/mail/lab/second/new -type f -delete'
rm -rf -- "$work/mail"
mkdir "$work/mail"
dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --no-build --configuration Release \
  --filter FullyQualifiedName~Hosted_postfix_lab_dispatches_queued_message_once_and_blocks_stale_or_suppressed_messages --logger trx
ready=false
for attempt in $(seq 1 40); do
  if docker exec "$relay" sh -c 'test "$(find /var/mail/lab/first/new -type f | wc -l)" -eq 1 &&
      test "$(find /var/mail/lab/second/new -type f | wc -l)" -eq 1'; then
    ready=true
    break
  fi
  sleep 0.5
done
if [ "$ready" != true ]; then
  echo "Hosted Postfix dispatch did not deliver exactly one copy per mailbox" >&2
  docker logs --tail 60 "$relay" >&2
  exit 1
fi
docker cp "$relay:/var/mail/lab/." "$work/mail/"
/usr/bin/python3 tools/smtp/postfix/verify-delivery.py "$work/fixtures" "$work/mail" --hosted

# Fresh instance, same internal network/cert, no pre-existing messages or queue IDs.
# The loopback sink reports a deterministic local temporary failure after enqueue.
docker rm -f "$relay" >/dev/null
docker run -d --name "$relay" --network "$network" --ip 172.30.234.10 \
  -e POSTFIX_LAB_DEFER=1 \
  --mount "type=bind,src=$work/cert,dst=/lab,readonly" "$image" >/dev/null
if ! python3 tools/smtp/postfix/probe.py "$work/cert/relay.crt"; then
  docker logs --tail 40 "$relay" >&2
  exit 1
fi
mkdir -m 0700 "$work/snapshots"
python3 tools/smtp/postfix/capture-deferred.py "$relay" "$work/cert/relay.crt" "$work/snapshots"
POSTFIX_SNAPSHOT_DIR="$work/snapshots" dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj \
  --no-build --configuration Release --filter FullyQualifiedName~Real_postfix_deferred_snapshot_is_correlated --logger trx

# Advance the exact deferred queue generation to permanent failure. The original
# deferred acceptance above remains mandatory and the only external SMTP target
# is the same isolated relay; the downstream sink is loopback-only.
python3 tools/smtp/postfix/capture-hard-bounce.py "$relay" "$work/snapshots"
POSTFIX_HARD_SNAPSHOT_DIR="$work/snapshots" \
  POSTFIX_COLLECTOR_EXE="$(pwd)/src/backend/DsnCollector/bin/Release/net11.0/DsnCollector" dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj \
  --no-build --configuration Release --filter FullyQualifiedName~Real_postfix_permanent_dsn_matches_independent_lab_outcome --logger trx

# Separate native outbox-to-SMTP scenario: no prior queue or fixture-token rewrite.
docker rm -f "$relay" >/dev/null
docker run -d --name "$relay" --network "$network" --ip 172.30.234.10 \
  -e POSTFIX_LAB_DEFER=1 \
  --mount "type=bind,src=$work/cert,dst=/lab,readonly" "$image" >/dev/null
python3 tools/smtp/postfix/probe.py "$work/cert/relay.crt"
test -z "$(docker exec "$relay" postqueue -j)"
mkdir -m 0700 "$work/native-snapshots"
POSTFIX_NATIVE_SNAPSHOT_DIR="$work/native-snapshots" \
  POSTFIX_NATIVE_CONTAINER="$relay" POSTFIX_NATIVE_CERT="$work/cert/relay.crt" \
  POSTFIX_NATIVE_SCRIPTS="$(pwd)/tools/smtp/postfix" \
  POSTFIX_COLLECTOR_EXE="$(pwd)/src/backend/DsnCollector/bin/Release/net11.0/DsnCollector" \
  dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --no-build --configuration Release \
  --filter FullyQualifiedName~Native_postfix_dsn_preserves_fenced_outbox_envid --logger trx

# Separate mixed recipient lab: keep second transport in flight while the first
# gets a permanent failure, preserving native bounce evidence before queue cleanup.
docker rm -f "$relay" >/dev/null
docker run -d --name "$relay" --network "$network" --ip 172.30.234.10 \
  -e POSTFIX_LAB_DEFER=1 -e POSTFIX_LAB_MIXED=1 \
  --mount "type=bind,src=$work/cert,dst=/lab,readonly" "$image" >/dev/null
python3 tools/smtp/postfix/probe.py "$work/cert/relay.crt"
mkdir -m 0700 "$work/bounce-snapshots"
python3 tools/smtp/postfix/capture-native-bounce.py "$relay" "$work/cert/relay.crt" "$work/bounce-snapshots"
python3 tools/smtp/postfix/complete-native-bounce.py "$relay" "$work/bounce-snapshots"
POSTFIX_NATIVE_BOUNCE_DIR="$work/bounce-snapshots" \
  POSTFIX_COLLECTOR_EXE="$(pwd)/src/backend/DsnCollector/bin/Release/net11.0/DsnCollector" dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj \
  --no-build --configuration Release --filter FullyQualifiedName~Real_postfix_native_bounce_snapshot_is_correlated --logger trx

# Separate native fenced two-recipient scenario. No pre-existing queue, no test
# owner token rewrite. Real ledger-derived evidence enters hosted PostgreSQL.
docker rm -f "$relay" >/dev/null
docker run -d --name "$relay" --network "$network" --ip 172.30.234.10 \
  -e POSTFIX_LAB_DEFER=1 -e POSTFIX_LAB_MIXED=1 \
  --mount "type=bind,src=$work/cert,dst=/lab,readonly" "$image" >/dev/null
python3 tools/smtp/postfix/probe.py "$work/cert/relay.crt"
test -z "$(docker exec "$relay" postqueue -j)"
mkdir -m 0700 "$work/native-mixed-snapshots"
POSTFIX_NATIVE_MIXED_DIR="$work/native-mixed-snapshots" \
  POSTFIX_NATIVE_CONTAINER="$relay" POSTFIX_NATIVE_CERT="$work/cert/relay.crt" \
  POSTFIX_NATIVE_SCRIPTS="$(pwd)/tools/smtp/postfix" \
  POSTFIX_COLLECTOR_EXE="$(pwd)/src/backend/DsnCollector/bin/Release/net11.0/DsnCollector" \
  dotnet test tests/backend/Applications.Tests/Applications.Tests.csproj --no-build --configuration Release \
  --filter FullyQualifiedName~Native_mixed_postfix_dsn_preserves_fenced_outbox_envid --logger trx
