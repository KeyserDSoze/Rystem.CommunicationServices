#!/bin/bash
# The mail hosts on the mail server of the Azure installation (docs/azure-install.md). tools/azure/install.py
# writes this file and its settings onto the server through the Azure management API.
#   mail.sh deploy        install what is missing, obtain certificates and images, (re)start and check
#   mail.sh prepare       before every start: secrets into memory, buffer folders, firewall
#   mail.sh certificates  hand renewed certificate files to the hosts (certbot deploy hook)
#   mail.sh stop          stop and keep stopped until the next deploy
# Secrets are never printed and never passed as arguments.
set -euo pipefail

root="${RYSTEM_ROOT:-}"
etc="$root/etc/rystem"
run="$root/run/rystem"
buffer="$root/var/lib/rystem/buffer"
letsencrypt="$root/etc/letsencrypt/live/rystem-mail"
unit_name=rystem-mail.service
# UID of the application in the MailHost image.
host_user=1654:1654
[ ! -f "$etc/server.env" ] || . "$etc/server.env"

compose() { docker compose -p rystem -f /etc/rystem/compose.yml "$@"; }

fail() { echo "$*" >&2; exit 1; }

# A token of one of this server's managed identities, from the instance metadata service.
identity_token() {
  curl -fsS --max-time 30 -H 'Metadata: true' \
    "http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=$1&client_id=$2" |
    jq -er .access_token
}

# A new role assignment takes a few minutes to reach the vault and the registry.
retry() {
  local attempt
  for attempt in $(seq 1 20); do
    if "$@"; then return 0; fi
    [ "$attempt" = 20 ] || sleep 15
  done
  return 1
}

read_secret() {
  local token
  token="$(identity_token https%3A%2F%2Fvault.azure.net "$SECRETS_CLIENT_ID")" || return 1
  curl -fsS --max-time 30 -H @<(printf 'Authorization: Bearer %s' "$token") "${VAULT_URI}secrets/$1?api-version=7.4" |
    jq -er .value
}

# write_secrets <file> <secret>...: an environment file in memory, readable by the hosts only.
write_secrets() {
  local file="$run/$1" lines="" name variable value
  shift
  for name in "$@"; do
    case "$name" in
      content-encryption-key) variable=ContentStorage__Encryption__Keys__k1 ;;
      dkim-wrapping-key) variable=EmailDkim__WrappingKeyBase64 ;;
      *) fail "Unknown secret $name." ;;
    esac
    value="$(retry read_secret "$name")" || fail "Cannot read the secret $name from the vault."
    [[ $value =~ ^[A-Za-z0-9+/]{43}=$ ]] || fail "The secret $name is not a 256-bit key."
    lines+="$variable=$value"$'\n'
  done
  rm -f "$file.new"
  (umask 077 && printf '%s' "$lines" > "$file.new")
  chmod 0400 "$file.new"
  chown "$host_user" "$file.new"
  mv -f "$file.new" "$file"
}

prepare() {
  # After a crash Docker starts the surviving containers before this runs: they created folders where the secret
  # files belong and hold the old buffer folders. They are removed and created again.
  if [ -f "$etc/compose.yml" ]; then compose down --remove-orphans; fi
  rm -rf "$run/hosts.env" "$run/delivery.env"
  install -d -m 0700 "$run"
  write_secrets hosts.env content-encryption-key
  case " $MAIL_SECRETS " in
    *" dkim-wrapping-key "*) write_secrets delivery.env content-encryption-key dkim-wrapping-key ;;
    *) rm -f "$run/delivery.env" ;;
  esac
  # What was buffered belongs to sessions that are gone.
  local role
  rm -rf "$buffer"
  for role in $BUFFER_ROLES; do
    install -d -m 0700 "$buffer/$role"
    chown "$host_user" "$buffer/$role"
  done
  # The scanner and the resolver read untrusted data: they never get a token of this server.
  local address
  for address in $BLOCKED_ADDRESSES; do
    iptables -C DOCKER-USER -s "$address" -d 169.254.169.254 -j DROP 2>/dev/null ||
      iptables -I DOCKER-USER -s "$address" -d 169.254.169.254 -j DROP
  done
}

certificates() {
  local name
  install -d -m 0755 "$etc/certificates"
  for name in fullchain privkey; do
    cp -L "$letsencrypt/$name.pem" "$etc/certificates/$name.new"
    chmod 0400 "$etc/certificates/$name.new"
    chown "$host_user" "$etc/certificates/$name.new"
    mv -f "$etc/certificates/$name.new" "$etc/certificates/$name.pem"
  done
}

install_packages() {
  # A new server may still be configuring itself.
  if command -v cloud-init >/dev/null; then cloud-init status --wait >/dev/null 2>&1 || true; fi
  if command -v docker >/dev/null && docker compose version >/dev/null 2>&1 && command -v certbot >/dev/null &&
    command -v jq >/dev/null; then return 0; fi
  export DEBIAN_FRONTEND=noninteractive
  apt-get -o DPkg::Lock::Timeout=600 update -q >/dev/null
  apt-get -o DPkg::Lock::Timeout=600 install -y -q docker.io docker-compose-v2 certbot jq curl iptables >/dev/null
}

obtain_certificates() {
  local name names=()
  for name in $CERTIFICATE_NAMES; do names+=(-d "$name"); done
  if ! certbot certonly --standalone --non-interactive --agree-tos --no-eff-email -m "$ACME_EMAIL" \
    --cert-name rystem-mail --keep-until-expiring --renew-with-new-domains "${names[@]}" \
    --deploy-hook "/opt/rystem/mail.sh certificates"; then
    echo "No certificate for $CERTIFICATE_NAMES. Each name needs an A record pointing to this server, and port 80" \
      "must be reachable. Publish the records, wait and run the installer again."
    echo RYSTEM_CERTIFICATE_PENDING
    exit 3
  fi
  certificates
}

# Images are pulled with a short-lived login; they stay on the server for later starts.
pull_images() {
  local token
  token="$(identity_token https%3A%2F%2Fmanagement.azure.com%2F "$PULL_CLIENT_ID")" || return 1
  curl -fsS --max-time 30 "https://$REGISTRY/oauth2/exchange" --data-urlencode grant_type=access_token \
    --data-urlencode "service=$REGISTRY" --data-urlencode "tenant=$TENANT_ID" \
    --data-urlencode access_token@<(printf '%s' "$token") | jq -er .refresh_token |
    docker login "$REGISTRY" --username 00000000-0000-0000-0000-000000000000 --password-stdin >/dev/null || return 1
  local status=0
  compose pull --quiet || status=$?
  docker logout "$REGISTRY" >/dev/null
  return "$status"
}

write_unit() {
  install -d -m 0755 "$root/etc/systemd/system"
  cat > "$root/etc/systemd/system/$unit_name" <<'UNIT'
[Unit]
Description=Rystem mail hosts
Requires=docker.service
# Containers stopped by a restart of Docker are started again.
PartOf=docker.service
After=docker.service network-online.target
Wants=network-online.target

[Service]
Type=oneshot
RemainAfterExit=yes
ExecStartPre=/opt/rystem/mail.sh prepare
ExecStart=/usr/bin/docker compose -p rystem -f /etc/rystem/compose.yml up -d --remove-orphans
ExecStop=/usr/bin/docker compose -p rystem -f /etc/rystem/compose.yml down
TimeoutStartSec=15min
TimeoutStopSec=5min
Restart=on-failure
RestartSec=60

[Install]
WantedBy=multi-user.target
UNIT
  chmod 0644 "$root/etc/systemd/system/$unit_name"
}

state() {
  local id
  id="$(compose ps -q "$1")"
  [ -n "$id" ] || { echo missing; return 0; }
  docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else if eq .RestartCount 0}}{{.State.Status}}{{else}}restarting{{end}}' "$id"
}

# Healthy means: certificate loaded, database role verified, listening. The scanner loads its signatures first.
wait_for_hosts() {
  local service attempt pending
  # A host without a health check gets time to fail its start checks.
  sleep 20
  for attempt in $(seq 1 60); do
    pending=""
    for service in $SERVICES; do
      case "$(state "$service")" in healthy|running) ;; *) pending+=" $service" ;; esac
    done
    [ -n "$pending" ] || return 0
    sleep 10
  done
  # Host logs hold no addresses, message data or credentials.
  for service in $pending; do compose logs --no-log-prefix --tail 12 "$service" >&2 || true; done
  fail "Not healthy:$pending."
}

deploy() {
  install_packages
  write_unit
  systemctl daemon-reload
  systemctl enable docker.service >/dev/null
  systemctl start docker.service
  obtain_certificates
  retry pull_images || fail "Cannot pull the images from $REGISTRY."
  systemctl enable "$unit_name" >/dev/null
  if ! systemctl restart "$unit_name"; then
    journalctl -u "$unit_name" --no-pager -n 30 >&2 || true
    fail "The mail hosts did not start."
  fi
  wait_for_hosts
  echo RYSTEM_DEPLOY_OK
}

stop() {
  if [ -f "$root/etc/systemd/system/$unit_name" ]; then systemctl disable --now "$unit_name"; fi
  # systemd runs no stop command for a unit that had failed, while some of its containers may still run.
  if command -v docker >/dev/null && [ -f "$etc/compose.yml" ]; then compose down --remove-orphans; fi
  if command -v docker >/dev/null && [ -n "$(docker ps -q --filter label=com.docker.compose.project=rystem)" ]; then
    fail "A mail host is still running."
  fi
  echo RYSTEM_STOP_OK
}

case "${1:-}" in
  prepare|certificates|deploy|stop) "$1" ;;
  *) echo "Usage: mail.sh deploy|prepare|certificates|stop" >&2; exit 2 ;;
esac
