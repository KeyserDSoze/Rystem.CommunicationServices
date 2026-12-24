# Feature Specification: Tenant DNS provisioning

**Feature Directory**: `specs/005-dns-provisioning`
**Created**: 2026-12-24
**Status**: Phases 0–2 implemented (manual mode, [ADR 0262](../../adr/0262-tenant-dns-records-and-manual-setup.md)); provider integrations not started
**Input**: User-approved scope (ADR 0250, ADR 0252 decision 6): DNS manual instructions and verification always available, plus integrations for Cloudflare, Azure DNS, AWS Route 53 and Google Cloud DNS. Product owner decision 2026-12-24: the MVP runs on Azure and Azure DNS is the first automated provider

Items marked **Proposed default (review)** are chosen so work can proceed; the product owner may change them. They are collected in [Open decisions](#open-decisions-oq-005).

## Release scope

The product owner's MVP is: an admin portal to configure domains, DNS and everything else (the most important part); REST sending from several configurable sender addresses; and mail that recipients see as legitimate and secure (DKIM, SPF, DMARC, TLS).

| Scope | Stories | Content |
|---|---|---|
| **MVP** | 005-US-01, 02, 03 | Guided domain setup in the portal; ownership, SPF, DKIM, DMARC and (for aligned or direct delivery) return-path records; per-record verification and re-check; one-click apply through Azure DNS (managed identity or least-privilege service principal) |
| **Later** | 005-US-04, 05 and the rest of 02/03 | Cloudflare, Route 53, Google Cloud DNS; rollback; drift detection; operator zones and ACME challenges; domain MX, SRV, autoconfig/autodiscover, MTA-STS, TLS-RPT (they serve inbound mail and mailbox features) |

Manual mode never depends on a provider. Sender addresses and API keys use the existing portal sections; the guided setup links to them.

## User Scenarios & Testing

### User Story 1 — Guided domain setup with manual records (MVP, Priority: P1) [005-US-01]

As a tenant administrator, I want the portal to lead me from adding a domain to being ready to send, showing exactly which records to create, what is wrong with each one and a way to check again, so I can do it in any DNS service without giving the platform access to my zone.

**Why this priority**: The portal experience is the core of the MVP. It works with every DNS provider, needs no credential, and defines the desired record set that automation reuses.

**Independent Test**: For a verified domain with a DKIM key, read the desired records, serve them (correct, missing, different) from a loopback DNS responder and confirm the per-record status.

**Acceptance Scenarios**

1. **005-AC-01** **Given** a registered domain, **when** the administrator opens its DNS records, **then** each record shows owner name, type, value, TTL, purpose, whether it is required or optional, and why it applies.
2. **005-AC-02** **Given** published records, **when** verification runs, **then** each record is reported as `published`, `missing`, `different`, `conflict` or `unavailable` from the trusted public resolver, and no status claims mail authentication will pass.
3. **005-AC-03** **Given** an unverified domain, **when** records are requested, **then** only the ownership TXT is actionable.
4. **005-AC-21** **Given** direct delivery or an aligned relay, **when** records are shown, **then** they include the SPF record and MX of the return-path host required by feature 002, marked required or recommended as 002 states.
5. **005-AC-04** **Given** a capability that is not enabled for the domain (inbound, submission, IMAP, MTA-STS), **when** records are requested, **then** its records are not requested.
6. **005-AC-16** **Given** a new domain, **when** the administrator follows the setup, **then** each step (ownership, DKIM key, DNS records, DKIM activation, sender address, ready to send) shows done, current or blocked with the reason, and leaving and returning resumes from server state.
7. **005-AC-17** **Given** a wrong record (missing, different value, duplicated SPF or DMARC, name with the domain appended twice, extra quotes), **when** it is checked, **then** the portal shows the expected and observed value and a plain-language remedy.
8. **005-AC-18** **Given** a corrected record, **when** the administrator presses re-check, **then** the status and last-checked time update; if the DNS budget is exhausted the portal says when to retry.

### User Story 2 — Authorize a DNS provider (MVP with Azure DNS, Priority: P1) [005-US-02]

As a tenant administrator, I want to connect one DNS zone with a narrowly scoped credential and explicit consent, so the platform can change only what I allowed.

**Why this priority**: No automated write may happen without consent and protected custody.

**Independent Test**: Create a connection against a fake provider, confirm the access check, that the secret is never returned or logged, that another tenant cannot see or use it, and that revocation erases it.

**Acceptance Scenarios**

1. **005-AC-05** **Given** a tenant administrator who accepts the consent text, **when** a connection is saved, **then** the credential is stored encrypted, bound to tenant, connection, provider and zone, and is never returned.
2. **005-AC-06** **Given** a credential that cannot read the named zone, or a zone unrelated to any domain of the tenant, **when** the access check runs, **then** the connection is not usable.
3. **005-AC-07** **Given** an active connection, **when** it is revoked, **then** the secret is erased, pending operations stop, and published records are left unchanged.
4. **005-AC-20** **Given** the platform managed identity and an Azure zone assigned by the platform administrator to one tenant, **when** that tenant consents, **then** it can connect that zone without any secret; any other tenant or zone is denied, even if the identity has Azure rights on it.

### User Story 3 — One-click apply with preview (MVP with Azure DNS, Priority: P1) [005-US-03]

As a tenant administrator, I want to see every change before it happens and approve anything that touches existing records, so automation cannot break my mail or website.

**Why this priority**: A wrong SPF or MX change can stop a tenant's existing mail.

**Independent Test**: Against each fake provider, preview an empty zone, a zone with existing SPF and MX, and a zone changed between preview and apply.

**Acceptance Scenarios**

1. **005-AC-08** **Given** an empty zone, **when** a plan is previewed and applied, **then** exactly the listed values are created and recorded as owned by the platform.
2. **005-AC-09** **Given** an existing SPF, MX, DMARC or conflicting CNAME, **when** a plan is previewed, **then** it is shown as `satisfied`, `needs approval` or `blocked`, and is never changed by a default apply.
3. **005-AC-10** **Given** the zone changed after the preview, or the plan expired, **when** apply is requested, **then** nothing from the affected record sets is written and a new preview is required.
4. **005-AC-11** **Given** a timeout or partial provider failure, **when** the operation ends, **then** it is `uncertain` or `partially_applied`, the zone is re-read, and only confirmed values are recorded as owned.
5. **005-AC-19** **Given** an active connection and only safe changes, **when** the administrator chooses apply on the record view, **then** one preview and one confirmation publish them and the statuses are re-checked.

### User Story 4 — Roll back and detect drift (Later, Priority: P2) [005-US-04]

As a tenant administrator, I want to undo an applied change and be told when records stop matching.

**Why this priority**: Required to operate safely after first setup; it builds on the ownership ledger.

**Independent Test**: Apply, modify one record outside the platform, run drift detection, then preview a rollback.

**Acceptance Scenarios**

1. **005-AC-12** **Given** an applied operation, **when** rollback is previewed and applied, **then** only values still equal to what the platform wrote are removed or restored; others are reported as conflicts.
2. **005-AC-13** **Given** a record removed or edited externally, **when** drift detection runs, **then** the state changes, one event is emitted per transition, and nothing is repaired automatically.

### User Story 5 — Operator zones and certificate challenges (Later, Priority: P2) [005-US-05]

As the platform operator, I want to authorize operator zones and let certificate management publish short-lived `_acme-challenge` records through the same bounded mechanism.

**Why this priority**: Feature 006 needs DNS-01 for mail hosts and delegation.

**Independent Test**: Publish two challenge values for one name, remove one, and confirm the other and any foreign value remain.

**Acceptance Scenarios**

1. **005-AC-14** **Given** an authorized zone covering a challenge name, **when** a challenge is requested, **then** only that TXT value is added and later removed.
2. **005-AC-15** **Given** a tenant asks for a name outside its authorized scope, **when** publication is requested, **then** it is denied.

### Edge Cases

- Multiple SPF records; `redirect=`, `+all`, more than ten SPF lookups; unparsable SPF or DMARC.
- Existing MX pointing elsewhere, or a null MX (RFC 7505).
- A CNAME at a name that needs another type; provider alias, proxied or routing-policy record sets.
- Delegated subdomain or public name servers that do not match the connected zone.
- Long DKIM TXT values split into character-strings; apex names; internationalized names; wildcard records.
- Unrelated values in the same RRset (for example another service's apex TXT) must survive every change.
- Azure service-principal secret expiry; missing or propagating role assignment; zone moved or deleted; private DNS zone supplied instead of a public one.
- Expired or revoked credential, provider rate limit, outage, pagination, eventual consistency.
- Domain released or disabled, organization suspended, or connection revoked while an operation is pending.
- Negative DNS caching after publication; DNSSEC-strict resolver on an unsigned zone.

## Requirements

### Functional Requirements

MVP: FR-001, 002, 004, 005, 007–021 except 006, 027–030, 031–038, and FR-003 limited to ownership, SPF, return-path MX, DKIM and DMARC. Later: the rest of FR-003, FR-006, 022–026. In MVP, FR-028 excludes drift and rollback, and FR-010/011 apply to Azure DNS only.

**Guided setup (MVP)**

- **005-FR-031**: The portal MUST provide a guided setup per domain with the steps of 005-AC-16, derived from server state and using the existing domain, DKIM and sender operations.
- **005-FR-032**: Each record MUST have copy controls for name (full and zone-relative forms), type, value and TTL, with TXT values as one string and MX/SRV priority fields separated; text stays selectable if the clipboard is unavailable.
- **005-FR-033**: Each record MUST show a status, a stable reason code, the expected value, the relevant observed value and a remedy, in English and Italian. **Proposed default (review)**: show only observed values relevant to that record (for example SPF records, not other apex TXT), bounded and rendered as text.
- **005-FR-034**: The portal MUST offer re-check for one domain's records, showing progress, last-checked time, propagation guidance and retry timing when throttled.
- **005-FR-035**: A "ready to send" summary MUST show ownership proof, active and published DKIM key, the sender readiness reported by feature 002 (SPF, DMARC, return path), at least one enabled sender, and whether periodic refresh keeps proofs current. It reports publication, not guaranteed delivery.
- **005-FR-036**: One-click apply MUST be offered on the record view when a connection covers the domain (otherwise a link to create one), and still go through a persisted plan and explicit confirmation.

**Azure credentials (MVP)**

- **005-FR-037**: Azure DNS MUST support (a) a user-assigned managed identity named in operator configuration, usable only for a zone resource that a platform administrator has assigned to exactly that tenant (audited, revocable), with no stored secret; and (b) a tenant service principal with a role limited to the single zone. A tenant-supplied resource ID alone MUST never grant use of the platform identity.

**Manual mode and desired records**

- **005-FR-001**: System MUST provide manual instructions and public verification for every desired record, whether or not any provider integration is configured or enabled.
- **005-FR-002**: System MUST compute the desired record set on the server from domain state, DKIM key lifecycle, the sender DNS requirements of feature 002 (by transport and return-path mode), enabled mail capabilities and operator host configuration; callers never supply record names or values.
- **005-FR-003**: The set MUST cover: ownership TXT; SPF (on the From domain or the return-path host, as 002 requires); return-path MX; DKIM selectors (pending, active, retiring); DMARC; domain MX; MTA-STS (`_mta-sts` TXT and `mta-sts` host); TLS-RPT; autoconfig, autodiscover and SRV records; and ACME DNS-01 challenges (ephemeral, requested by feature 006).
- **005-FR-004**: Records other than the ownership TXT MUST require a claimed, verified, enabled, policy-allowed domain.
- **005-FR-005**: Verification MUST use the trusted resolver configuration of the application and report unavailable separately from missing.
- **005-FR-006**: MTA-STS records MUST only be requested when inbound mail is enabled and the policy document is served over valid HTTPS; **Proposed default (review)**: policy mode `testing`, `max_age` 86400, with an explicit tenant action to move to `enforce`.

**Shared lookup (MVP)**

- **005-FR-038**: System MUST provide one DNS lookup port, also used by features 002 and 004, that follows CNAMEs within a bound, distinguishes no data, non-existent name and temporary failure, reports whether the answer is DNSSEC-authenticated by the trusted resolver, and supports PTR (MVP) and TLSA (later).

**Consent and credentials**

- **005-FR-007**: Provider use MUST require an explicit, versioned, audited consent by a tenant administrator naming provider, zone and allowed record types; platform zones require a platform administrator.
- **005-FR-008**: Credentials MUST be write-only, encrypted with authenticated encryption under a dedicated wrapping key, bound to tenant, connection, provider and zone, and erased on revocation.
- **005-FR-009**: Connections MUST NOT use the ambient default credential chain or take endpoint, authority or token URLs from tenant input. The platform managed identity MAY be used only as an explicitly configured identity under 005-FR-037.
- **005-FR-010**: Documentation and UI MUST state the minimum permission per provider and reject account-global credentials where they are distinguishable (for example the Cloudflare Global API Key).
- **005-FR-011**: Provider integrations MUST be disabled by default and enabled per provider by the operator.

**Plan, apply and ownership**

- **005-FR-012**: Every write MUST come from a persisted plan previewed first; a plan lists creates, value additions, replacements, removals, no-ops, conflicts and manual items.
- **005-FR-013**: Plans MUST expire (**Proposed default (review)**: 10 minutes) and apply MUST verify that the observed record sets still match the plan before writing.
- **005-FR-014**: Changing or removing any value the platform did not create MUST require an explicit per-change approval. Existing SPF or MX MUST NEVER be overwritten silently.
- **005-FR-015**: MX replacement MUST be all-or-nothing at the name, with a warning that mail delivery moves; the platform MUST NOT add its MX beside another system's MX.
- **005-FR-016**: An existing DMARC record MUST be left unchanged. **Proposed default (review)**: when absent, publish `v=DMARC1; p=none`.
- **005-FR-017**: System MUST record ownership per value and only remove owned values. An identical pre-existing value is `satisfied` and not adopted.
- **005-FR-018**: Changes MUST preserve all other values of the same RRset and use the strongest conditional write the provider offers.
- **005-FR-019**: Apply MUST be durable, idempotent per plan, safe across replicas, and distinguish applied, partially applied, conflict, failed and uncertain.
- **005-FR-020**: System MUST only write names at or below a domain of the requesting tenant inside the authorized zone, and only allowed record types.
- **005-FR-021**: System MUST warn and block apply when the public name servers do not correspond to the connected zone.

**Rollback, drift, verification**

- **005-FR-022**: Rollback MUST be a new previewed plan derived from the recorded before/after values and obey the same conflict rules.
- **005-FR-023**: Drift detection MUST compare desired, owned, provider and public state on a bounded schedule and report transitions; **Proposed default (review)**: every 6 hours, no automatic repair.
- **005-FR-024**: DKIM rotation, capability changes and transport changes MUST show as pending DNS changes. **Proposed default (review)**: no automatic apply.
- **005-FR-025**: Releasing a domain, suspending an organization or revoking a connection MUST NOT delete DNS records automatically.

**Challenges, isolation, visibility**

- **005-FR-026**: System MUST offer feature 006 bounded publication and removal of `_acme-challenge` TXT values, including into an operator delegation zone, tracked for cleanup after restart.
- **005-FR-027**: All connections, plans, operations and observations MUST be tenant-isolated by database row-level security and restricted worker capabilities.
- **005-FR-028**: Admin API and portal MUST expose connections, records, plans, operations, drift and rollback; mutations require CSRF and are audited.
- **005-FR-029**: Provider calls MUST be bounded by timeouts, response sizes, pagination limits, retries with backoff and a per-tenant budget.
- **005-FR-030**: Logs, telemetry and errors MUST NOT contain credentials, tokens, raw provider responses or unrelated zone contents. Unrelated records read from a zone are never persisted.

### Key Entities

- **DNS connection**: Tenant- or operator-owned authorization of one zone at one provider, with encrypted credential, consent and status.
- **Desired record**: Computed name, type, value(s), TTL, purpose and requirement level for a domain.
- **DNS plan**: Immutable preview with observed-state fingerprints, changes, required approvals and expiry.
- **DNS operation**: Durable execution of a plan with per-change outcomes and before/after values.
- **Owned value**: One record value the platform created in one zone.
- **Observation**: Last public and provider state of a desired record.

## Success Criteria

- **005-SC-001**: (MVP) A tenant administrator can take a new domain to ready-to-send using only the portal and their DNS service, and an independent recipient reports SPF, DKIM and DMARC pass.
- **005-SC-002**: No test case changes or removes a value not created by the platform without its explicit approval.
- **005-SC-003**: The MVP adapter, and later all four, pass one shared contract suite against fake HTTP without real accounts.
- **005-SC-004**: Cross-tenant access to connections, plans and records is denied in integration tests; no secret appears in responses or captured logs.
- **005-SC-005**: Each provider is declared supported only after its external acceptance is recorded.

## Assumptions and Boundaries

- One zone per connection; a domain uses the connection with the longest matching zone suffix.
- The platform does not create zones, change name servers, manage DNSSEC, CAA, A/AAAA of platform hosts, or PTR/rDNS. Operators publish platform host records, including the SPF include record.
- Domain MX, submission, IMAP and autoconfig behavior belong to features 004 and 009; transport choice, return-path design and sender readiness to 002; event delivery to 003; certificates to 006.
- Migrations take the next free number when implemented (ADR 0252).

## Existing Behavior and Gap

- Ownership proof: `src/backend/Business/Email/DomainRegistrationService.cs` issues `_rystem-verification.<domain>` and verifies it ([`docs/email-domains.md`](../../docs/email-domains.md), [ADR 0011](../../adr/0011-domain-ownership.md)).
- DKIM publication values and segments: `src/backend/Domains/Email/DkimKeyIdentity.cs`; lifecycle in [ADR 0025](../../adr/0025-dkim-lifecycle.md).
- SPF/DMARC summaries only: `src/backend/Domains/Email/PublicationDiagnostics.cs` ([ADR 0021](../../adr/0021-publication-diagnostics.md)).
- Lookups are TXT only: `src/backend/Business/Email/IDomainDns.cs`, `src/backend/Infrastructures/Email/DnsDomainResolver.cs`; resolver policy in [ADR 0015](../../adr/0015-trusted-dns-resolver.md).
- Secret envelope pattern: `src/backend/Infrastructures/Email/DkimKeyProtector.cs` ([ADR 0022](../../adr/0022-dkim-key-protection.md)).
- Portal today: `src/frontend/DomainPanel.tsx`, `DkimPanel.tsx`, `DomainDiagnosticsPanel.tsx` show separate actions, only the ownership and DKIM records, no copy controls and no guided flow.
- Existing proofs expire and are renewed by the optional worker ([`docs/email-domains.md`](../../docs/email-domains.md)); DKIM requires `EmailDkim:Enabled`.
- Gap after phase 2: no DNS writes, provider credentials, return-path records, MTA-STS hosting or drift detection. The two lines above on lookups and portal describe the state before phases 0b–2.

## Open decisions (OQ-005)

| Topic | Proposed default (review) |
|---|---|
| Azure credential choice | Managed identity when the zone is in the operator's Azure directory and assigned by the platform administrator; otherwise service principal with client secret (certificate and federation later) |
| Observed values shown to the tenant | Only those relevant to the record |
| Consent and credential types | Azure managed identity or service principal with DNS Zone Contributor on the zone; Cloudflare zone-scoped API token; AWS access key of a dedicated IAM user limited to the hosted zone; Google service-account key limited to the managed zone |
| Keyless federation (AssumeRole, workload identity) | Later increment |
| Pre-existing identical records | Not adopted |
| SPF when no record exists | The value required by feature 002 for the transport, ending `~all` |
| SPF when a record exists | Offer a merged record, explicit approval only |
| DMARC when absent | `p=none`, no report address unless the tenant supplies one |
| TLS-RPT | Only when the tenant supplies a report address |
| MTA-STS | Opt-in; `testing` first; `enforce` by explicit action |
| Record TTL | 3600 s; ACME challenges 60 s (provider minimum permitting) |
| Drift | Every 6 hours; alert only |
| Records after release or revocation | Left in place; tenant may preview removal first |

## Verification

| Scenarios | Evidence |
|---|---|
| 005-AC-01–04, 16–18, 21 (MVP) | Domain tests, loopback DNS tests, admin HTTP tests, Playwright |
| 005-AC-05–07, 20 (MVP) | Protector tests, PostgreSQL restricted-role tests, admin HTTP tests |
| 005-AC-08–11, 19 (MVP) | Planner tests, provider contract suite, operation persistence tests |
| 005-AC-12–13 (later) | Planner and worker tests |
| 005-AC-14–15 (later; bounded-scope denial is MVP) | Challenge publisher tests |
| Real providers | External acceptance tasks |

See [plan](plan.md), [tasks](tasks.md), [006 TLS/ACME](../006-tls-acme/spec.md) and ADR [0252](../../adr/0252-in-house-mail-servers-and-platform-decisions.md).
