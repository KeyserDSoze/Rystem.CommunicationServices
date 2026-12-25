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

# Email templates are off unless the one variable says otherwise, whatever the runtime env file holds.
templates() {
  docker compose --env-file "$work/paths.env" -f deploy/compose.yml config --format json |
    python3 -c 'import json, sys; print(json.load(sys.stdin)["services"]["application"]["environment"].get("EmailTemplates__Enabled"))'
}
test "$(templates)" = false
test "$(RYSTEM_EMAIL_TEMPLATES=true templates)" = true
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

# Explicit admin overlay configuration, no actual credentials or containers.
mkdir -m 0700 "$work/admin-tls" "$work/admin-portal"
cat > "$work/admin.env" <<EOF
RYSTEM_ADMIN_NGINX_IMAGE=nginx:synthetic
RYSTEM_ADMIN_PORTAL_DIR=$work/admin-portal
RYSTEM_ADMIN_TLS_DIR=$work/admin-tls
RYSTEM_ADMIN_HTTPS_PORT=9443
EOF
docker compose --env-file "$work/paths.env" --env-file "$work/admin.env" -f deploy/compose.yml -f deploy/compose.admin.yml --profile admin config --format json > "$work/admin-config.json"
python3 - "$work/admin-config.json" "$work" <<'PY'
import json, sys
from pathlib import Path
services = json.load(open(sys.argv[1]))["services"]
assert "admin-portal" in services and "application" in services
admin, app = services["admin-portal"], services["application"]
assert admin["profiles"] == ["admin"]
assert admin["user"] == "101:101"
assert admin["read_only"] and admin["cap_drop"] == ["ALL"]
assert admin["restart"] == "no" and not admin.get("privileged", False)
assert "no-new-privileges:true" in admin["security_opt"]
assert len(admin["ports"]) == 1
port = admin["ports"][0]
assert port["host_ip"] == "127.0.0.1" and port["target"] == 8443
assert str(port["published"]) == "9443"
assert app["ports"][0]["host_ip"] == "127.0.0.1"
assert admin["depends_on"]["application"]["condition"] == "service_started"
assert not admin.get("environment") and not admin.get("env_file")
mounts = {v["target"]:v for v in admin["volumes"]}
assert set(mounts) == {"/etc/nginx/nginx.conf","/etc/nginx/admin-proxy.conf","/portal","/tls"}
assert all(v["type"] == "bind" and v["read_only"] and not v["bind"]["create_host_path"] for v in mounts.values())
assert Path(mounts["/portal"]["source"]) == Path(sys.argv[2]) / "admin-portal"
assert Path(mounts["/tls"]["source"]) == Path(sys.argv[2]) / "admin-tls"
assert mounts["/tls"]["source"] != next(v["source"] for v in app["volumes"] if v["target"] == "/tls")
PY
echo "Opt-in administrative overlay configuration accepted."


# Alternative packaged portal image: no static bind mount, no secret env.
mkdir -m 0700 "$work/admin-config"
cat > "$work/admin-image.env" <<EOF
RYSTEM_ADMIN_PORTAL_IMAGE=portal@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
RYSTEM_ADMIN_CONFIG_DIR=$work/admin-config
RYSTEM_ADMIN_TLS_DIR=$work/admin-tls
RYSTEM_ADMIN_HTTPS_PORT=9443
EOF
docker compose --env-file "$work/paths.env" --env-file "$work/admin-image.env" -f deploy/compose.yml -f deploy/compose.admin-image.yml --profile admin config --format json > "$work/admin-image-config.json"
python3 - "$work/admin-image-config.json" "$work" <<'PY'
import json,sys
from pathlib import Path
services=json.load(open(sys.argv[1]))["services"]
admin,app=services["admin-portal"],services["application"]
assert admin["image"]=="portal@sha256:"+"a"*64
assert admin["user"]=="101:101" and admin["read_only"]
assert admin["cap_drop"]==["ALL"] and "no-new-privileges:true" in admin["security_opt"]
assert admin["restart"]=="no" and admin["profiles"]==["admin"]
assert len(admin["ports"])==1 and admin["ports"][0]["host_ip"]=="127.0.0.1"
assert admin["ports"][0]["target"]==8443 and str(admin["ports"][0]["published"])=="9443"
assert app["ports"][0]["host_ip"]=="127.0.0.1"
assert not admin.get("environment") and not admin.get("env_file")
mounts={v["target"]:v for v in admin["volumes"]}
assert set(mounts)=={"/etc/nginx/nginx.conf","/etc/nginx/admin-proxy.conf","/tls"}
assert all(v["type"]=="bind" and v["read_only"] and not v["bind"]["create_host_path"] for v in mounts.values())
assert Path(mounts["/etc/nginx/nginx.conf"]["source"])==Path(sys.argv[2])/"admin-config/nginx.conf"
assert Path(mounts["/tls"]["source"])==Path(sys.argv[2])/"admin-tls"
PY
echo "Packaged administrative overlay configuration accepted."
