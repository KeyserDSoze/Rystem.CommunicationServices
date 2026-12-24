# Feature Specification: Portal security and onboarding

**Feature Directory**: `specs/012-portal-security-onboarding`
**Created**: 2026-12-24
**Status**: Draft. Not implemented.
**Input**: Product owner MVP priority of 2026-12-24 (the admin portal is the important part and must be secure; send from several senders with templates; legitimate mail; on Azure) and a code analysis of gaps that no other feature covers

Items marked **Proposed default (review)** are implementable as written and can be changed by the product owner. They are collected under [Proposed Defaults](#proposed-defaults-review).

## Release Scope

All stories are **MVP**. The parts listed as Later are named where they appear.

| Story | Content | Priority |
| --- | --- | --- |
| US-012-01 | Lockout-resistant sign-in and second factor (TOTP, recovery codes) | P0 |
| US-012-02 | Change, reset and recover a password | P0 |
| US-012-03 | Security headers on the portal edge | P0 |
| US-012-04 | Sending does not stop by itself | P0 |
| US-012-05 | First-run guide and "ready to send" | P1 |
| US-012-06 | Actionable errors and copyable identifiers | P1 |
| US-012-07 | Configurable public API limits (OQ-019) | P1 |
| US-012-08 | Real browser-to-mail end-to-end test | P1 |

Owned elsewhere and only referenced here: DNS records, verification and the per-domain setup stepper (005); transport, sender DNS readiness, message list and portal test send (002); display name and OpenAPI (001); templates (011); Azure deployment, role provisioning and the development stack (007); certificates (006); mailbox user authentication (009).

## User Scenarios & Testing

### User Story 1 — Sign in safely, without being locked out by strangers (Priority: P0) [US-012-01]

As an administrator, I want a second factor and throttling that an outsider cannot use against me, so the portal stays both protected and usable.

**Why this priority**: The portal controls domains, signing keys and API keys. Today a password is the only factor, and five requests a minute from anyone block the platform administrator.

**Independent Test**: Over HTTP with PostgreSQL, exhaust the sign-in limits from one client and sign in from a known browser and from another client; enrol TOTP, sign in with codes and recovery codes, and replay them.

**Acceptance Scenarios**

1. **[012-AC-01] Given** a browser that signed in successfully before, **when** another client exhausts the limits for the same account, **then** the known browser can still sign in.
2. **[012-AC-02] Given** an unknown browser, **when** failures exceed the per-client limit, **then** it receives `429` with `Retry-After` and other clients are not affected until the account-wide limit is reached.
3. **[012-AC-03] Given** the trusted admin proxy, **when** two users sign in through it, **then** they are throttled by their own addresses and a caller-supplied forwarding header changes nothing.
4. **[012-AC-04] Given** an administrator without a second factor, **when** they sign in (after replacing an initial password), **then** only enrolment, password change and sign-out are available.
5. **[012-AC-05] Given** an enrolled administrator, **when** the password is correct and no code is sent, **then** the answer is `mfa_required`; **when** the password is wrong, the answer does not reveal whether a second factor exists.
6. **[012-AC-06] Given** a code or recovery code that was already used, **when** it is sent again, **then** it is refused.
7. **[012-AC-07] Given** enrolment, **when** it is shown, **then** the secret and recovery codes are displayed once and never returned, logged or stored in the browser.

### User Story 2 — Change, reset and recover a password (Priority: P0) [US-012-02]

As an administrator or operator, I want to change my password, help a colleague who lost access and recover the platform account, without editing the database.

**Why this priority**: A lost password or authenticator currently has no way back, and the portal offers a password change only at first access.

**Independent Test**: Change a password from the portal; reset a second administrator; run the offline recovery against a database with a locked, enrolled platform administrator.

**Acceptance Scenarios**

1. **[012-AC-08] Given** a signed-in administrator, **when** they change their password from the account page, **then** all their sessions end and they sign in again.
2. **[012-AC-09] Given** two administrators of one organization, **when** one resets the other with a temporary password, **then** the target's sessions, known browsers and second factor are removed and they must replace the password and enrol again.
3. **[012-AC-10] Given** another organization's administrator, the caller's own account or the platform administrator, **when** a reset is requested over HTTP, **then** it is refused.
4. **[012-AC-11] Given** nobody can sign in, **when** an operator runs the offline recovery command with owner access, **then** the named account gets the temporary password, loses its second factor and sessions, is unthrottled, and the action is audited.
5. **[012-AC-12] Given** a serving host, **when** it starts, **then** no HTTP route or runtime database role can perform offline recovery.

### User Story 3 — Protect the portal in the browser (Priority: P0) [US-012-03]

As a platform operator, I want the portal edge to send the standard protective headers, so injected content, framing and downgrade are blocked by the browser.

**Why this priority**: Cheap protection for the most sensitive interface.

**Independent Test**: Run the real edge configuration and check headers on documents, assets, API answers and errors; run the portal in a browser under the same policy and record zero violations.

**Acceptance Scenarios**

1. **[012-AC-13] Given** any portal or administration response, including 4xx and 5xx, **when** inspected, **then** it carries each required header exactly once.
2. **[012-AC-14] Given** the built portal served with that policy, **when** all sections are exercised in light and dark theme, **then** the browser reports no policy violation.

### User Story 4 — Sending does not stop by itself (Priority: P0) [US-012-04]

As a tenant, I want sending to keep working without hidden switches, so that history and time alone never block mail.

**Why this priority**: Two defaults stop a working installation: stored history fills a fixed cap, and unrefreshed DNS proofs expire after 24 hours.

**Independent Test**: With PostgreSQL, fill a tenant with finished messages and send; start the combined host without worker flags and advance proof age past 12 and 24 hours.

**Acceptance Scenarios**

1. **[012-AC-15] Given** 10,000 finished messages, **when** a message is submitted, **then** it is accepted.
2. **[012-AC-16] Given** 10,000 unfinished messages, **when** a message is submitted, **then** it is refused as today (`503` with `Retry-After`) and other tenants are unaffected.
3. **[012-AC-17] Given** a combined host with the public API enabled and no worker flags, **when** it starts, **then** retention and DNS refresh run, or startup fails naming the missing setting.
4. **[012-AC-18] Given** a worker explicitly disabled or not renewing proofs, **when** the overview is opened, **then** it says what will stop and when.

### User Story 5 — Be guided to the first message (Priority: P1) [US-012-05]

As a new administrator, including the platform administrator, I want one checklist from organization to test message and a clear statement of whether I can send.

**Why this priority**: The platform administrator currently sees no domain, sender or key screens and has to create an organization and sign in again with its UUID.

**Independent Test**: In a browser against the real backend, a new platform administrator reaches an issued API key without leaving their session; each missing prerequisite changes the indicator.

**Acceptance Scenarios**

1. **[012-AC-19] Given** the platform administrator, **when** signed in, **then** all tenant sections are available for their own organization, and no other organization's resources.
2. **[012-AC-20] Given** a new organization, **when** the overview is opened, **then** the steps organization → domain → DNS → DKIM → sender → API key → test message are shown as done, current or blocked with a reason, derived from server state.
3. **[012-AC-21] Given** a missing or lapsing prerequisite, **when** readiness is shown, **then** the state is `blocked` or `attention` with the check that causes it and a link to fix it.
4. **[012-AC-22] Given** all checks pass, **when** shown, **then** the state is `ready`, with a copyable example request, and the text does not promise delivery or inbox placement.

### User Story 6 — Understand errors and copy identifiers (Priority: P1) [US-012-06]

As an administrator, I want to be told what went wrong and what to do, and to copy the identifiers an application needs.

**Why this priority**: A missing TXT record currently reads "Service unavailable", and the sender ID required by the API is not shown.

**Independent Test**: Provoke each error code and check the message in English and Italian; copy each identifier and send with it.

**Acceptance Scenarios**

1. **[012-AC-23] Given** a DNS record that is not published yet, **when** verification runs, **then** the portal says the record was not found, what to publish and to retry after propagation.
2. **[012-AC-24] Given** any refused administration request, **when** shown, **then** the message follows a stable code, is visible next to or above the action, and contains no raw server text.
3. **[012-AC-25] Given** senders, API keys, domains and the organization, **when** listed, **then** their identifiers are shown in full with a copy control.

### User Story 7 — Set public API limits (Priority: P1) [US-012-07]

As a platform operator, I want request limits sized for real applications, with status polling not competing with sending.

**Why this priority**: 30 requests a minute per source address, shared by send and status, stops an ordinary application after 15 messages that are each polled once.

**Independent Test**: With PostgreSQL, set low limits, exhaust one lane and call the other; restart with other values.

**Acceptance Scenarios**

1. **[012-AC-26] Given** default settings, **when** one source sends and polls, **then** the two have separate budgets of 300 and 600 per minute.
2. **[012-AC-27] Given** an exhausted send budget, **when** status is read, **then** it succeeds.
3. **[012-AC-28] Given** a value outside the allowed bounds, **when** the host starts, **then** startup fails.

### User Story 8 — Prove the whole path (Priority: P1) [US-012-08]

As a maintainer, I want one automated test where a real browser configures the service and a real request ends in a captured message.

**Why this priority**: The portal is tested only against mocked responses, so route, header, cookie and proxy mistakes are invisible.

**Independent Test**: The test itself, on a disposable local environment with no external traffic.

**Acceptance Scenarios**

1. **[012-AC-29] Given** a clean environment, **when** the test runs, **then** the browser signs in through the real edge, replaces the password, enrols MFA, adds and verifies a domain against a local DNS server, activates DKIM, creates a sender and an API key.
2. **[012-AC-30] Given** that key, **when** a message is submitted, **then** it is captured by a local mail server with the expected sender and recipients and a DKIM signature that verifies, and its status is `accepted_by_transport`.
3. **[012-AC-31] Given** a developer machine, **when** the documented command runs, **then** the portal with live reload reaches the local backend on one origin.

### Edge Cases

- Many clients behind one NAT or VPN; attacker rotating addresses; cleared cookies or a new device during an attack; copied known-browser cookie.
- Wrong server or phone clock; code used at the edge of its time step; two simultaneous submissions of one code; enrolment abandoned or repeated; last recovery code used.
- Lost Data Protection key ring (second factor unreadable: fail closed, offline recovery).
- Reset racing with the target signing in; disabled or suspended target; recovery of a suspended organization.
- Retention backlog; upgrade of a database that already holds more than 10,000 rows for a tenant.
- DNS resolver outage longer than 12 hours; release or disable during refresh.
- Clipboard unavailable; narrow screen; Italian; session expiry in the middle of the guide.
- Split Azure profiles, where the administration host does not see the flags of worker hosts.

## Requirements

### Functional Requirements

**Sign-in protection**

- **012-FR-001**: Sign-in throttling MUST separate known browsers from unknown ones, so that attempts without a valid known-browser credential cannot block a browser that has one.
- **012-FR-002**: A known-browser credential MUST be a random server-side-verified token in a `Secure`, `HttpOnly`, `SameSite=Strict` host cookie, issued only after full authentication, bound to one account, expiring, and revoked on password reset, recovery and disable.
- **012-FR-003**: Unknown browsers MUST be limited per account and client, per client and per account. Unknown account names MUST NOT consume an existing account's budget.
- **012-FR-004**: The client address MUST come from the direct peer, or from exactly one configured trusted admin proxy that overwrites the forwarding header.
- **012-FR-005**: System MUST support TOTP (RFC 6238) second factor, with replay rejection and ten single-use recovery codes stored only as digests.
- **012-FR-006**: A second factor MUST be required for every administrator in production before any other administration action.
- **012-FR-007**: TOTP secrets MUST be encrypted at rest with key material held outside the database and bound to the account.
- **012-FR-008**: Code verification MUST be throttled with the same rules as passwords, and failure answers MUST NOT disclose account or enrolment state before the password is verified.

**Password lifecycle and recovery**

- **012-FR-009**: The portal MUST offer password change, second-factor replacement and recovery code regeneration to any signed-in administrator; the last two require the current password and a code.
- **012-FR-010**: An administrator MUST be able to reset another administrator of the same organization, confirming with their own code. Self-reset and reset of the platform administrator over HTTP MUST be refused.
- **012-FR-011**: An offline command using owner database access MUST recover any administrator, including the platform administrator, without sending mail.
- **012-FR-012**: Enrolment, reset, recovery, recovery code use and regeneration MUST be audited without secrets and labelled in the portal.

**Browser protection**

- **012-FR-013**: The admin edge MUST send `Strict-Transport-Security`, `Content-Security-Policy`, `Permissions-Policy`, `Cross-Origin-Opener-Policy` and `Cross-Origin-Resource-Policy` in addition to the existing `Cache-Control`, `X-Content-Type-Options`, `X-Frame-Options` and `Referrer-Policy`, on all responses. The public email edge MUST send HSTS and `nosniff`.
- **012-FR-014**: The policy MUST forbid external origins, inline and evaluated scripts, plugins, framing and base or form redirection, and MUST be verified in a real browser.

**Sending continuity**

- **012-FR-015**: The per-tenant outbox capacity MUST count only unfinished messages.
- **012-FR-016**: Retention (ADR 0047 periods) and DNS refresh, including DKIM publication refresh, MUST be enabled by default on a combined host that serves the public API. Explicit opt-out MUST log a warning and appear in readiness. A missing required setting MUST stop startup with its name.
- **012-FR-017**: MVP deployment and development stacks MUST run both workers.

**Guide, readiness and errors**

- **012-FR-018**: The platform administrator MUST see and use every tenant section for their own organization. Cross-organization access MUST remain impossible.
- **012-FR-019**: System MUST expose a tenant-scoped readiness read model with stable check codes and the states `ready`, `attention` and `blocked`, computed on the server from current state and evidence, without message data.
- **012-FR-020**: The overview MUST show the first-run steps and readiness, resuming from server state with nothing stored in the browser. It MUST use the 005 domain setup and 002 test send when present and add no second implementation of either.
- **012-FR-021**: Every refused administration request MUST carry a stable `code`; the portal MUST map each code to a localized message with a next step and MUST NOT display server text.
- **012-FR-022**: The portal MUST show and copy organization, domain, sender, sender group and API key identifiers, and show when domain and DKIM proofs expire.

**Public limits and verification**

- **012-FR-023**: Source limits for send and status and the global authentication limit MUST be configurable within bounds, with separate send and status budgets shared across replicas. Per-key and per-tenant send limits are unchanged; per-tenant configuration is Later.
- **012-FR-024**: The public edge rate limit MUST be configurable and documented together with the application limits, which the OpenAPI description (001-FR-024) reports.
- **012-FR-025**: An automated end-to-end test MUST cover browser, edge, API, database and mail capture, with a local DNS server and no external traffic.
- **012-FR-026**: A documented command MUST run the portal in development against the local backend on one origin.

### Key Entities

- **Known browser**: Token digest, account, expiry, last use.
- **Second factor**: Protected TOTP secret, confirmation time, last accepted time step.
- **Recovery code**: Digest and use time.
- **Readiness check**: Code, state, optional expiry time and target section.

## Success Criteria

- **012-SC-001**: With the unknown-browser limits of an account exhausted, a known browser signs in on the first attempt.
- **012-SC-002**: No administration route other than enrolment, password change and sign-out answers an un-enrolled administrator in production configuration.
- **012-SC-003**: The portal runs every section under the policy with zero browser violations.
- **012-SC-004**: A tenant with more than 10,000 finished messages sends; an installation left running for 72 hours with published records still sends.
- **012-SC-005**: In a moderated run, a new platform administrator reaches a captured or delivered test message using only the portal and their DNS service.
- **012-SC-006**: The end-to-end test passes from a clean environment in CI.
- **012-SC-007**: No secret, code or token appears in responses beyond its single disclosure, in logs or in browser storage.

## Proposed Defaults (review)

| ID | Default |
| --- | --- |
| 012-PD-01 | Second factor mandatory for all administrators; can be turned off only in Development and Testing. |
| 012-PD-02 | TOTP SHA-1, 6 digits, 30 s, one step of drift; 10 recovery codes of 80 bits. |
| 012-PD-03 | Unknown browser: 5 per minute per account and client, 20 per account, 20 per client. Known browser: 5 per minute per browser. |
| 012-PD-04 | Known browser lasts 90 days, at most 10 per account. |
| 012-PD-05 | TOTP secrets protected with ASP.NET Data Protection (dedicated purpose); no new Key Vault secret. |
| 012-PD-06 | QR code drawn in the browser by one small pinned MIT-licensed library; the text key is always shown. |
| 012-PD-07 | No email-based self-service reset in the MVP. The platform administrator cannot reset other organizations' administrators; the operator uses the offline command. |
| 012-PD-08 | HSTS `max-age=31536000`, no `includeSubDomains`, no preload. `style-src` allows inline styles because the UI libraries inject them. |
| 012-PD-09 | 10,000 unfinished messages per tenant; no cap on finished rows, which retention bounds. |
| 012-PD-10 | Retention erases payloads after 30 days and rows after 90 days by default. |
| 012-PD-11 | DNS proof refresh is reported overdue with less than 11 hours of validity left. |
| 012-PD-12 | Source limits 300 send and 600 status per minute; 6,000 authentications per minute globally; edge 15 requests per second per address, burst 30. |

## Assumptions and Boundaries

- The portal stays on a private network path (007-FR-011); this feature does not rely on that for its protections.
- Recovery needs operator access to configuration and database. On Azure it runs as a one-off job; packaging belongs to feature 007.
- The account-wide limit still lets a distributed attacker delay sign-in from a new browser. Known browsers and offline recovery remain.
- WebAuthn/passkeys, administrator single sign-on, step-up for other actions, idle session timeout and per-tenant API limits are Later.
- Readiness reports configuration and recent evidence, not deliverability.

## Existing Behavior and Gap

Verified by reading the code on 2026-12-24; no behavior was executed for this analysis.

**Sign-in and passwords**

- All bootstrap sign-ins share the bucket `bootstrap-login`, whatever the username, reserved before the password is checked (`src/backend/Business/Administration/AdminSessionService.cs:31-34`); the limit is five a minute (`src/backend/Infrastructures/Administration/AdministrationMigration007.cs:34,49`).
- The source limit of 20 a minute uses the direct peer (`src/backend/Applications/Administration/AdminEndpoints.cs:47-49`), and the admin edge blanks `X-Forwarded-For` (`deploy/nginx/admin-proxy.conf:13`), so all portal users share one bucket ([ADR 0164](../../adr/0164-private-admin-ingress.md)).
- `POST /api/admin/auth/password` works for any session (`AdminEndpoints.cs:20`), but the portal shows the form only at first access (`src/frontend/App.tsx:156`). Bootstrap never resets an existing account (`AdministratorService.cs:9`); membership offers only create, enable and disable (`MembershipEndpoints.cs`). There is no reset, recovery or second factor.

**Edge headers**

- `deploy/nginx/admin-nginx.conf:72-75` already sends `Cache-Control`, `nosniff`, `X-Frame-Options` and `Referrer-Policy`. HSTS, CSP and the cross-origin and permissions headers are absent. The public edge sends only `Cache-Control` (`deploy/nginx/nginx.conf:36`).

**Continuity**

- Enqueue counts every outbox row of a tenant, finished ones included (`AdministrationMigration038.cs:74-75`), and the API answers 503 (`src/backend/Applications/Email/PublicEmailEndpoints.cs:99`). Rows are deleted only 90 days after completion (`AdministrationMigration038.cs:143-144`), so enabling retention alone still limits a tenant to 10,000 messages per 90 days.
- Retention and DNS refresh are opt-in (`OutboxRetentionHostedService.cs:16`, `DnsRefreshHostedService.cs:16`). Domain proofs last 24 hours (`PostgresDomainRegistrationStore.cs:85`) and are required to send (`AdministrationMigration024.cs:45`); DKIM publication proofs also expire and are required to sign (`AdministrationMigration017.cs:18-20`, `AdministrationMigration018.cs:64`). The Azure worker profile does set the flag when deployed (`infra/azure/network/email-workers.tf:96`).

**Portal**

- Platform sections are overview, organizations and audit (`src/frontend/PortalNavigation.tsx:5`, `App.tsx:172-173`). The restriction is in the portal only: the domain, DKIM and API key stores accept any enabled administrator who completed first access (`PostgresDomainRegistrationStore.cs:219-231`).
- Any status other than 400, 401, 403, 409 and 429 reads "Service unavailable" (`App.tsx:65-66`), including 422 for a missing record (`DomainEndpoints.cs:85,129`). Admin errors have no code.
- The sender list shows no ID (`SenderPanel.tsx:32-35`); it appears only as unlabelled text in API key grants (`KeyPanel.tsx:86`). Proof expiry is not shown.

**Testing**

- Playwright serves the export with a Python file server and intercepts API calls (`src/frontend/playwright.config.ts:6`, [`docs/frontend.md`](../../docs/frontend.md)). There is no development proxy; the backend's development URL uses port 8081 (`src/backend/Applications/Program.cs:243`), which is also the Expo default.

**Public limits**

- 30 per minute per source bucket is fixed in SQL (`AdministrationMigration026.cs:9,29`) and used by send and status (`PublicEmailEndpoints.cs:44,154`). Global authentications are fixed at 600 a minute (`AdministrationMigration023.cs:32`), sends at 60 per key and 200 per tenant (`AdministrationMigration025.cs:50`). Features 001, 007 and 010 mention the limit; 007-FR-012 fixes caller identity behind proxies; none makes it configurable (OQ-019 assigns that to 012).

## Verification

| Scenarios | Evidence |
| --- | --- |
| 012-AC-01–03 | Policy tests, PostgreSQL HTTP tests, admin edge smoke |
| 012-AC-04–12 | TOTP tests, HTTP and role tests, offline command test, Playwright |
| 012-AC-13–14 | Edge smoke, deployment probe, Playwright under the real headers |
| 012-AC-15–18 | PostgreSQL enqueue tests, host startup tests |
| 012-AC-19–25 | HTTP tests, Playwright |
| 012-AC-26–28 | PostgreSQL ingress tests, edge render tests |
| 012-AC-29–31 | End-to-end run |

See [implementation plan](plan.md), [tasks](tasks.md) and [evidence matrix](../evidenze.md).
