# Restricted database runtime (#20)

## 1. Initialize offline

Use a dedicated application database/schema and its non-superuser schema owner. Supply these values via secret configuration for an isolated initialization process (not the serving host):

- ConnectionStrings__Postgres: migration/owner connection with explicit Search Path.
- Administration__InitializeOnly=true
- Administration__InitialPassword: unique generated initial secret, 20–128 characters (first initialization only).

Run the application executable or dotnet run --project src/backend/Applications --no-launch-profile. The initialization process migrates to the schema version of the build, initializes the bootstrap account if absent, and exits without opening an HTTP listener. Do not reuse the owner's credentials in the HTTP host. Subsequent migrations use the same offline mode; existing bootstrap credentials are not overwritten.

## 2. Grant the runtime roles

`deploy/database/provision.sh` does this for password-authenticated local and test servers: `prepare` creates the logins and the schema before initialization, `grant` applies exactly `deploy/database/roles/*.sql` after it (and `deploy/database/optional/email_templates.sql` when `RYSTEM_EMAIL_TEMPLATES=true`). It assumes the schema `rystem` and the role names of those files, is used by the [local stack](getting-started.md#try-it-on-your-machine) and does not support Entra token authentication. Keep the files in step with the grants described here.

Create two distinct LOGIN roles without SUPERUSER, BYPASSRLS, CREATEROLE, CREATEDB, ownership or owner membership, with separate generated secrets. Example names below assume a dedicated schema rystem. Substitute your actual identifiers. The EXECUTE-only role must have no direct table/column grants. Use explicit function signatures rather than granting execution of arbitrary future functions.

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_auth, rystem_tenant;
GRANT EXECUTE ON FUNCTION rystem.rystem_schema_version(),
    rystem.rystem_find_bootstrap(),
    rystem.rystem_find_username(uuid, text),
    rystem.rystem_find_administrator(uuid, uuid),
    rystem.rystem_replace_password(uuid, uuid, bigint, text),
    rystem.rystem_reserve_attempt(text),
    rystem.rystem_create_session(bytea, uuid, uuid, bigint, boolean),
    rystem.rystem_find_session(bytea),
    rystem.rystem_revoke_session(bytea),
    rystem.rystem_provision(uuid, uuid, bigint, uuid, uuid, text, text, text),
    rystem.rystem_list_organizations(uuid, uuid, bigint, uuid, integer),
    rystem.rystem_set_organization_active(uuid, uuid, bigint, uuid, boolean),
    rystem.rystem_find_device(uuid, uuid, bytea[]),
    rystem.rystem_remember_device(bytea, uuid, uuid, bigint, bytea),
    rystem.rystem_reset_password(uuid, uuid, bigint, uuid, text),
    rystem.rystem_mfa_read(uuid, uuid),
    rystem.rystem_mfa_start(uuid, uuid, bigint, bytea),
    rystem.rystem_mfa_confirm(uuid, uuid, bigint, bytea, bigint, bytea[]),
    rystem.rystem_mfa_use_step(uuid, uuid, bytea, bigint),
    rystem.rystem_mfa_use_recovery(uuid, uuid, bytea),
    rystem.rystem_mfa_failed(uuid, uuid),
    rystem.rystem_mfa_recovery_codes(uuid, uuid, bigint, bytea[]),
    rystem.rystem_platform_transport_policy_read(uuid, uuid, bigint, uuid),
    rystem.rystem_platform_transport_policy_save(uuid, uuid, bigint, uuid, boolean, boolean, boolean, bigint),
    rystem.rystem_platform_relay_read(uuid, uuid, bigint),
    rystem.rystem_platform_relay_save(uuid, uuid, bigint, text, integer, smallint, text, bytea, text, smallint, bigint),
    rystem.rystem_platform_relay_secret(uuid, uuid, bigint),
    rystem.rystem_platform_relay_test_reserve(uuid, uuid, bigint),
    rystem.rystem_platform_dns_grant_list(uuid, uuid, bigint),
    rystem.rystem_platform_dns_grant_create(uuid, uuid, bigint, uuid, uuid, text, text),
    rystem.rystem_platform_dns_grant_revoke(uuid, uuid, bigint, uuid)
TO rystem_auth;

GRANT SELECT, UPDATE(name) ON rystem.tenants TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(enabled, version) ON rystem.administrators TO rystem_tenant;
GRANT SELECT, DELETE ON rystem.admin_sessions TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.administrator_audit TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.organization_audit TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(claimed, verified_until, verification_version, enabled, retired, next_check_at, lease_id, lease_until) ON rystem.email_domains TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_domain_audit TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(started_at, attempts) ON rystem.email_domain_query_windows TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(relay_host, spf_include, updated_at) ON rystem.email_dns_domain_settings TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(status, last_check, checked_at, revoked_at, secret_key_id, secret_envelope)
    ON rystem.email_dns_connections TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_dns_consents, rystem.email_dns_audit TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(started_at, calls) ON rystem.email_dns_provider_budget TO rystem_tenant;
GRANT SELECT ON rystem.email_dns_zone_grants, rystem.email_dns_owned_values TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_dns_plans TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(state, completed_at) ON rystem.email_dns_operations TO rystem_tenant;
GRANT EXECUTE ON FUNCTION rystem.rystem_dns_reserve_manual() TO rystem_tenant;
GRANT EXECUTE ON FUNCTION rystem.rystem_readiness(uuid, uuid, bigint) TO rystem_tenant;
GRANT EXECUTE ON FUNCTION
    rystem.rystem_transport_read(uuid, uuid, bigint),
    rystem.rystem_transport_save(uuid, uuid, bigint, smallint, text, integer, smallint, text, bytea, text, smallint, integer, bigint),
    rystem.rystem_transport_secret(uuid, uuid, bigint),
    rystem.rystem_transport_selection(uuid),
    rystem.rystem_transport_test_reserve(uuid, uuid, bigint)
TO rystem_tenant;
```

Ensure neither role has CREATE on the schema or inherited elevated privileges. The tenant role must not execute rystem functions except the explicitly granted rystem_dns_reserve_manual() (schema 13), rystem_readiness (schema 46), the transport functions (schema 47) and the API-key and suppression functions of the sections below. Review PUBLIC privileges, role memberships and CONNECT privileges. The migration revokes PUBLIC execution for its restricted functions.

`rystem_mx` (schema 62, `deploy/database/roles/rystem_mx.sql`) is the login of the [bounce listener](bounce-listener.md), which faces the Internet. It has `USAGE` on the schema and `EXECUTE` on `rystem_feedback_accepts(text)`, `rystem_feedback_record(uuid,text,text,boolean,integer)` and, since schema 74, `rystem_feedback_complaint_policy()` and `rystem_feedback_complaint(uuid,text,uuid,text,text[],text,text)` ([spam complaints](spam-complaints.md)), nothing else and no table; the listener refuses to start with more or less. `provision.sh` needs `RYSTEM_MX_PASSWORD`.

## 3. Start the HTTP host

Set the environment to Production (not Development/Testing). Set ConnectionStrings__Postgres to the auth role and ConnectionStrings__PostgresTenant to the tenant role, both pointing to the same actual database and trusted schema. Remove Administration__InitialPassword and Administration__InitializeOnly from runtime configuration. HTTPS is required. Startup validates the database configuration and existing bootstrap account; it does not migrate or create accounts.

CI exercises login, password replacement, tenant provisioning, membership, logout, denied direct table access and denied function execution by the tenant role with actual non-owner PostgreSQL logins. The functions rely on the trusted backend for authentication and authorization inputs; this is not protection against arbitrary calls with stolen runtime credentials. Full production release still requires #21 and deployment hardening (#7/#9/#10).

Schema 7 preserves the existing runtime function signatures and grants. On upgrade grant INSERT on organization_audit to the tenant role for transactional rename audit. See docs/administration-audit.md.

Schema 8 adds two platform lifecycle functions; explicitly grant both only to the auth role. See [organization lifecycle](organization-lifecycle.md).

Schema 9 adds email_domains and email_domain_audit with RLS. Grant only the documented tenant permissions, not auth-role table grants. See docs/email-domains.md.

Schema 10 adds domain lifecycle columns and a restrictive UPDATE policy for retired identities. Grant UPDATE on enabled and retired to the tenant role; do not grant DELETE. See ADR 0012.

Schema 11 adds one RLS-protected DNS verification window per tenant. Grant the documented SELECT/INSERT/column UPDATE permissions only to the tenant role. See ADR 0013.

## 4. Optional DNS refresh worker (schema 12)

Create a third LOGIN role rystem_dns_worker with a separate generated password and no SUPERUSER, BYPASSRLS, CREATEROLE, CREATEDB, ownership, memberships or direct table grants. Use the same database/schema as the serving roles. Grant only:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_dns_worker;
GRANT EXECUTE ON FUNCTION rystem.rystem_dns_claim(),
    rystem.rystem_dns_complete(uuid, uuid, uuid, bigint, integer)
TO rystem_dns_worker;
```

Do not grant either function or the lifecycle trigger function to auth or tenant roles. Grant the additional next_check_at, lease_id, lease_until column UPDATE permissions on email_domains to the tenant role for manual invalidation. Do not use blanket EXECUTE grants. Set EmailDns__RefreshEnabled=true and ConnectionStrings__PostgresDnsWorker in the serving process only if the optional worker is enabled. Startup validates the worker role; disabled by default. No owner credential fallback. Public-zone policy and deployment DNS trust remain #35.

Production HTTP startup also requires EmailDns__ResolverAddress (operator-selected numeric resolver; EmailDns__ResolverPort defaults to 53). Optional EmailDns__RequireAuthenticatedData=true requires AD from the trusted recursive resolver. Offline initialization and health-only mode do not require DNS. See ADR 0015 and docs/email-domains.md.

## 5. Shared DNS budget (schema 13)

Upgrade offline before serving. Grant EXECUTE on rystem.rystem_dns_reserve_manual() only to the scoped tenant role as shown above. Do not grant the internal rystem_dns_reserve_budget(boolean) function to any runtime role, and do not grant any direct permissions on email_dns_global_budget. The existing worker function signatures and grants are unchanged. The auth role continues to have no DNS function privileges. Startup validates the new restrictions. See ADR 0017.

## 6. Pending DKIM keys (schema 14)

Upgrade offline. The tenant role can insert encrypted material but can only select public columns; no UPDATE/DELETE/TRUNCATE on keys. Auth and DNS worker get no new grants.

```sql
GRANT SELECT(tenant_id,domain_id,id,public_key,created_at), INSERT ON rystem.email_dkim_keys TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_dkim_audit TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(started_at,attempts) ON rystem.email_dkim_creation_windows TO rystem_tenant;
```

Do not grant SELECT on envelope or wrapping_key_id, or blanket SELECT on email_dkim_keys. The startup guard rejects those grants and key mutation permissions. No signing role in this increment. EmailDkim__Enabled defaults false; when enabled, supply the versioned identifier and 32-byte random KEK through trusted secret configuration, see docs/dkim-keys.md. No KEK required for offline migration or health-only mode.

## 7. DKIM publication verification (schema 15)

Upgrade offline. Remove the old table-level INSERT privilege on email_dkim_keys and grant only the original creation columns. Allow updates only to the publication proof fields, never to the immutable identity, public key, envelope or wrapping key ID.

```sql
REVOKE INSERT ON rystem.email_dkim_keys FROM rystem_tenant;
GRANT INSERT(tenant_id,domain_id,id,public_key,wrapping_key_id,envelope) ON rystem.email_dkim_keys TO rystem_tenant;
GRANT SELECT(publication_version,publication_verified_until,publication_domain_version),
    UPDATE(publication_version,publication_verified_until,publication_domain_version)
    ON rystem.email_dkim_keys TO rystem_tenant;
```

All prior public metadata SELECT grants remain. No new grants to auth or DNS worker. The tenant role must not have table-wide UPDATE/INSERT or column INSERT on publication fields. Recheck inherited grants. The startup guard rejects private reads, immutable field updates and insertion of proof fields. The trusted runtime role is not a boundary against arbitrary SQL from a compromised backend.

## 8. DKIM lifecycle (schema 16)

Upgrade offline. Add only the lifecycle state column to the existing public metadata reads and scoped updates:

```sql
GRANT SELECT(lifecycle_state), UPDATE(lifecycle_state) ON rystem.email_dkim_keys TO rystem_tenant;
```

No INSERT privilege on lifecycle_state, no new private-key reads, no new auth or DNS worker grants. The database enforces at most one active key per tenant/domain and a trigger prevents backward lifecycle transitions. Startup guard continues to reject table-wide writes and immutable-column updates. The trusted runtime must enforce actor, domain, publication and audit contracts; the trigger alone does not establish authorization. See ADR 0025.

## 9. Restricted DKIM signing capability (schema 17)

Offline migration installs two security-definer functions. Only the future dedicated signing process receives credentials for a distinct, non-owner role with no memberships, schema CREATE, table/column grants or other schema function grants. Example grants, after provisioning the login securely:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_signing;
GRANT EXECUTE ON FUNCTION rystem.rystem_dkim_signing_snapshot(uuid,uuid),
    rystem.rystem_dkim_signing_current(uuid,uuid,uuid,bigint,bigint) TO rystem_signing;
```

Do not grant either function to authentication, tenant or DNS worker roles. Validation is required before using the internal store; it rejects excess privileges and mismatched schema/database. No runtime configuration/registration yet. This role is cross-tenant trusted infrastructure, not an end-user identity. No new table grants or data tables. See ADR 0027 and docs/dkim-signing.md.

## 10. Active DKIM selector refresh (schema 18)

Upgrade offline, then add two grants to the existing DNS worker role, retaining its original two domain refresh grants:

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_dns_dkim_claim(),
    rystem.rystem_dns_dkim_complete(uuid,uuid,uuid,bigint,bigint,integer) TO rystem_dns_worker;
```

The worker guard now requires exactly four functions even when only domain refresh is enabled. No direct table or column permissions, no signing functions. Auth and tenant roles receive no new grants. New refresh scheduling/lease columns are worker-managed; never grant tenant INSERT/UPDATE on them. Enable selector refresh with both existing opt-in flags; deployment trust remains #44.

### Schema 19: managed sender persistence (#64)

Run offline migration before starting upgraded runtime. Add only the following grants for the tenant role; no grants for auth, DNS or signing roles. No sender HTTP API yet.

```sql
GRANT SELECT, INSERT(tenant_id,id,domain_id,address), UPDATE(enabled,version) ON rystem.email_senders TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_sender_audit TO rystem_tenant;
```

Schema 40 adds column grants on `email_senders`; see its section below.

Do not grant table-wide INSERT/UPDATE, identity column updates, audit updates/deletes or sender deletion. Existing tenant/domain locking grants remain required. See ADR 0030.

### Schema 20: sender groups (#65)

Apply offline migration and grant only to the scoped tenant role:

```sql
GRANT SELECT, INSERT(tenant_id,id,name), UPDATE(enabled,version) ON rystem.email_sender_groups TO rystem_tenant;
GRANT SELECT, INSERT, DELETE ON rystem.email_sender_group_members TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_sender_group_audit TO rystem_tenant;
```

No grants to auth, signing or DNS roles; no group deletion or audit mutation grants. See ADR 0031.

### Schema 21: API key issuance and metadata (#68)

Apply offline migration; add these grants only to the scoped tenant role. The digest column must not be readable and there must be no direct table/column write grants. The issuance function is the sole atomic write path; the owner is not a runtime role. No grants to auth, DNS or signing roles.

```sql
GRANT SELECT(tenant_id,id,name,created_at,expires_at) ON rystem.email_api_keys TO rystem_tenant;
GRANT SELECT ON rystem.email_api_key_grants,rystem.email_api_key_audit TO rystem_tenant;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_issue(uuid,uuid,bigint,uuid,text,bytea,integer,uuid[],uuid[]) TO rystem_tenant;
```

No HTTP issuance or key lookup is registered yet. The future dedicated authentication role must not receive the administrative issuance capability. See ADR 0034.

### Schema 22: API key rotation and revocation (#69)

Apply offline migration and extend only the scoped tenant role grants:

```sql
GRANT SELECT(revoked_at,replaced_by) ON rystem.email_api_keys TO rystem_tenant;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_revoke(uuid,uuid,bigint,uuid) TO rystem_tenant;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_rotate(uuid,uuid,bigint,uuid,uuid,bytea,integer) TO rystem_tenant;
```

Existing issuance grants remain. No direct writes or digest reads. Auth/DNS/signing roles must not execute these functions. See ADR 0035.

### Schema 23: dedicated API key authentication (#70)

Apply offline migration. Create a separate non-owner login role with no membership, elevated attributes, table/column grants or schema CREATE; use the same schema/search_path as the other roles. Only grant:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_api_key_auth;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_auth_lookup(uuid),rystem.rystem_api_key_auth_current(uuid,uuid) TO rystem_api_key_auth;
```

No grants to administrative, DNS or signing roles; no grants on email_api_key_auth_budget. Internal capability only, not host-registered. See ADR 0036. A shared fixed-window 600 attempts/minute cap includes all lookup requests; not an ingress or per-tenant rate limit. Protect credential parameter/digest logging and keep the role connection secret isolated.

### Schema 24: current API key send authorization (#71)

Apply offline migration. The separate send authorization role is non-owner, no memberships, no direct table/column grants, no elevated attributes and no schema CREATE. Do not share the authentication, admin, tenant or signing roles. Grant only:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_api_key_send;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_send_snapshot(uuid,uuid,uuid),rystem.rystem_api_key_send_current(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) TO rystem_api_key_send;
```

No execute on the tenant epoch trigger function, no tenant active/lifecycle_version direct updates by scoped runtime. The snapshot/current functions do not expose credentials or DKIM material. Internal use only; no host registration. See ADR 0037.

### Schema 25: distributed send admission (#72)

Apply offline migration. The separate quota role has no direct table/column grants, memberships, elevated rights or schema CREATE. Grant only:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_send_admission;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_send_reserve(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint) TO rystem_send_admission;
```

No direct privileges on email_send_tenant_budget or email_send_key_budget. Fixed-window initial limits: 200 reservations/minute per tenant and 60/minute per key. No host registration, public send or durable enqueue integration yet. See ADR 0038.

### API key administration HTTP (#73)

Schema 25 unchanged. The admin host now uses the schema 21/22 scoped metadata and issue/rotate/revoke grants. Do not grant digest reads or public API-key authentication/send functions to admin roles. See docs/api-key-administration.md and ADR 0039.

### Schema 26: bounded API-key ingress admission (#74)

Apply offline migration. The separate ingress role is non-owner with no memberships, elevated privileges, schema CREATE, table/column grants or other schema function grants. Grant only:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_api_key_ingress;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_ingress_reserve(integer) TO rystem_api_key_ingress;
```

No direct privileges on email_api_key_ingress_budget. 30 attempts/minute per hashed peer bucket (4096 buckets plus unknown); authentication retains its global budget. The helper requires HTTPS and reads only the server-established remote peer, never forwarding headers itself. No public registration. Deployment must configure trusted ingress, TLS, peer propagation and upstream resource limits before public exposure. See ADR 0040.

### Schema 27+: atomic outbox enqueue (#76, updated by schemas 39 and 67)

Apply offline migration. The separate enqueue role has no direct table/column grants, memberships, elevated rights or schema CREATE. Grant only:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_outbox_enqueue;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],smallint,text,text,bytea),
    rystem.rystem_api_key_unsubscribe_base(), rystem.rystem_api_key_unsubscribe(bytea) TO rystem_outbox_enqueue;
```

The last two functions serve hosted unsubscribe links: the public address they point to, and the one-click click.

No direct privileges on email_outbox, no separate quota function grant to enqueue role. Do not separately reserve quota before enqueue. Message payload is stored as plaintext in PostgreSQL; secure storage, backups, logs, retention and worker access are release gates. No public registration. See ADR 0042.

### Schema 28+: outbox worker lifecycle (#77, updated by schema 39)

Apply offline migration. The dedicated worker role has no direct table/column grants, memberships, elevated rights or schema CREATE. Grant only:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_outbox_worker;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_worker_claim(),
    rystem.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid),
    rystem.rystem_api_key_outbox_worker_complete(uuid,uuid,uuid,integer) TO rystem_outbox_worker;
```

This cross-tenant trusted worker capability exposes only claimed payload. No direct grants, enqueue/auth/signing/SMTP capability, or host registration. Do not log lease tokens, payload, fingerprint or SQL parameters. See ADR 0043.

The worker functions of this and the later sections up to schema 41 were replaced by [schema 48](#schema-47-and-48-relay-delivery-adr-0261); grant only those of schema 48.

### Schema 29: recipient suppression (#78)

Apply offline migration. Grant only to scoped tenant role:

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_suppression_add(uuid,uuid,bigint,text),rystem.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer) TO rystem_tenant;
```

No direct privileges on email_recipient_suppressions. Enqueue and worker existing function grants unchanged. Suppression records are personal data; protect storage/backups and never log addresses. No public admin HTTP or removal/bounce ingestion yet. See ADR 0044.

### Schema 30: outbox status metadata (#79)

Apply offline migration. The separate status role has no direct table/column grants, memberships, elevated privileges or schema CREATE. Grant only:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_outbox_status;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_status(uuid,uuid,uuid) TO rystem_outbox_status;
```

Only metadata of an exact message owned by a currently active credential is returned; the role is trusted infrastructure, not an external identity. No payload, digest, lease or recipient access. No public registration. See ADR 0045.

### Schema 31: trusted recipient bounce feedback (#80)

Apply offline migration. The dedicated feedback role must have no direct table/column grants, memberships, elevated privileges or schema CREATE. Grant only:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_bounce_feedback;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_bounce_record(uuid,uuid,text,integer) TO rystem_bounce_feedback;
-- Required again: status return shape changed and function was recreated.
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_status(uuid,uuid,uuid) TO rystem_outbox_status;
```

No direct privileges on email_recipient_bounces or email_bounce_holds. Existing tenant suppression add/list grants remain. A hard bounce at suppression capacity records feedback and places a persistent tenant send hold, no automatic release. No public feedback ingress, DSN parser or SMTP registration. See ADR 0046.

### Schema 32: outbox retention (#81)

Apply offline migration. The separate maintenance role must have no direct table/column grants, memberships, elevated privileges or schema CREATE. Grant only:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_outbox_retention;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_retention() TO rystem_outbox_retention;
```

Each invocation processes at most 100 terminal messages in one tenant. At 720 hours from completion, null recipients/subject and both body alternatives; at 2160 hours delete the row and cascade bounce outcomes. No caller-supplied cutoff. No hosted scheduler yet; run bounded maintenance and monitor backlog before production. Logical deletion is not secure physical erasure from WAL, snapshots or backups. See ADR 0047.

### Suppression administration HTTP (#82)

Schema 32 unchanged. The admin host uses the schema 29 suppression add/list execute grants on the scoped tenant role; no direct suppression table privileges. See docs/recipient-suppression-administration.md and ADR 0048.

### Schema 33: audited manual suppression release (#83)

Offline migration recreates the list function; regrant it and add release to the scoped tenant role only:

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_suppression_list(uuid,uuid,bigint,text,integer),
    rystem.rystem_api_key_suppression_release(uuid,uuid,bigint,text,uuid,text) TO rystem_tenant;
```

No direct privileges on email_suppression_release_audit. Audit contains personal addresses; protect storage/backups and define retention before production. Existing exclusions and hard bounce exclusions are not releasable; overflow holds remain blocked pending reconciliation. See ADR 0049.

### Schema 34: overflow bounce evidence and hold reconciliation (#84)

Grant only the following additional functions to the scoped tenant role:

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_bounce_hold_status(uuid,uuid,bigint),
    rystem.rystem_api_key_bounce_hold_reconcile(uuid,uuid,bigint,uuid) TO rystem_tenant;
```

No direct privileges on email_bounce_overflow or email_bounce_hold_audit. Existing bounce-record execute grant remains unchanged. Overflow evidence is personal data independent of outbox retention; protect storage/backups and never log addresses. Incomplete legacy or overflow-cap holds cannot be released. See ADR 0050.

### Hosted outbox retention (#85)

Schema 34 unchanged. Enable only after provisioning the schema 32 retention role:

```text
EmailOutbox__RetentionEnabled=true
ConnectionStrings__PostgresOutboxRetention=<dedicated secret connection string>
```

On a combined host serving the public API it is enabled by default ([Schema 41](#schema-41-outbox-capacity-and-worker-defaults-adr-0254)); elsewhere it is disabled by default. No connection resolution while disabled. Enabled requires initialized administration and validates the distinct execute-only role before startup. Do not reuse owner, runtime or tenant credentials. One cycle immediately and then 60 seconds after completion/failure, up to 10 batches of 100, cooperative 30-second per-batch cancellation. Multiple instances use existing DB locks. Logs contain aggregate counts or generic warnings. Monitor lag, health of maintenance and backup lifecycle; no deployment secret defaults. See ADR 0051.

### Schema 35: DKIM revision handoff fence (#90)

Offline migration drops the unsigned three-argument begin function. Grant `EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_worker_begin(uuid,uuid,uuid,uuid,bigint,bigint)` only to rystem_outbox_worker. Existing claim/complete and dedicated signing role grants remain. No direct key grants. Worker guard requires new arity; see ADR 0056.

### Hosted SMTP dispatch (#92)

Schema 35 unchanged. Explicitly enable only after provisioning worker/signing execute-only roles, DKIM secret, trusted TLS relay, DNS refresh and retention operations:

```text
EmailOutbox__DispatchEnabled=true
EmailDkim__Enabled=true
EmailDkim__WrappingKeyId=<configured identifier>
EmailDkim__WrappingKeyBase64=<secret 32-byte key encoded as base64>
ConnectionStrings__PostgresOutboxWorker=<dedicated worker connection>
ConnectionStrings__PostgresDkimSigning=<dedicated signing connection>
EmailSmtp__Host=<trusted relay hostname>
EmailSmtp__Port=<explicit port>
EmailSmtp__Tls=StartTls
```

ImplicitTls is the only alternative TLS mode. Username/Password are optional paired secret settings. The distinct roles must have only their schema 48 worker / schema 17 signing execute grants; no table access. Disabled by default; nothing of a message is offered to a relay before the confirmed handoff (the connection, TLS and authentication come first). `EmailOutbox__DispatchConcurrency` dispatches at once per instance (default 8), at most `EmailOutbox__DispatchPerOrganization` (default 2) of one organization, each with 1s active / 5s idle / 30s recovery delay (ADR 0282). See ADR 0058 and ADR 0261. With a relay credential key configured, the `EmailSmtp` settings are optional because every relay can be saved in the portal.

### Schema 36: feedback correlation (#95)

Regrant worker execute on the recreated six-argument `rystem_api_key_outbox_worker_begin(uuid,uuid,uuid,uuid,bigint,bigint)` (now returns UUID or NULL). Dedicated feedback resolver role may execute only `rystem_api_key_feedback_resolve(uuid)`; no table access, no host registration yet. Tokens are internal sensitive correlation metadata, cleared with payload. Never log or expose them in status. See ADR 0061.

### Optional SMTP DSN mode (#96)

Set `EmailSmtp__DsnReturnPath` only to a canonical operator-controlled mailbox after relay/collector provisioning. Unset retains existing SMTP behavior. Enabled requires durable token and DSN extension after TLS/auth; no fallback. See ADR 0062 and delivery-status-notifications.md.

### Private local DSN intake (#99)

Linux only, disabled by default. Provision dedicated resolver/bounce roles (schema 36/31, execute-only) and an existing private mode-0700 directory with trusted owner and ancestors. Explicit settings:

```text
EmailDsn__IntakeEnabled=true
EmailDsn__CollectorId=<configured identity>
EmailDsn__AttestationKeyBase64=<independent secret 32-byte key>
EmailDsn__SocketDirectory=<absolute private directory>
ConnectionStrings__PostgresFeedbackCorrelation=<dedicated resolver connection>
ConnectionStrings__PostgresRecipientBounce=<dedicated bounce connection>
```

Only resolver function rystem_api_key_feedback_resolve(uuid) and bounce function rystem_api_key_bounce_record(uuid,uuid,text,integer) in separate roles. No public HTTP endpoint, same service UID local socket only. See ADR 0065. Actual Postfix collector and durable retry/quarantine remain pending.

### Schema 37: hard-bounce metadata invariant (#101)

Offline migration repairs inconsistent hard suppression release flags and enforces a CHECK; fresh hard inserts explicitly set false. Existing bounce function signature/grants unchanged; manual default unchanged. See ADR 0067.

### Opt-in public email API (#145, #146)

After provisioning and granting the restricted capability roles for the current schema, explicitly configure:

```text
EmailPublicApi__Enabled=true
ConnectionStrings__PostgresApiKeyIngress=<dedicated ingress connection>
ConnectionStrings__PostgresApiKeyAuthentication=<dedicated authentication connection>
ConnectionStrings__PostgresApiKeySendAuthorization=<dedicated authorization connection>
ConnectionStrings__PostgresEmailOutbox=<dedicated enqueue connection>
ConnectionStrings__PostgresOutboxStatus=<dedicated status connection>
```

The host validates each role before mapping public routes, no fallback to owner/admin/tenant roles, no independent quota reservation before enqueue. See [public email API](public-email-api.md) and [container deployment](container-deployment.md). Do not expose HTTP without established trusted HTTPS.

### Schema 38: HTML outbox content (ADR 0251)

The migration adds `html_body`, preserves v1 for text-only fingerprints, adds v2 for HTML-bearing submissions, and returns both alternatives from the worker claim. Because PostgreSQL cannot alter the worker claim table return type in place, schema 38 drops and recreates that function; it also replaces the enqueue function with an 18-argument signature. Re-grant both restricted capabilities after migration:

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_enqueue(
    uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer)
    TO rystem_outbox_enqueue;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_worker_claim() TO rystem_outbox_worker;
```

Do not grant direct table access. Existing text-only clients and the retention horizon remain unchanged. HTML is opaque content and must not be rendered as trusted administrative UI. Attachments are not implemented by this migration. Schema 39 replaces the enqueue signature shown here.

### Schema 39: Cc, Bcc and Reply-To (ADR 0253)

Upgrade offline: stop every application and worker process (mixed old and new processes are not supported), run the initialization of section 1, grant the two recreated functions again, then start the processes together. Until the grants are applied, startup role validation fails.

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_enqueue(
    uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[])
    TO rystem_outbox_enqueue;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_worker_claim() TO rystem_outbox_worker;
```

The migration adds `to_count`, `cc_count` and `reply_to` to `email_outbox`, accepts fingerprint version 3 and keeps every envelope recipient in `recipients`. Existing rows are not rewritten. The retention function is replaced in place, keeps its grant and now also clears `reply_to`. Existing begin, complete, status, bounce, suppression and feedback grants are unchanged, and no table privileges are added. Reply-To and recipient addresses are personal data.

### Schema 40: sender display name (ADR 0253)

Upgrade offline: stop every application and worker process (mixed old and new processes are not supported), run the initialization of section 1, apply these grants, then start the processes together.

```sql
GRANT INSERT(display_name), UPDATE(display_name,profile_version) ON rystem.email_senders TO rystem_tenant;
GRANT EXECUTE ON FUNCTION rystem.rystem_api_key_outbox_worker_claim() TO rystem_outbox_worker;
```

Without the first grant, startup validation refuses a tenant role that can already create or enable senders; without the second, the worker refuses to start. The worker claim function is dropped and recreated because it returns one more column. The enqueue and retention functions keep their signatures and grants; enqueue now copies the sender's current name and retention clears it. The migration adds `display_name` and `profile_version` to `email_senders`, `from_display_name` to `email_outbox` and the audit action `sender.display_name_changed`. Existing senders and queued messages have no name. A display name can be personal data.

### Schema 41: outbox capacity and worker defaults (ADR 0254)

Upgrade offline: stop every application and worker process, run the initialization of section 1, then start the processes. No new grant: the enqueue function keeps its signature. The migration adds the partial index `email_outbox_unfinished` and counts only `pending`, `leased` and `handing_off` messages against the limit of 10,000 per tenant.

**A combined host serving the public API now runs retention and DNS refresh unless told otherwise** (`HostRuntime__Profile` unset or `Combined`, and `EmailPublicApi__Enabled=true`). Before upgrading such a host:

- **Data erasure**: the first retention run erases the content of messages finished more than 30 days ago and deletes rows finished more than 90 days ago, together with their bounce outcomes. It cannot be undone. Take a backup and tell the owners of the data.
- Provision the retention role (schema 32) and the DNS worker role (with its four functions), and set `ConnectionStrings__PostgresOutboxRetention`, `ConnectionStrings__PostgresDnsWorker` and `EmailDns__ResolverAddress`. A missing one stops startup with its name. DKIM publication refresh is on too and needs no extra role.
- To opt out, set `EmailOutbox__RetentionEnabled=false` or `EmailDns__RefreshEnabled=false` explicitly. The host logs a warning. Without refresh, domain and DKIM proofs expire after 24 hours and sending stops.

Split profiles keep their explicit flags, and hosts without the public API are unchanged.

### Schema 42: authorization epoch for the send fence (ADR 0255)

Upgrade offline: stop every application and worker process, run the initialization of section 1, then start the processes. No new grant: the replaced functions keep their signatures. The migration adds `authorization_version` and `dkim_proof_floor` to `email_domains`, both maintained by the database. Do not grant the tenant role `UPDATE` on them (never grant table-wide `UPDATE` on `email_domains`); startup validation refuses such a role. Messages already queued keep the outcome they would have had.

### Schema 43: known browsers and sign-in limits (ADR 0256)

Upgrade offline: stop every application and worker process, run the initialization of section 1, grant the two new functions to the auth role only, then start the processes. Startup refuses an auth role without them.

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_find_device(uuid, uuid, bytea[]),
    rystem.rystem_remember_device(bytea, uuid, uuid, bigint, bytea)
TO rystem_auth;
```

Neither runtime role receives a grant on the new table `admin_devices`. Behind the admin NGINX also set `Administration__TrustedProxyAddress` to its one address and copy the updated `admin-proxy.conf` ([security](security.md#administrator-sign-in-specification-012)).

### Schema 44: password reset and offline recovery (ADR 0257)

Upgrade offline as above, then grant the reset function to the auth role only:

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_reset_password(uuid, uuid, bigint, uuid, text) TO rystem_auth;
```

Grant `rystem_recover_administrator` to **no** role: it belongs to the schema owner and [offline recovery](administrator-recovery.md), and startup refuses an auth role that can execute it. The migration also allows the audit actions `administrator.password_reset` and `administrator.recovered`.

### Schema 45: second factor (ADR 0258)

Upgrade offline as above. `rystem_create_session` changed its signature, so its old grant is gone with it. Grant to the auth role only, then start the processes:

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_create_session(bytea, uuid, uuid, bigint, boolean),
    rystem.rystem_find_session(bytea),
    rystem.rystem_mfa_read(uuid, uuid),
    rystem.rystem_mfa_start(uuid, uuid, bigint, bytea),
    rystem.rystem_mfa_confirm(uuid, uuid, bigint, bytea, bigint, bytea[]),
    rystem.rystem_mfa_use_step(uuid, uuid, bytea, bigint),
    rystem.rystem_mfa_use_recovery(uuid, uuid, bytea),
    rystem.rystem_mfa_failed(uuid, uuid),
    rystem.rystem_mfa_recovery_codes(uuid, uuid, bigint, bytea[])
TO rystem_auth;
```

`rystem_find_session` also gained a result column and must be granted again. Startup refuses an auth role without these grants. Neither runtime role receives a grant on `admin_mfa` or `admin_recovery_codes`.

Before starting: keep the Data Protection key ring persistent ([security](security.md#administrator-sign-in-specification-012)), copy the updated `admin-nginx.conf`, and tell administrators that each one enrols an authenticator app at the next sign-in. Sessions open before the upgrade become restricted.

### Schema 46: send readiness (ADR 0259)

Upgrade offline as above, then grant the readiness function to the tenant role only:

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_readiness(uuid, uuid, bigint) TO rystem_tenant;
```

Startup refuses a tenant role without it, and an auth role with it. The function answers [send readiness](admin-api.md#send-readiness): flags, times, a queue count and one sender address of the current organization, for a current administrator of it only. It returns no recipient, subject or body.

Optionally set `Portal__PublicApiBaseUrl` to the public HTTPS base URL of the sending API, and copy the updated `admin-nginx.conf`.

### Schema 47 and 48: relay delivery (ADR 0261)

Upgrade offline. Messages are not delivered by a mix of old and new processes:

1. Back up the database, then stop every application and worker process.
2. Run the initialization of section 1. Schema 48 gives every stored message one delivery unit for the platform relay; a message whose handoff was in progress becomes `uncertain` and is not sent again. Organizations that exist at the upgrade get the platform relay selected; organizations created later select nothing until their administrator does.
3. Grant the new functions. The three `rystem_api_key_outbox_worker_*` functions no longer exist. The auth and tenant role grants of section 2 gained the platform transport and transport functions, and the worker role needs:

```sql
GRANT EXECUTE ON FUNCTION
    rystem.rystem_delivery_claim(integer[]),
    rystem.rystem_delivery_route(uuid,uuid,uuid,uuid),
    rystem.rystem_delivery_begin(uuid,uuid,uuid,uuid,uuid,bigint,bigint,bigint),
    rystem.rystem_delivery_complete(uuid,uuid,uuid,uuid,integer[],integer[],integer[],text[],text,double precision),
    rystem.rystem_delivery_release(uuid,uuid,uuid,uuid,double precision)
TO rystem_outbox_worker;
```

4. To let administrators save relay passwords, set on the hosts that serve administration and on those that dispatch:

```text
EmailDelivery__CredentialKeyId=<identifier>
EmailDelivery__CredentialKey=<secret 32-byte key encoded as base64, different from the DKIM key>
# Only if the platform relay saved in the portal has a private address:
EmailDelivery__AllowPrivatePlatformRelay=true
```

The key encrypts the stored passwords: losing it means entering them again. Without it, delivery through the deployment's `EmailSmtp` relay keeps working and no password can be saved or used.

5. Copy the updated `admin-nginx.conf`, then start the processes together.

Delivery is retried until the organization's retry window (1–120 hours, default 120) ends; there is no attempt limit. Messages queued before the upgrade keep at least 24 hours. No table privilege is added to any role.

### Schema 56: messages in the portal and test messages (ADR 0265, updated by schema 72)

Stop the application and the workers, run the initialization of section 1, then grant the new functions to the tenant role only:

```sql
GRANT EXECUTE ON FUNCTION
    rystem.rystem_admin_message_list(uuid, uuid, bigint, uuid, text, uuid, timestamptz, timestamptz, uuid, integer, uuid),
    rystem.rystem_admin_test_sender(uuid, uuid, bigint, uuid),
    rystem.rystem_admin_outbox_test_enqueue(uuid, uuid, bigint, uuid, text, text, bytea, text, text, text)
TO rystem_tenant;
```

Startup refuses a tenant role without them, and an auth role with them. Copy the updated `admin-nginx.conf`, then start the processes together.

The migration adds `email_outbox.origin` (`api_key` or `portal_test`; existing messages are `api_key`), lets `key_id` be null for tests, adds an index for the list and records `message.test_sent` with the message ID, without an address, in the transport audit. No table privilege is added to any role. Rolling back means restoring the backup.

### Capability pool composition (#206)

Host-created auth, tenant and worker/public capability pools now use `DatabaseSources`; each store owns its dedicated pool and disposes it. Missing optional capabilities still fail without privileged fallback, and the legacy tenant fallback remains non-dedicated and rejected by existing production guards. String constructors remain for direct callers/tests. No change to SQL grants or schema. See ADR 0177.

### Explicit Azure Managed Identity mode (#207)

Set `DatabaseAuthentication__Mode=AzureManagedIdentity` only for a reviewed Azure PostgreSQL deployment. Supply `DatabaseAuthentication__ManagedIdentityClientIds__Postgres=<auth-client-id>` and corresponding entries for every enabled pool (`PostgresTenant`, worker/public capability names); all IDs must be distinct. Supply explicit password-free connection strings with Azure PostgreSQL canonical hostname, Database, Username (mapped SQL principal), Search Path, SSL Mode=VerifyFull, optional reviewed Root Certificate. No ambient PostgreSQL credential options or fallback to another role. Attach each required identity and create corresponding nonprivileged Entra-mapped SQL principals with the exact existing grants; do not attach owner/bootstrap identity to the serving host. Npgsql periodically refreshes the token via explicit ManagedIdentityCredential; active connections are not forced closed at token expiry. Validate real initial authentication, pool churn/renewal, denial of wrong principals and existing role guards before deployment. Azure foundation currently has only generic runtime/pull identities; per-capability identities and workload attachment remain pending. Password mode is unchanged. See ADR 0178.

On AKS, `AzureIdentity__Mode=WorkloadIdentity` obtains these tokens with the pod's service account token instead, and every pool is bounded (10 by default): [running several replicas](scaling.md) (ADR 0274, schema 70).

Terraform #210 now defines optional per-capability user-assigned identities matching the host configuration keys. Principal creation, grants and workload attachment are still explicit deployment gates; no SQL owner credentials or generic runtime identity fallback.

### Schema 49: DNS domain settings (ADR 0262)

Stop the application, run the upgrade with the owner connection and apply the tenant grants again (`deploy/database`). The migration adds `email_dns_domain_settings` (row-level security by tenant, no access for `PUBLIC`) and the audit action `domain.dns_settings_saved`. `rystem_tenant` needs `SELECT, INSERT, UPDATE(relay_host, spf_include, updated_at)` on the table; no other role changes. No new configuration is required: `MailPlatform__SpfInclude` is optional.

### Schema 50–52: DNS provider connections and apply (ADR 0262)

Needed even when the integration stays off, because the runtime guards expect the new tables and grants.

1. Back up, stop the application and run the initialization of section 1.
2. Apply the grants of `deploy/database/roles/rystem_auth.sql` and `rystem_tenant.sql` again. `rystem_auth` gains the three `rystem_platform_dns_grant_*` functions. `rystem_tenant` gains access to the new tables (all with row-level security): connections, consents, audit, provider budget, zone assignments (read only), plans, operations and owned values (read only).
3. To apply changes, create the login `rystem_dns_provisioning` and apply `roles/rystem_dns_provisioning.sql`. It has no table access and may only execute:

```sql
GRANT USAGE ON SCHEMA rystem TO rystem_dns_provisioning;
GRANT EXECUTE ON FUNCTION rystem.rystem_dns_provision_claim(),
    rystem.rystem_dns_provision_complete(uuid,uuid,uuid,text,jsonb)
TO rystem_dns_provisioning;
```

With `provision.sh`, `prepare` now also needs `RYSTEM_DNS_PROVISIONING_PASSWORD`, whether or not the integration is used.

4. Copy the updated `admin-nginx.conf` and `admin-proxy.conf`, then start. To switch the integration on, set `ConnectionStrings__PostgresDnsProvisioning` and the settings in [one-click apply](dns-providers.md). With Entra authentication the capability name is `PostgresDnsProvisioning`.

The claim function also removes previews never submitted after one day and finished operations after 90 days; it runs only while the worker does.

### Schema 53–55: undo, drift and more DNS providers (ADR 0262 and 0263)

Needed even when no provider is switched on. Backend, portal and `admin-nginx.conf` must be upgraded together.

1. Back up, stop the application and run the initialization of section 1.
2. Apply `deploy/database/roles/rystem_tenant.sql` again (read access to `email_dns_drift_checks` and `email_dns_observations`, which have row-level security).
3. If the login `rystem_dns_provisioning` exists, apply `roles/rystem_dns_provisioning.sql` again: it gains

```sql
GRANT EXECUTE ON FUNCTION rystem.rystem_dns_drift_claim(),
    rystem.rystem_dns_drift_complete(uuid,uuid,text,uuid,text,jsonb)
TO rystem_dns_provisioning;
```

4. Copy the updated `admin-nginx.conf` (it admits the undo request), then start.
5. Optionally switch on [Cloudflare, Route 53 or Google Cloud DNS](dns-providers.md): their `Enabled` settings, the DNS wrapping key and outbound HTTPS.

Schema 53 adds `rollback_of` to plans; 54 the drift tables and functions; 55 widens the connection constraints to the new providers and their credential kinds. An older build refuses a newer schema: rolling back means restoring the backup.

### Schema 57 to 59: email templates (ADR 0266)

Needed by every installation, whether or not [templates](email-templates.md) are used. Upgrade offline:

1. Back up, then stop the application and the workers.
2. Run the initialization of section 1. Schema 57 adds six tables with row-level security; 58 adds `request_fingerprint`, `template_id`, `template_version` and `template_locale` to the outbox (null for existing and inline messages) and three functions; 59 adds the function of the template test send. Stored messages and their idempotency keys are unchanged.
3. Apply `deploy/database/roles/rystem_tenant.sql` again. In both settings the tenant role gains the template tables and `EXECUTE` on `rystem_admin_outbox_template_test_enqueue`:

```sql
GRANT SELECT, INSERT(tenant_id, id, name), UPDATE(current_version, all_senders, all_keys, archived, revision)
    ON rystem.email_templates TO rystem_tenant;
GRANT SELECT, INSERT(tenant_id, template_id, number, revision, sample_variables),
    UPDATE(state, revision, sample_variables, published_at, published_by), DELETE ON rystem.email_template_versions TO rystem_tenant;
GRANT SELECT, INSERT, UPDATE(subject, html_body, text_body, text_generated), DELETE
    ON rystem.email_template_contents TO rystem_tenant;
GRANT SELECT, INSERT, DELETE ON rystem.email_template_senders, rystem.email_template_keys TO rystem_tenant;
GRANT SELECT, INSERT ON rystem.email_template_audit TO rystem_tenant;
```

4. Copy the updated `admin-nginx.conf`, then start. Nothing else changes while templates are off.

To switch templates on, also grant the three functions to the enqueue role, set `EmailTemplates__Enabled=true` and restart. With `provision.sh`, run `grant` with `RYSTEM_EMAIL_TEMPLATES=true`; keep it set on every later run, or the grants are removed and the public API refuses to start. By hand, apply `deploy/database/optional/email_templates.sql`:

```sql
GRANT EXECUTE ON FUNCTION
    rystem.rystem_api_key_outbox_template_replay(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea),
    rystem.rystem_api_key_outbox_template_read(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,uuid,integer),
    rystem.rystem_api_key_outbox_template_enqueue(uuid,uuid,uuid,uuid,text,text,bigint,bigint,bigint,uuid,bigint,text,bytea,text[],text,text,text,integer,integer,integer,text[],uuid,integer,bytea)
TO rystem_outbox_enqueue;
```

To switch them off, unset the setting, revoke those three functions (`provision.sh grant` without the variable does) and restart. Accepted messages are still delivered. Do not drop the tables or columns. Returning to an older build needs the backup.

The Azure installation does all of this through the installer: `"email_templates": true` in its settings adds the optional file to the grant job and switches the portal and the API on with the next release ([Azure installation](azure-install.md#email-templates)). With `deploy/compose.yml`, one variable does both ([container deployment](container-deployment.md#email-templates)).

### Schema 61: direct delivery (ADR 0268)

Stop the application and the workers, take a backup, run the initialization of section 1, then apply the grants (`provision.sh grant`, after `provision.sh prepare` with `RYSTEM_DELIVERY_PASSWORD` for the new login), copy the updated `admin-nginx.conf` and start. Queued mail is kept and direct delivery stays off.

By hand: `rystem_tenant`, `rystem_auth` and `rystem_dns_worker` get new functions, listed in their files under `deploy/database/roles/`. Startup refuses a role without its set. The new login `rystem_delivery` is needed only on a delivery host ([running direct delivery](direct-mx-operations.md)); it gets exactly `deploy/database/roles/rystem_delivery.sql` and no table privilege. That host also uses the signing login.

### Schema 63: mailboxes and Full inbound mail (ADR 0270)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh prepare` (it creates `pg_trgm` in `public` and needs `RYSTEM_MAIL_ACCESS_PASSWORD` and `RYSTEM_MAIL_MAINTENANCE_PASSWORD` for the two new logins) and `provision.sh grant`, copy the updated `admin-nginx.conf` and start. Mailboxes stay off.

By hand: `rystem_tenant` gets the grants of its file under `deploy/database/roles/` (the mail directory, never folders, messages or content). `rystem_mail_access` gets exactly `roles/rystem_mail_access.sql` (mailbox store, under row security by organization and mailbox) and `rystem_mail_maintenance` exactly `roles/rystem_mail_maintenance.sql` (three bounded functions). A process refuses a role with more or less.

A listener in `Mx__Mode=Full` also needs `deploy/database/optional/mx_mailboxes.sql` for `rystem_mx`: with `provision.sh`, run `grant` with `RYSTEM_INBOUND_MAIL=true` on every later run. A `FeedbackOnly` listener refuses the extra functions, so keep the variable equal to the mode. See [mailboxes](mailboxes.md) and [inbound mail](inbound-smtp.md).

### Schema 64: app passwords and submission from mail programs (ADR 0271)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh prepare` (it needs `RYSTEM_MAIL_AUTH_PASSWORD` and `RYSTEM_MAIL_SUBMIT_PASSWORD` for the two new logins) and `provision.sh grant`, copy the updated `admin-nginx.conf` and start. Upgrade every host that sends mail before starting a submission host. Steps and settings: [mail programs](mail-authentication.md#upgrade-from-schema-63).

By hand: `rystem_mail_auth` gets exactly `roles/rystem_mail_auth.sql` and `rystem_mail_submit` exactly `roles/rystem_mail_submit.sql` (functions only, no table). `rystem_tenant`, `rystem_mail_access`, `rystem_outbox_worker` and `rystem_delivery` get the additions in their files. Startup refuses a role with more or less.

The same migration marks four direct-delivery helper functions `STABLE`, so that the reads of the transport and readiness screens see one moment.


### Schema 65 to 68: app password notice, unsubscribe headers and mail events (ADR 0271, 0272)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh grant` (no new login), copy the updated `nginx.conf`, `email-proxy.conf` and `admin-nginx.conf` and start every process together: delivery workers of an older version do not add the unsubscribe headers, and startup refuses a role without its new functions.

By hand: apply every file under `deploy/database/roles/` again, and `deploy/database/optional/email_templates.sql` where templates are on. `rystem_outbox_status` now executes three functions (status, recipients and events). No role can write or read the event tables directly: events are appended by triggers inside the transaction of the change.

Mail accepted before schema 68 keeps its state and recipient outcomes and has no events; events exist for what happens from the upgrade on and are removed after 30 days by the outbox retention worker. For app passwords the web application needs the same `ContentStorage__*` settings as the mail hosts, because it writes the notice into the mailbox.

### Schema 69: page of mail users, identity providers and SRV records (ADR 0273)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh prepare` (it now needs `RYSTEM_MAIL_USER_PASSWORD` for the new login `rystem_mail_user`, also where the page is not used) and `provision.sh grant` with the same optional variables as before, copy the updated `admin-nginx.conf` and start the new images of every process together. The page stays off until [configured](mail-user-page.md#for-the-operator).

By hand: apply every file under `deploy/database/roles/` again. `rystem_mail_user` gets exactly `roles/rystem_mail_user.sql` (functions only, no table); `rystem_tenant` and `rystem_mail_auth` get the additions in their files. Startup refuses a role with more or less.

Existing DNS connections keep writing TXT and MX only; connect a zone again to let the platform write SRV records. The consent text changed (`dns-consent-v2`), so reload portal pages that were open during the upgrade.

### Schema 71: marketplace (ADR 0276)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh prepare` (it now needs `RYSTEM_MARKETPLACE_PASSWORD` for the new login `rystem_marketplace`, also where nothing is sold) and `provision.sh grant` with the same optional variables as before, copy the updated `nginx.conf`, `email-proxy.conf` and `admin-nginx.conf`, and start the new images of every process together. Existing organizations, mail and keys are unchanged: an organization that has no subscription has no new rule. The [marketplace mode](marketplace.md) stays off until configured.

By hand: apply every file under `deploy/database/roles/` again. `rystem_marketplace` gets exactly `roles/rystem_marketplace.sql` (functions only, no table); `rystem_auth` gets two functions and `rystem_tenant` read access to its own subscription and usage, both in their files. A process refuses a role with more or less.

### Schema 72: services inside an organization (ADR 0277)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh grant` with the same optional variables as before (no new login), copy the updated `admin-nginx.conf` and start the new images of every process together. The initialization writes the service on every existing domain, sender, key, template, mailbox, alias, message and usage record, so allow time for it where many messages are retained.

Every organization gets a first [service](../specs/014-organization-services/spec.md), named after it, and everything it has goes into it. Keys, senders, templates, mailboxes and queued messages keep working; applications using the send API or SMTP change nothing.

By hand: apply every file under `deploy/database/roles/` again. `rystem_tenant` gets read, add and rename or archive access to `organization_services`, the `service_id` column where it inserts or reads by column, and the new signature of `rystem_admin_message_list` (the old function is dropped). No other role changes. A process refuses a role with more or less. Rolling back means restoring the backup.

### Schema 73: sending limits, the pause for abuse and late usage (ADR 0278, 0276)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh grant` with the same optional variables as before (no new login) and start the new images of every process together.

Organizations that exist at the upgrade and the platform's own are `standard`: 2,000 recipients an hour and 10,000 a day. Organizations created afterwards start with 100 an hour and 500 a day until the operator raises them. **Check the figures of your large senders before the upgrade**: they are [settings](../specs/015-sending-limits/spec.md) the operator changes in the portal right after it.

By hand: apply `rystem_auth`, `rystem_tenant`, `rystem_outbox_worker`, `rystem_delivery` and `rystem_mail_submit` under `deploy/database/roles/` again. `rystem_auth` gets the five `rystem_platform_sending_*` functions, `rystem_tenant` `rystem_admin_sending_view`, the two delivery roles `rystem_delivery_sending_announce`, and `rystem_mail_submit` `rystem_submit_fits`. A process refuses a role with more or less. Rolling back means restoring the backup.

### Schema 74: spam complaints (ADR 0279)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh grant` with the same optional variables as before (no new login) and start the new images of every process together.

Nothing changes until the operator lists [feedback providers](spam-complaints.md). The automatic pause gets a complaint threshold (5 complaints and 0.3 % over 168 hours), which counts only complaints of listed providers about mail answered from the upgrade on.

By hand: apply every file under `deploy/database/roles/` again. The functions that list suppressions and tell of new pauses are recreated, which drops their grants to `rystem_tenant`, `rystem_outbox_worker` and `rystem_delivery`. `rystem_mx` also gets `rystem_feedback_complaint_policy` and `rystem_feedback_complaint`, and `rystem_auth` `rystem_platform_feedback_read` and `rystem_platform_feedback_save`. A process refuses a role with more or less. Rolling back means restoring the backup.

### Schema 75: content filtering of outgoing mail (ADR 0280)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh grant` with the same optional variables as before (no new login) and start the new images of every process together.

Nothing is checked until a [content filter](content-filtering.md) is configured, but the grants are needed also without one.

By hand: apply `deploy/database/roles/rystem_outbox_enqueue.sql`, `rystem_tenant.sql` and `rystem_mail_submit.sql` again. `rystem_outbox_enqueue` gets `rystem_api_key_outbox_replay`, `rystem_api_key_content_refused` and `rystem_api_key_content_precheck`, `rystem_tenant` gets `rystem_admin_outbox_test_replay`, `rystem_admin_content_refused` and `rystem_admin_content_precheck`, `rystem_mail_submit` gets `rystem_submit_content_refused`. A process refuses a role with more or less. Rolling back means restoring the backup.

### Schema 76: signed webhooks (ADR 0281)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh prepare` (it now needs `RYSTEM_WEBHOOK_DISPATCH_PASSWORD` for the new login `rystem_webhook_dispatch`, also where [webhooks](webhooks.md) stay off) and `provision.sh grant` with the same optional variables as before, copy the updated `admin-nginx.conf` and start the new images of every process together.

Nothing is sent until webhooks are turned on. Events recorded before the upgrade can be sent with a replay while they are kept (30 days).

By hand: apply every file under `deploy/database/roles/` again. `rystem_webhook_dispatch` gets exactly `roles/rystem_webhook_dispatch.sql` (four functions, no table); `rystem_tenant` gets the ten `rystem_webhook_*` functions of administration. A process refuses a role with more or less. Rolling back means restoring the backup.

### Schema 77 to 79: attachments (ADR 0282)

Stop the application, workers and mail hosts, take a backup, run the initialization of section 1, then `provision.sh prepare` (it now needs `RYSTEM_EMAIL_UPLOAD_PASSWORD` and `RYSTEM_CONTENT_RETENTION_PASSWORD` for the new logins `rystem_email_upload` and `rystem_content_retention`, also where [attachments](public-email-api.md#attachments) stay off) and `provision.sh grant` with the same optional variables as before, copy the updated `admin-nginx.conf`, `nginx.conf` and `upload-proxy.conf` and start the new images of every process together. Mixed versions are not supported.

Nothing changes until attachments are turned on. 77 adds the [attachment policy](attachment-policy-administration.md) and its audit, 78 the staged uploads and their cleanup, 79 the files of a message, their scan at dispatch, longer leases for large messages and the failures `attachment_rejected` and `message_too_large`.

By hand: apply every file under `deploy/database/roles/` again. A process refuses a role with more or less.

| Role (connection string) | Added |
| --- | --- |
| `rystem_email_upload` (`PostgresEmailUpload`) | new: six `rystem_api_key_upload_*` functions to reserve, complete, reject, release, read and delete an upload |
| `rystem_content_retention` (`PostgresContentRetention`) | new: `rystem_content_retention_claim` and `_confirm` |
| `rystem_outbox_enqueue` | `rystem_api_key_upload_resolve` |
| `rystem_outbox_worker`, `rystem_delivery` | `rystem_delivery_attachments`, `rystem_delivery_scan_record` |
| `rystem_tenant` | `rystem_admin_attachment_policy`, `_save` |

The two new logins have no table privilege. `rystem_content_retention` can do nothing but claim content that nothing needs and confirm that it is gone. Rolling back means restoring the backup; to stop using attachments without that, turn them off (`EmailAttachments:Enabled=false`) and keep `PostgresContentRetention` configured until no file is left.

#### Settings

| Setting | Meaning |
| --- | --- |
| `EmailAttachments:Enabled` | uploads and `attachments` in send requests, on the public API host; the portal reads it too. Needs `ContentStorage:Mode`, a content key and `ConnectionStrings:PostgresEmailUpload` |
| `EmailAttachments:UploadLifetimeHours` | how long an upload can be named, 1 to 72, default 24 |
| `ContentStorage:*` | [where content is kept and its key](content-storage.md), the same for every process that reads it |
| `ContentScanner:Clamd:Host` and `Port`, or `SocketPath` | clamd, on the public API host, the dispatcher and the delivery hosts |
| `ContentScanner:Clamd:TimeoutSeconds` | one scan, default 60 |
| `EmailOutbox:SpoolDirectory` | an absolute private folder for messages with files while they are sent; default below the temporary folder |
| `EmailOutbox:SpoolSizeMiB` | how much that folder may hold, 144–1048576, default 1024; no more than its file system. Set it where the process cannot see the limit, such as an `emptyDir` |
| `ConnectionStrings:PostgresContentRetention` | the cleanup runs, every minute, wherever this is set, also with attachments off |

A process that dispatches messages with files needs the content storage, its key, the spool and, unless every organization switched the check off, the scanner. Without content storage those messages wait for a process that has it.

Each message with files reserves what it will take in the spool, up to 144 MiB for the largest (its unsigned and signed copies), before it is read. When what is in progress fills the folder, the next ones wait in turn for 30 seconds and are then put back for 30 seconds, without using up an attempt. So the concurrency settings never overflow the spool; a spool of 1024 MiB sends 7 messages of the largest size at once, and any number of small ones. A folder whose size allows less than 144 MiB stops the process at start.
