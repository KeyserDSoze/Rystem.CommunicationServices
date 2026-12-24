# Implementation Plan: Portal security and onboarding

**Branch**: `main` | **Feature Directory**: `specs/012-portal-security-onboarding` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

Harden the admin edge and test it in a real browser first, then remove the two silent stops, make errors and identifiers usable, replace shared-bucket throttling, add the password lifecycle and MFA, add the first-run guide and readiness, make public limits configurable and finish with a browser-to-mail test. Every phase commits green.

## Technical Context

**Language/Version**: .NET 11 (SDK from `global.json`); TypeScript portal (Node 22)
**Primary Dependencies**: ASP.NET Core (authentication, antiforgery, Data Protection), Npgsql, NGINX. TOTP uses platform `HMACSHA1`; no new NuGet package. One small QR library in the portal (012-PD-06).
**Storage**: PostgreSQL; new migrations take the next free number when implemented (ADR 0252)
**Testing**: xUnit domain, HTTP and PostgreSQL tests (`TEST_POSTGRES`); Python `unittest` for tools and edge configuration; Playwright mocked and end-to-end
**Target Platform**: Linux containers; Docker for development and test; Azure (007)
**Project Type**: Modular monolith, REST API, hosted workers, web portal
**Performance/Scale**: Password hashing stays at 210,000 iterations; readiness is one bounded query per overview load
**Constraints**: Deny by default; no secrets in logs or browser storage; admin routes on the exact edge allow list; 64 KiB admin body

## Constitution Check

- [x] Domain boundaries: TOTP, recovery code and throttle rules in `Domains/Administration`; use cases and ports in `Business`; PostgreSQL and Data Protection adapters in `Infrastructures`; HTTP, cookies and commands in `Applications`.
- [x] Test-first tasks with PostgreSQL, edge and browser coverage.
- [x] Tenant isolation: reset is same-organization only; readiness is session-scoped.
- [x] Secrets: digests or encryption, single disclosure, audit without values.
- [x] Recovery, failure modes and upgrade behavior are explicit.
- [x] ADR and docs are part of each phase that changes a decision.

## Design and Research

### Decisions replaced

| Existing decision | Change | Record |
| --- | --- | --- |
| ADR 0004/0005 single bootstrap bucket; ADR 0164 no forwarded identity on admin | Known-browser buckets, one trusted admin proxy | Sign-in ADR |
| ADR 0014 and 0051 opt-in workers | Default on for a combined host serving the public API | Continuity ADR |
| ADR 0040 fixed 30 per minute | Configurable lanes | Limits ADR |

ADRs take the next free numbers.

### Sign-in throttling

Order: resolve account and known-browser cookie → reserve → verify password → verify code. Buckets (fixed one-minute windows in `admin_attempt_windows`):

| Request | Buckets |
| --- | --- |
| Valid known-browser cookie for the account | `device:{digest}` only |
| Otherwise, existing account | `source-login:{client}`, `login:{account}:{client}`, `login-account:{account}` |
| Otherwise, unknown account | `source-login:{client}`, `unknown:{client}:{name}`, `unknown-account:{name}` |

Unknown names have their own buckets with the same limits, so their answers do not differ from those of existing accounts ([ADR 0256](../../adr/0256-lockout-resistant-sign-in.md)). `name` is the digest of the organization and submitted name. `client` is the SHA-256 of the normalized address (IPv6 by /64). The dummy hash for unknown accounts stays. The limit per prefix is in `rystem_reserve_attempt` and the table check constraint. Cookie `__Host-rystem-device` holds 32 random bytes; only the digest is stored.

Admin proxy: `Administration:TrustedProxyAddress` reuses the `TrustedPublicProxy` rule; `admin-proxy.conf` sends `X-Forwarded-For $remote_addr`. In Azure the value and hop depend on the 007 topology; without it all clients share the proxy address, but known browsers are unaffected.

### Second factor

- Single-step login: `{username, password, tenantId?, code?}`. After a correct password without a code, `401 {"code":"mfa_required"}`; no half-authenticated session.
- Not enrolled: the session is created with `mfaEnrollmentRequired`. `AdminEndpoints.ReadyPolicy` and `PlatformPolicy` additionally require the enrolment claim, so every existing route inherits it.
- `POST /api/admin/auth/mfa/enrollment` returns secret and `otpauth` URI for an unconfirmed factor; `POST /api/admin/auth/mfa/confirm` with a code stores it, returns recovery codes once and ends sessions. `POST /api/admin/auth/mfa/recovery-codes` and a repeated enrollment require password and code.
- Accepted time step is stored and updated atomically, which rejects replay and concurrent reuse.
- `Administration:RequireMfa` defaults to true; `false` is refused outside Development and Testing. Existing test hosts set it to false; new tests cover true.
- Data Protection keys must survive restarts (ADR 0180). If they are lost, factors cannot be read: sign-in fails closed and offline recovery removes them.

### Reset and offline recovery

- `POST /api/admin/organizations/current/administrators/{id}/reset` with `{temporaryPassword}` (Phase 7 adds `code`): same tenant lock and actor recheck as membership (ADR 0006).
- `Applications --reset-administrator` follows the shape of `--verify-restored-database`: exactly one argument, settings from configuration (`Administration:Recovery:{Username,TenantId,TemporaryPassword}`), owner connection, schema version check, no listener. It enables the account, forces password replacement, removes factor, recovery codes, known browsers, sessions and the account's throttle rows, and writes `administrator.recovered`. It refuses a suspended organization. No runtime role receives the function.

### Edge headers

`admin-nginx.conf` server block, with upstream duplicates hidden:

```text
Strict-Transport-Security: max-age=31536000
Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline';
  img-src 'self' data:; font-src 'self'; connect-src 'self'; manifest-src 'self'; worker-src 'self';
  base-uri 'none'; form-action 'none'; frame-ancestors 'none'; object-src 'none'
Permissions-Policy: camera=(), microphone=(), geolocation=(), payment=(), usb=()
Cross-Origin-Opener-Policy: same-origin
Cross-Origin-Resource-Policy: same-origin
```

If the Expo export contains an inline script, add its hash in the build step rather than `unsafe-inline`. The mocked Playwright suite is served by `tests/serve-dist.py`, which reads the headers from `admin-nginx.conf`, so every existing portal test also checks the policy. No `location` may add its own `add_header`, which would drop the inherited ones.

### Continuity

- New migration: partial index on `email_outbox(tenant_id) WHERE state IN ('pending','leased','handing_off')`; the latest enqueue definition counts only those states. Features 001 and 002 also replace that function: always start from the newest definition.
- Defaults are resolved in one place (`EmailWorkerDefaults`): unset flag → true when profile is `Combined` and `EmailPublicApi:Enabled`. Split profiles keep explicit flags (`RuntimeProfiles.cs`). Existing tests that enable the public API set both flags explicitly.
- Required settings (`ConnectionStrings:PostgresOutboxRetention`, `PostgresDnsWorker`, resolver) are reported by name.
- DNS refresh raises `verification_version`, which the dispatch fence compares; queued messages claimed around a refresh could fail `authorization_denied`. Fixed by 002-FR-010 ([ADR 0255](../../adr/0255-authorization-epoch-send-fence.md)), schema 42.

### Readiness

`GET /api/admin/email/readiness` (tenant session, including the platform administrator for their own organization), backed by one `SECURITY DEFINER` function granted to the tenant role:

| Code | Blocked / attention when | Source |
| --- | --- | --- |
| `domain_verified` | no enabled verified domain | database |
| `dns_proof` | expired / less than 11 h left | database |
| `dkim_active` | no active published key or DKIM disabled / publication expiring | database, configuration |
| `sender_enabled` | none on a ready domain | database |
| `api_key` | no active key with a usable grant | database |
| `queue` | unfinished at cap / oldest pending older than 5 min, or bounce hold | database |
| `retention` | — / disabled here, or finished payloads older than 31 days | database, configuration |
| `public_api` | — / no `Portal:PublicApiBaseUrl` | configuration |
| `transport`, `sender_dns` | from 002 readiness | added when 002 lands |
| `test_message` | — / no message reached `accepted_by_transport` in 7 days | database |

Worker health is inferred from data, not from flags, because split profiles hide them. The guide reuses these codes. DNS step links to the 005 `DomainSetupPanel` when present, otherwise to the existing domain and DKIM panels; the test step uses the 002 test send when present, otherwise shows the example request.

### Errors and identifiers

`AdminError.Result(status, code)` in `Applications/Administration`; codes include `dns_record_missing`, `dns_unavailable`, `domain_not_allowed`, `domain_unavailable`, `limit_reached`, `sender_address_invalid`, `domain_not_verified`, `version_conflict`, `feature_disabled`, `forbidden`, `csrf_invalid`, `throttled`, `password_rejected`, `mfa_required`, `mfa_invalid`, `not_found`. `api.ts` validates the code against a closed list; `errors.ts` maps it to i18n keys. `CopyField.tsx` keeps text selectable when the clipboard is unavailable and is shared with 005-FR-032.

### Public limits

- `EmailPublicApi:Limits:{SubmitPerSourcePerMinute (1–10,000), StatusPerSourcePerMinute (1–10,000), AuthenticationsPerMinute (60–100,000)}`.
- New reservation signature `(bucket, lane, limit)` with a `(bucket, lane)` key and SQL clamps; the lookup function takes the global limit. Update the grant files and role guards (`PostgresApiKeyIngressStore` checks `pronargs=1`).
- `render_edges.py` accepts the email edge rate.

### Development proxy and end-to-end

- `src/frontend/scripts/dev-server.mjs` (Node standard library): one loopback port, `/api` to `http://127.0.0.1:8081` with that host header, the rest to Expo on port 8082 including WebSocket upgrades.
- `deploy/compose.e2e.yml`, driven by `tools/e2e/stack.py`: PostgreSQL, application (`Production` with restricted roles, direct HTTPS with generated certificates), the admin and public email NGINX edges with the real configurations and built portal, `tools/e2e/dns_stub.py` (UDP and TCP TXT, records added by the test) and Mailpit with STARTTLS. Loopback ports only, per-run secrets ([ADR 0260](../../adr/0260-local-stack-and-end-to-end-run.md)).
- Restricted roles come from `deploy/database/roles/*.sql` and `provision.sh` (007 T006–T007, password authentication only). The 007 development stack smoke (007 T013) is scripted; this test is browser-driven and does not replace it.

## Project Structure

```text
src/backend/Domains/Administration/{Totp,RecoveryCodes,LoginThrottlePolicy}.cs
src/backend/Business/Administration/{AdminSessionService,MfaService,AdministratorRecoveryService,IMfaStore,IMfaSecretProtector}.cs
src/backend/Business/Email/{SendReadinessService,ISendReadinessStore}.cs
src/backend/Infrastructures/Administration/{PostgresMfaStore,DataProtectionMfaSecretProtector,AdministrationMigration<next>}.cs
src/backend/Infrastructures/Email/PostgresSendReadinessStore.cs
src/backend/Applications/Administration/{AdminEndpoints,MfaEndpoints,MembershipEndpoints,AdminError,AdministratorRecoveryCommand}.cs
src/backend/Applications/Email/{ReadinessEndpoints,EmailWorkerDefaults,ApiKeyIngress}.cs
src/frontend/{AccountPanel,MfaEnrollment,GettingStartedPanel,CopyField}.tsx, errors.ts, api.ts, i18n.ts, scripts/dev-server.mjs
src/frontend/tests/, src/frontend/e2e/
deploy/nginx/, deploy/compose.e2e.yml, tools/e2e/, tools/containers/
tests/backend/Domains.Tests/, tests/backend/Applications.Tests/
```

"Migration duties" for every migration: update `PostgresAdministratorStore.cs` (`SchemaVersion`), `TenantDatabase.cs`, `RuntimeDatabaseGuard.cs` (table and function counts), `RestoredDatabaseVerification.cs`, `docs/database-runtime.md`, 007 grant files if present, and affected tests. New admin routes are added to `deploy/nginx/admin-nginx.conf` and pass `tools/containers/test_admin_route_contract.py`.

**Structure Decision**: New HTTP tests go in new files; extract the PostgreSQL host fixture of `AdminHttpTests.cs` once, shared with the same step in features 001 and 011.

## Dependencies

| Needs | From | Used by |
| --- | --- | --- |
| Grant files and provisioning (007 T006–T007) | 007 | Phase 10 |
| Workers enabled, MFA and recovery job, trusted admin proxy value, `Portal:PublicApiBaseUrl`, persistent key ring on Azure | 007 | Deployment |
| Domain setup stepper and copy controls | 005 | Phase 8 links; not blocking |
| Test send, transport and sender readiness, dispatch fence fix | 002 | Readiness checks; not blocking except 002-FR-010 |
| OpenAPI description of limits | 001 | Phase 9 |

## Risks and Rollback

- **Mandatory MFA on upgrade**: every administrator must enrol at next sign-in; the offline command is the way back and is delivered first (Phase 6 before 7).
- **Retention by default deletes data**: upgrades of existing installations erase eligible payloads at first run; announce in release notes and take a backup.
- **Stricter CSP** can blank the portal; covered by the browser tests; rollback is the previous edge configuration.
- **Trusted proxy misconfiguration** lets addresses be spoofed or shared; known browsers limit the effect.
- Migrations are additive; rollback follows ADR 0220 (no image-only rollback across schema versions).

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| Known-browser credential | Lockout resistance without trusting addresses | A larger shared limit still lets anyone lock the account and speeds guessing |
| QR library | Enrolment by typing a 32-character key is error-prone | Server-side image generation would add a backend dependency and transmit the secret as an image |
