#!/bin/sh
# One-shot database steps of the Azure installation, with Entra tokens over verified TLS.
#   DATABASE_STEP=prepare  map the managed identities to roles and create the schema
#   DATABASE_STEP=grant    apply the grants of deploy/database/roles after a migration
set -eu

token() {
  response="$(wget -q -O - --header "X-IDENTITY-HEADER: ${IDENTITY_HEADER:?}" \
    "${IDENTITY_ENDPOINT:?}?resource=https%3A%2F%2Fossrdbms-aad.database.windows.net&client_id=$1&api-version=2019-08-01")"
  value="$(printf '%s' "$response" | sed -n 's/.*"access_token" *: *"\([^"]*\)".*/\1/p')"
  if [ -z "$value" ]; then echo "No database token." >&2; exit 1; fi
  printf '%s' "$value"
}

run() { psql --no-psqlrc --quiet --output /dev/null --set ON_ERROR_STOP=1 --single-transaction; }

principals() {
  for entry in $PRINCIPALS; do
    role="${entry%%=*}"
    object="${entry#*=}"
    case "$role" in *[!a-z_]*) echo "Invalid role name." >&2; return 1 ;; rystem_*) ;; *) echo "Invalid role name." >&2; return 1 ;; esac
    case "$object" in ''|*[!0-9a-fA-F-]*) echo "Invalid object ID." >&2; return 1 ;; esac
    cat <<SQL
SELECT pg_catalog.pgaadauth_create_principal_with_oid('$role', '$object', 'service', false, false)
  WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '$role');
DO \$\$ BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_catalog.pgaadauth_list_principals(false) WHERE rolname = '$role' AND objectid = '$object') THEN
    RAISE EXCEPTION 'Role $role exists but is not mapped to the identity of this installation';
  END IF;
END \$\$;
SQL
  done
  echo 'GRANT CONNECT, CREATE ON DATABASE rystem TO rystem_owner;'
}

case "${DATABASE_STEP:-}" in
  prepare)
    sql="$(principals)"
    PGPASSWORD="$(token "${ADMIN_CLIENT_ID:?}")"
    export PGPASSWORD
    printf '%s\n' "$sql" | PGUSER="${ADMIN_NAME:?}" PGDATABASE=postgres run
    PGPASSWORD="$(token "${OWNER_CLIENT_ID:?}")"
    echo 'CREATE SCHEMA IF NOT EXISTS rystem AUTHORIZATION rystem_owner;' | PGUSER=rystem_owner run
    ;;
  grant)
    PGPASSWORD="$(token "${OWNER_CLIENT_ID:?}")"
    export PGPASSWORD
    printf '%s\n' "${GRANT_SQL:?}" | PGUSER=rystem_owner run
    ;;
  *)
    echo "DATABASE_STEP must be prepare or grant." >&2
    exit 2
    ;;
esac
echo "Database step ${DATABASE_STEP} completed."
