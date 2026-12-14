#!/usr/bin/env bash
# Configuration-only acceptance. No real secrets, services or network traffic.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
chmod 0700 "$work"
for directory in tls state socket spool ledger inbox keys; do
  mkdir -m 0700 "$work/$directory"
done
printf 'EmailPublicApi__Enabled=false\n' > "$work/runtime.env"
chmod 0600 "$work/runtime.env"
cat > "$work/paths.env" <<EOF
RYSTEM_APPLICATION_IMAGE=rystem-application:synthetic
RYSTEM_COLLECTOR_IMAGE=rystem-collector:synthetic
RYSTEM_RUNTIME_ENV=$work/runtime.env
RYSTEM_TLS_DIR=$work/tls
RYSTEM_APP_STATE_DIR=$work/state
RYSTEM_SOCKET_DIR=$work/socket
RYSTEM_SPOOL_DIR=$work/spool
RYSTEM_LEDGER_DIR=$work/ledger
RYSTEM_INBOX_DIR=$work/inbox
RYSTEM_KEYS_DIR=$work/keys
RYSTEM_COLLECTOR_ID=synthetic
RYSTEM_DSN_RETURN_PATH=feedback@lab.test
EOF
docker compose --env-file "$work/paths.env" -f deploy/compose.yml --profile collector config --format json > "$work/config.json"
python3 - "$work/config.json" <<'PY'
import json, sys
services = json.load(open(sys.argv[1]))["services"]
assert set(services) == {"application", "collector"}
app, collector = services["application"], services["collector"]
assert app["ports"][0]["host_ip"] == "127.0.0.1"
assert app["ports"][0]["target"] == 8443
assert app["environment"]["ASPNETCORE_URLS"] == "https://0.0.0.0:8443"
assert app["environment"]["Administration__InitializeOnly"] == "false"
assert app["environment"]["EmailPublicApi__Enabled"] == "false"
assert collector["network_mode"] == "none"
assert collector["profiles"] == ["collector"]
assert collector["command"][0] == "run-inbox"
assert collector["command"][-1] == "--trust-protected-producer"
for service in services.values():
    assert service["read_only"]
    assert service["cap_drop"] == ["ALL"]
    assert not service.get("privileged", False)
    assert service.get("restart") == "no"
    assert all(v["type"] == "bind" and not v["bind"]["create_host_path"] for v in service["volumes"])
assert next(v for v in app["volumes"] if v["target"] == "/tls")["read_only"]
assert next(v for v in collector["volumes"] if v["target"] == "/keys")["read_only"]
assert not collector.get("ports")
PY
echo "Private Compose topology configuration accepted."
