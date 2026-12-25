#!/bin/sh
# Database roles for a password-authenticated server (local and test use). Entra token
# authentication (007 T007) is not implemented here.
#
#   provision.sh prepare   create or update the logins and the schema, before migration
#   provision.sh grant     apply exactly the grants of roles/*.sql, after every migration.
#                          RYSTEM_EMAIL_TEMPLATES=true adds optional/email_templates.sql; it must
#                          match EmailTemplates__Enabled, or the public API refuses to start.
#                          RYSTEM_INBOUND_MAIL=true adds optional/mx_mailboxes.sql; it must match
#                          Mx__Mode=Full, or the listener refuses to start.
#
# Connection: the usual PG* variables, as a database administrator. Passwords come from
# RYSTEM_OWNER_PASSWORD and <ROLE>_PASSWORD (prepare only), never from arguments.
set -eu
cd "$(dirname "$0")"
roles="$(for file in roles/*.sql; do basename "$file" .sql; done)"

run() { psql --no-psqlrc --quiet --set ON_ERROR_STOP=1 --single-transaction; }

case "${1:-}" in
  prepare)
    # Before the pipeline: an exit inside it would still let psql commit what it had received.
    for role in rystem_owner $roles; do
      variable="$(echo "$role" | tr '[:lower:]' '[:upper:]')_PASSWORD"
      eval "value=\${$variable:-}"
      if [ -z "$value" ]; then echo "Missing $variable." >&2; exit 1; fi
    done
    {
      # A failing statement would otherwise reach the server log with its password.
      echo "SET log_statement = 'none'; SET log_min_error_statement = 'panic';"
      for role in rystem_owner $roles; do
        variable="$(echo "$role" | tr '[:lower:]' '[:upper:]')_PASSWORD"
        printf '\\unset secret\n\\getenv secret %s\n' "$variable"
        printf "SELECT 'CREATE ROLE %s' WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '%s') \\\\gexec\n" "$role" "$role"
        printf "ALTER ROLE %s LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD :'secret';\n" "$role"
      done
      echo 'CREATE SCHEMA IF NOT EXISTS rystem AUTHORIZATION rystem_owner;'
      # Mail search (008). Managed servers must list pg_trgm among the allowed extensions.
      echo 'CREATE EXTENSION IF NOT EXISTS pg_trgm SCHEMA public;'
    } | run
    ;;
  grant)
    # Before the pipeline, for the same reason as above.
    case "${RYSTEM_EMAIL_TEMPLATES:-false}" in
      true|false) ;;
      *) echo "RYSTEM_EMAIL_TEMPLATES must be true or false." >&2; exit 1 ;;
    esac
    case "${RYSTEM_INBOUND_MAIL:-false}" in
      true|false) ;;
      *) echo "RYSTEM_INBOUND_MAIL must be true or false." >&2; exit 1 ;;
    esac
    {
      for role in $roles; do
        for kind in TABLES SEQUENCES FUNCTIONS; do echo "REVOKE ALL ON ALL $kind IN SCHEMA rystem FROM $role;"; done
        echo "REVOKE ALL ON SCHEMA rystem FROM $role;"
        cat "roles/$role.sql"
      done
      if [ "${RYSTEM_EMAIL_TEMPLATES:-false}" = true ]; then cat optional/email_templates.sql; fi
      if [ "${RYSTEM_INBOUND_MAIL:-false}" = true ]; then cat optional/mx_mailboxes.sql; fi
    } | run
    ;;
  *)
    echo "Usage: provision.sh prepare|grant" >&2
    exit 2
    ;;
esac
