# ADR 0254 — Sending does not stop by itself

Status: accepted following [specification 012](../specs/012-portal-security-onboarding/spec.md) (schema 41). Its proposed defaults 012-PD-09 and 012-PD-10 still await product owner review. Changes ADR 0014 and ADR 0051; extends ADR 0047.

## Context

Two defaults stopped a working installation. Enqueue counted every outbox row of a tenant against the limit of 10,000, finished ones included, and rows are removed only 90 days after completion. Retention and DNS refresh were opt-in, while domain and DKIM publication proofs expire after 24 hours and are required to send and to sign.

## Decision

- The limit of 10,000 counts only unfinished messages (`pending`, `leased`, `handing_off`), supported by a partial index on `email_outbox(tenant_id)`. The answer at the limit is unchanged: `503` with `Retry-After`. There is no cap on finished rows; retention bounds them.
- On a host with the `Combined` profile and `EmailPublicApi:Enabled=true`, an unset `EmailOutbox:RetentionEnabled` or `EmailDns:RefreshEnabled` means `true`, and an unset `EmailDns:RefreshDkim` means `true`. One rule, `EmailWorkerDefaults`, also drives restored-database verification.
- A missing required setting stops startup and is named: `ConnectionStrings:PostgresOutboxRetention`, `ConnectionStrings:PostgresDnsWorker`, `EmailDns:ResolverAddress`.
- An explicit `false` on such a host is honoured and logged as a warning.
- Split profiles keep their explicit flags, and hosts without the public API are unchanged. Retention periods (ADR 0047) and worker roles are unchanged.

## Consequences

- **Upgrade**: a combined public API host without these flags now needs both worker roles and connection strings, or explicit `false`. The first retention run erases the content of messages finished more than 30 days ago and deletes rows finished more than 90 days ago. This cannot be undone; take a backup first.
- A tenant's stored history is bounded by time, not by count, so storage grows with traffic for 90 days.
- DNS refresh raises the domain verification version, which the dispatch fence compares: a queued message claimed around a refresh can end as `failed` with `authorization_denied`. Fixed by [ADR 0255](0255-authorization-epoch-send-fence.md) (002-FR-010, schema 42).
- Showing a disabled or overdue worker in the portal is the readiness work of specification 012 (012-AC-18), not delivered here.

## Alternatives

Raising the limit only moves the date at which a tenant stops. Keeping the workers opt-in and documenting them still leaves a default installation that stops after a day.
