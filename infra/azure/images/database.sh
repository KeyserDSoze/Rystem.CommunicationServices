#!/bin/sh
# One-shot database steps of the Azure installation, with Entra tokens over verified TLS.
#   DATABASE_STEP=prepare  create the database, map the workload identities to roles, create the schema
#   DATABASE_STEP=grant    apply the grants of deploy/database/roles after a migration
set -eu

# A token of one of the pod's workload identities. The assertion is sent from a private file, never on a command line.
token() {
  request="$(mktemp)"
  printf 'client_id=%s&scope=https%%3A%%2F%%2Fossrdbms-aad.database.windows.net%%2F.default&grant_type=client_credentials&client_assertion_type=urn%%3Aietf%%3Aparams%%3Aoauth%%3Aclient-assertion-type%%3Ajwt-bearer&client_assertion=%s' \
    "$1" "$(cat "${AZURE_FEDERATED_TOKEN_FILE:?}")" > "$request"
  authority="${AZURE_AUTHORITY_HOST:-https://login.microsoftonline.com/}"
  response="$(wget -q -O - --post-file="$request" "${authority%/}/${AZURE_TENANT_ID:?}/oauth2/v2.0/token")" || true
  rm -f "$request"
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
  -- The column names served differ from the documented ones, so both are read.
  IF NOT EXISTS (SELECT 1 FROM pg_catalog.pgaadauth_list_principals(false) AS p
      WHERE coalesce(to_jsonb(p) ->> 'rolname', to_jsonb(p) ->> 'rolename') = '$role'
        AND to_jsonb(p) ->> 'objectid' = '$object') THEN
    RAISE EXCEPTION 'Role $role exists but is not mapped to the identity of this installation';
  END IF;
END \$\$;
SQL
  done
  cat <<SQL
GRANT CONNECT, CREATE ON DATABASE rystem TO rystem_owner;
DO \$\$ BEGIN
  IF NOT has_database_privilege('rystem_owner', 'rystem', 'CREATE') THEN
    RAISE EXCEPTION 'The database rystem belongs to another role; drop it while empty and run again';
  END IF;
END \$\$;
SQL
}

case "${DATABASE_STEP:-}" in
  prepare)
    sql="$(principals)"
    PGPASSWORD="$(token "${ADMIN_CLIENT_ID:?}")"
    export PGPASSWORD
    # Created here so that the administrator owns it and can grant on it. Not allowed in a transaction.
    printf '%s\n' "SELECT 'CREATE DATABASE rystem' WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'rystem') \\gexec" |
      PGUSER="${ADMIN_NAME:?}" PGDATABASE=postgres psql --no-psqlrc --quiet --output /dev/null --set ON_ERROR_STOP=1
    printf '%s\n' "$sql" | PGUSER="${ADMIN_NAME:?}" PGDATABASE=postgres run
    # Mail search (008). The schema owner may not create extensions; the server must allow this one.
    echo 'CREATE EXTENSION IF NOT EXISTS pg_trgm SCHEMA public;' | PGUSER="${ADMIN_NAME:?}" PGDATABASE=rystem run
    PGPASSWORD="$(token "${OWNER_CLIENT_ID:?}")"
    # A database migrated before the extension was there has no search index yet.
    PGUSER=rystem_owner run <<'SQL'
CREATE SCHEMA IF NOT EXISTS rystem AUTHORIZATION rystem_owner;
DO $$ BEGIN
  IF to_regclass('rystem.mail_search_text') IS NOT NULL THEN
    CREATE INDEX IF NOT EXISTS mail_search_trigram ON rystem.mail_search_text USING gin (body public.gin_trgm_ops);
  END IF;
END $$;
SQL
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
