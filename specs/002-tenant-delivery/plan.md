# Implementation Plan: Tenant-selected delivery

**Branch**: `main` | **Feature Directory**: `specs/002-tenant-delivery` | **Date**: 2026-12-24 | **Spec**: [spec.md](./spec.md)

## Summary

Turn the single configured relay into a per-tenant choice behind `ITransportSelector`, managed from the portal; split outbox messages into delivery units with per-recipient outcomes; add aligned return paths, sender readiness, unsubscribe headers, a portal message list and test send; and add the in-house direct-MX engine in the new `src/backend/MailHost` host with role `delivery`, enabled only after a preflight. Keep the existing fence-before-handoff model: nothing that may have reached a peer is ever retried.

**MVP**: relay and direct-MX on Azure (or with an external delivery host). **Later**: MTA-STS, DANE, complaints, dedicated pools, automatic pause. The TLS policy, pool and feedback text below marks later items.

## Technical Context

**Language/Version**: .NET 11; SDK selected by `global.json`
**Primary Dependencies**: MailKit/MimeKit (client-side SMTP and MIME), DnsClient 1.8.0 (MX, A/AAAA, TLSA), .NET TLS and cryptography, Npgsql
**Storage**: PostgreSQL for configuration, delivery units, limits and policy cache; content through `IContentStore` once 001 provides it
**Testing**: xUnit domain/use-case/infrastructure tests, scripted in-process SMTP peer, loopback DNS fixture, isolated Postfix lab, Playwright
**Target Platform**: Azure for the MVP, Linux containers; `delivery` on a VM/scale set or an external host where port 25, a static address and PTR are available
**Project Type**: Modular monolith with a separate mail protocol host
**Performance/Scale**: NEEDS CLARIFICATION (OQ-012); defaults in 002-FR-028 are safety limits, not capacity claims
**Constraints**: No silent duplicates; no implicit fallback; no payload, credential or protocol logging; disabled by default

## Constitution Check

- [x] Domain boundaries are preserved: pure rules in `Domains/Mail`, ports and use cases in `Business/Mail`, adapters in `Infrastructures`, sessions and composition in `MailHost`.
- [x] TDD and integration coverage are planned.
- [x] Tenant isolation and deny-by-default behavior are covered.
- [x] Secrets are encrypted and redacted; payload retention stays as ADR 0047.
- [x] Uncertain outcomes, retries and deployment evidence are explicit.
- [x] ADRs and docs are listed in the tasks.

## Design and Research

### Hosts and roles

- `MailHost` is new (this feature creates it; 004 and 009 add roles). `MailHost:Role=delivery` runs the delivery worker. It exposes only a health endpoint, no mail listener.
- The delivery role claims units of all three kinds. The existing `OutboxDispatchHostedService` in `Applications` keeps working for `platform_relay` only, so current deployments continue without `MailHost`. Both use the same claim function with a kind filter; `SKIP LOCKED` prevents double claims.
- Database capability `ConnectionStrings:PostgresDelivery`: execute-only functions, validated at startup like `PostgresOutboxWorkerStore.ValidateAsync`.

### Selection

```csharp
public enum TransportKind { PlatformRelay = 1, TenantRelay = 2, Direct = 3 }
public sealed record TransportSelection(Guid TenantId, TransportKind Kind, long ConfigurationRevision,
    long PolicyRevision, Guid? IpPoolId, TimeSpan RetryWindow);
public enum TransportSelectionStatus { Selected, NotConfigured, NotAllowed, Unavailable }
public sealed record TransportSelectionResult(TransportSelectionStatus Status, TransportSelection? Selection);
public interface ITransportSelector
{
    Task<TransportSelectionResult> SelectAsync(Guid tenantId, CancellationToken ct);
    Task<TransportSelectionResult> ResolveAsync(Guid tenantId, TransportKind kind, CancellationToken ct);
}
```

`ITransportSelector` results also carry the return-path mode. Enqueue reads the selection inside `rystem_api_key_outbox_enqueue` (atomic snapshot of the kind); the public API maps the new status to `409 {"code":"transport_not_configured"}`. An exact idempotent replay returns the original ID regardless of the current selection.

### Return path, readiness and DNS

- `Domains/Mail/ReturnPathAddress` encodes and parses `b+<32 hex>@<label>.<domain>`. Tokens are stored per delivery unit and erased with payload purge.
- `Domains/Mail/SenderDnsRequirements` is a pure function of kind, return-path mode, domain and platform settings, producing the matrix records (DKIM records stay owned by the DKIM lifecycle). 005 consumes it to build its desired record set.
- `SenderReadinessService` looks records up through `IDnsLookup` (owned by 005), stores observations and refreshes them with the existing DNS refresh worker. Enqueue checks the stored readiness for `direct` (`sender_domain_not_ready`), and the handoff fence checks it again. SPF evaluation is bounded to the 10-lookup limit and only verifies that the required include or address is authorized.

### Headers and unsubscribe

- The send request gains `unsubscribe: {mode, url?, mailto?}`, normalized and fingerprinted as below. `hosted` requires exactly one To recipient and no Cc or Bcc. Violations are `400 invalid_unsubscribe`.
- Header: `List-Unsubscribe: <url>, <mailto:…>` (URL first, absent values omitted). `List-Unsubscribe-Post: List-Unsubscribe=One-Click` whenever there is an HTTPS URL.
- `MimeKitEmailComposer`, the signed header list in `DkimMimeSigner` and the transport allow-list gain both headers; all three change together with tests.
- The normalized mode, URL and `mailto` are stored as payload fields, compared on replay, used by the worker to rebuild the submission, and purged with the payload. URLs may identify recipients and are never logged.
- Public `GET/POST /api/email/unsubscribe/{token}`: anonymous, budgeted, no cookies, identical answer for unknown or expired tokens. `GET` renders a static confirmation form. The public edge in `deploy/nginx/` needs the route. Tables `email_unsubscribe_tokens` (hash, tenant, sender address, recipient, expiry) and `email_unsubscribes` are separate from suppressions because their effect is narrower.

### Fingerprint v5

Used whenever `unsubscribe` is present; an omitted or `null` member means absent and leaves v1–v3 unchanged. Planned as v4; schema 64 gave that number to submitted mail, so this is v5. The layout is [001's v3](../001-outbound-content/plan.md#fingerprint-v3) with the tag `rystem.email.submission.v5`, followed by:

```text
lp(mode) lp(url|"") lp(mailto|"")
```

A templated request uses `rystem.email.template-request.v2`: 011's v1 layout under that tag, followed by the same three fields.

| Value | Accepted input | Normalized form |
| --- | --- | --- |
| object | `mode` required; `url` and `mailto` optional, `null` equals omitted; other or repeated members rejected | — |
| `mode` | exactly `hosted` or `custom` (case-sensitive) | unchanged |
| `hosted` | neither `url` nor `mailto` | both encode as `""` |
| `custom` | at least one of `url`, `mailto`; an empty string is invalid | absent one encodes as `""` |
| `url` | 1–900 characters, all in `0x21`–`0x7E` except `<`, `>`, `"`, `\`; starts with `https://` in any case; no `#`; authority (up to the first `/` or `?`) is `host[:port]`, with no user info; host is an ASCII DNS name of at least two labels, valid under `DomainName` rules, not an IP literal, no trailing dot; port 1–65535 without leading zero | `https://` + lower-cased authority + the rest byte for byte |
| `mailto` | one bare address, without `mailto:` scheme, display name or query | `SenderAddress.Normalize` (local part case kept, domain lower-case ASCII) |

There is no trimming, Unicode normalization, percent encoding or decoding, default-port removal or added `/`. Do not use `System.Uri` canonicalization: it would tie fingerprints to the runtime. In the header only, every `mailto` local-part character other than ASCII letters, digits and `-._~+` is percent-encoded (RFC 6068); the fingerprint uses the unencoded normalized address. Pinned test vectors cover each row. Size and character rules are **Proposed default (review)**.

### Templates and the hosted link

`Business/Mail/IHostedUnsubscribeLinks.Create()` returns a random 256-bit token (base64url) and `<public base URL>/api/email/unsubscribe/<token>`. It writes nothing. For a templated request (011 send flow):

1. Parse and authorize as 011 does; normalize `unsubscribe`.
2. Compute the request fingerprint from what the caller sent (the variables never include the link) and decide replay. A replay ends here: no token is created.
3. Read the template.
4. Set the system value `@unsubscribeUrl` (never part of the variables): with `hosted`, the URL of a newly created link; with `custom`, the normalized `url`, or with only `mailto` the header's `mailto:` URI. Render and build the submission with the options and token.
5. The templated enqueue passes the token to the inline enqueue, which stores the message, the token (payload field, needed for the headers at dispatch) and the token hash in one transaction. On a lost race or any failure the token is discarded and never resolves.

The stored content fingerprint of such a message covers the rendered bodies, link included. It is only the worker's integrity check: templated replay is decided by the request fingerprint alone, before the inline enqueue's content comparison. Concurrent first requests therefore still yield one message.

Without `unsubscribe` the system value is missing (011 rules apply). An inline (non-templated) hosted request gets the headers only. Preview and template test send are defined by 011 and create no token.

The enqueue functions check unsubscribes at acceptance, after suppression, and return a status that the public API maps to `409 {"code":"recipient_unsubscribed"}`.

### Portal message list and test send

- Tenant-scoped functions list and read outbox, units and recipients with keyset paging; events come from the 003 `IMailEventReader`. API key status scoping (ADR 0045) is unchanged.
- Test send cannot reuse `rystem_api_key_outbox_enqueue`, which requires a key and grant. Add an `origin` column (`api_key` | `portal_test`), nullable key ID for tests, and `rystem_admin_outbox_test_enqueue`, which checks the administrator, tenant, sender, domain, suppression and quota. Claim, begin, status and retention treat the origin explicitly. Rejected: a hidden API key per tenant.

### Preflight

The web application has a different egress path from the delivery host, so the node runs the checks. The portal writes a preflight request; each node runs the seven checks of 002-FR-047 for its local addresses and stores results with fixed codes. Nodes publish a heartbeat with their addresses and kinds. The egress address comes from a configured HTTPS echo endpoint (`EmailDelivery:EgressCheckUrl`), compared with what probe servers echo in EHLO when they do. Staticness cannot be detected and is an audited operator confirmation. Direct availability is a platform setting that SQL refuses to turn on without a fresh passing result.

### External delivery host

Same image and role. Needs: PostgreSQL over a private path (VPN or equivalent) with `sslmode=verify-full`, the content store, DKIM and credential keys as protected files, synchronized clock and the `PostgresDelivery` capability only. It is configured with kinds `direct` (and optionally relays). Azure keeps the web application, relay dispatch and bounce listener (inbound 25 is separate from the outbound restriction).

### Delivery units and state

Table `email_outbox_deliveries` (tenant, message, delivery ID, kind, recipient ordinals, domain, state, attempt count, next attempt, expiry, lease, return-path token, last reply code, enhanced status, reason, TLS level, completion time), cascade-deleted with the message. Per-recipient state lives in `email_outbox_recipients` (tenant, message, ordinal, delivery ID, state, codes, updated time).

```text
pending → leased → handing_off → accepted | rejected | uncertain | pending (deferred)
pending/leased → expired | failed
lease expiry: leased → pending, handing_off → uncertain
accepted/uncertain → bounced (trusted feedback only)
```

Restricted functions: `rystem_delivery_claim(kinds)`, `rystem_delivery_begin(...)` (current authorization snapshot, suppression, DKIM revision, policy/configuration revision; returns the token), `rystem_delivery_complete(...)` (per-recipient results, next attempt, 5.1.1 suppression and event append in one transaction), `rystem_delivery_release(...)` (limit wait, no attempt consumed). Existing rows migrate to one `platform_relay` unit; historical states are preserved. The `attempt_count <= 5` rule in `OutboundEnvelope.TryCreate` and SQL is replaced by the retry window. Migrations take the next free number. `TenantDatabase.ValidateAsync` and `RuntimeDatabaseGuard` object lists must be updated in the same change as each new table or function.

### Ambiguity boundary

| Where it failed | Message data possibly accepted | Result |
|---|---|---|
| DNS, connect, greeting, EHLO, STARTTLS, TLS policy, AUTH | No | try next host, else `deferred` (or `rejected` for permanent DNS outcomes) |
| Before the fence, process loss | No | lease expires, `pending` |
| `MAIL`/`RCPT`/`DATA` negative reply | No | `4xx` deferred, `5xx` rejected |
| Disconnect or timeout after fence, before any message byte | No | `deferred` |
| Disconnect, timeout or unparsable reply after message data started | Yes | `uncertain` |
| Final reply `2xx` / `4xx` / `5xx` | Known | `accepted` / `deferred` / `rejected` |
| Process loss after fence, or completion not stored | Unknown | recovery marks `uncertain` |
| Failure after `2xx` (QUIT, TLS shutdown) | Accepted | `accepted` |

MailKit supports the needed hooks (`LocalEndPoint`, `LocalDomain`, certificate callback, per-recipient rejection override, upload progress, connect over an existing socket). "Message data started" is taken from upload progress; any doubt is `uncertain`. Task T041 pins this with the scripted peer; if MailKit cannot express the boundary, a bounded in-house client session replaces it behind `IDeliveryTransport` without changing the contract.

After the fence only one host is used in an attempt. Before the fence the engine may try the next candidate. A `5xx` greeting or EHLO reply moves to the next host and defers if none works.

Lease: 2 minutes for setup, renewed to 7 minutes at the fence (above the 5-minute final-reply timeout). Shutdown stops claiming and drains within the stop grace period; unfinished fenced attempts become `uncertain`.

### MX and addresses

MX routing uses `IDnsLookup`, owned by 005 (`Business/Mail/Dns/IDnsLookup.cs`, implemented in `Infrastructures/Email/DnsDomainResolver.cs`); this feature defines no DNS port. It needs results `Ok | NoData | NxDomain | Unavailable` with an authenticated-data flag, the record types MX, A, AAAA, TXT and PTR (later TLSA; 005's list has no PTR or TLSA yet), and the operator resolver of ADR 0015. `Domains/Mail/MxPlan.cs` orders and bounds candidates; `PublicAddressPolicy` rejects private, loopback, link-local, carrier-grade NAT, multicast, documentation, reserved and mapped forms.

### TLS policy

Order (DANE and MTA-STS are later; the MVP is opportunistic only): DANE (if enabled and authenticated TLSA) → MTA-STS `enforce` → opportunistic. MTA-STS fetch uses `https://mta-sts.<domain>/.well-known/mta-sts.txt`, no redirects, 64 KiB cap, verified certificate, public address only; `max_age` capped at 31557600 seconds. Rejected alternative: requiring verified TLS everywhere (loses mail to many legitimate hosts).

### Credentials

`ITransportCredentialProtector`, AES-256-GCM, envelope version 1, configured key `EmailDelivery:CredentialKeyId` / `EmailDelivery:CredentialKey`, associated data as in 002-FR-006, following [ADR 0022](../../adr/0022-dkim-key-protection.md). The API process needs the key to encrypt and the delivery role to decrypt.

### Feedback

The 004 bounce-only slice receives mail for return-path hosts and the feedback address and calls `IFeedbackReportHandler`. `FeedbackReportService` implements it: recognize the recipient, extract the report with `DsnMimeExtractor` and `DeliveryStatusReportParser`, resolve the token for 30 days after completion, apply `delivered`/`deferred`/`bounced` to the token's recipients only, suppress for `5.1.1` and append events, through restricted functions. A token proves only that the reporter saw the envelope, so this is a lower-trust path: `TrustedDsnApplication` and the private collector path (`EmailSmtp:DsnReturnPath`) are unchanged. Complaints (002-FR-052, [ADR 0279](../../adr/0279-spam-complaints.md)): `ComplaintService` reads the ARF report, verifies its DKIM signature against the platform allow list (keys via `IDnsLookup`) and only then records it through `rystem_feedback_complaint`, which decides suppression, event and count.

### Configuration and API

Deployment configuration (node): `MailHost:Role`, `EmailDelivery:Enabled`, `EmailDelivery:Kinds`, `EmailDelivery:LocalAddresses`, `EmailDelivery:ResolverAddress`, `EmailDelivery:EgressCheckUrl`, `EmailDelivery:DaneEnabled` (later), credential key, DKIM key. Portal platform settings: platform relay, bounce host, SPF include host, return-path label, probe domains, blocklist zones, direct availability. Lab-only: `EmailDelivery:LabAllowPrivateDestinations`, `EmailDelivery:LabPort`, `EmailDelivery:LabSkipPreflight`, rejected outside Development/Testing.

| Route | Actor | Purpose |
|---|---|---|
| `GET /api/admin/email/transport` | Tenant admin | Selection, allowed kinds, relay settings (`passwordSet` only), return-path mode, retry window, pause state, revision |
| `PUT /api/admin/email/transport` | Tenant admin + CSRF | Save with `expectedRevision`; password omitted keeps the stored one only if host, port, TLS and username are unchanged |
| `POST /api/admin/email/transport/test` | Tenant admin + CSRF | TLS and authentication check, fixed result codes |
| `GET/PUT /api/admin/email/delivery/organizations/{id}` | Platform admin | Allowed kinds, pool, limits, pause |
| `GET/PUT /api/admin/email/delivery/settings`, `.../platform-relay`, `POST .../platform-relay/test` | Platform admin | Platform settings and relay; direct availability |
| `GET/POST /api/admin/email/delivery/preflight` | Platform admin | Request and read checks per node and address |
| `GET/POST /api/admin/email/delivery/pools`, `POST .../pools/{id}`, `.../pools/{id}/addresses`, `.../addresses/{id}` | Platform admin | Pools, addresses, warm-up |
| `GET /api/admin/email/sender-readiness`, `POST .../{domainId}/check` | Tenant admin | Required records and observed status |
| `GET /api/admin/email/messages`, `GET .../{id}`, `POST .../test` | Tenant admin | List, detail, test send |
| `GET/POST /api/email/unsubscribe/{token}` | Anonymous | One-click unsubscribe |

Portal: `DeliveryPanel.tsx` (tenant transport and readiness), `MessagesPanel.tsx` (list, detail, test send) and `DeliveryPlatformPanel.tsx` (platform relay, settings, preflight, pools), EN/IT, password fields cleared after use, no browser storage.

### Test lab

- **Scripted peer** (`tests/backend/MailHost.Tests/ScriptedSmtpPeer.cs`): in-process TCP/TLS server that can reply, delay, truncate or disconnect at any phase and records transmissions.
- **DNS**: loopback DNS fixture as in `DnsDomainResolverTests`, extended with MX/A/AAAA/TLSA.
- **Postfix peer**: `tools/smtp/run-direct-lab.sh`, reusing `tools/smtp/postfix`, internal Docker network, a second address range for IPv6 where the runner supports it, no published port, no external mail.

## Project Structure

```text
src/backend/Domains/Mail/{TransportKind,ReturnPathAddress,SenderDnsRequirements,UnsubscribeRequest,DeliveryOutcome,SmtpReplyClassifier,RetrySchedule,MxPlan,PublicAddressPolicy,MtaStsPolicy,TlsaMatcher,WarmupSchedule}.cs
src/backend/Business/Mail/{ITransportSelector,IDeliveryTransport,ITransportConfigurationStore,ITransportCredentialProtector,IDeliveryStore,IIpPoolStore,IDeliveryLimiter,IMtaStsPolicyProvider,IFeedbackReportHandler,IHostedUnsubscribeLinks,IMessageQueryStore,IPreflightStore,DeliveryService,TransportConfigurationService,SenderReadinessService,FeedbackReportService,PortalTestSendService,UnsubscribeService}.cs
src/backend/Infrastructures/Mail/{PostgresTransportConfigurationStore,PostgresDeliveryStore,PostgresIpPoolStore,PostgresDeliveryLimiter,TransportCredentialProtector,MtaStsPolicyProvider,SafeSocketConnector,PostgresMessageQueryStore,PostgresPreflightStore,PostgresReturnPathStore,ArfReportParser}.cs
src/backend/Infrastructures/Email/{MailKitEmailTransport,MimeKitEmailComposer,DkimMimeSigner}.cs
src/backend/Infrastructures/Administration/AdministrationMigration*.cs
src/backend/Applications/Email/{TransportEndpoints,DeliveryPlatformEndpoints,SenderReadinessEndpoints,MessageAdminEndpoints,UnsubscribeEndpoints,PublicEmailEndpoints}.cs
src/backend/MailHost/{MailHost.csproj,Program.cs,MailHostRole.cs}
src/backend/MailHost/Delivery/{DeliveryConfiguration,DeliveryHostedService,RelayDeliveryTransport,DirectDeliveryTransport,PreflightRunner}.cs
src/frontend/{DeliveryPanel,MessagesPanel,DeliveryPlatformPanel}.tsx
src/frontend/tests/{delivery,messages,delivery-platform}.spec.ts
tests/backend/Domains.Tests/Mail/
tests/backend/Applications.Tests/Mail/
tests/backend/MailHost.Tests/
tools/smtp/run-direct-lab.sh
deploy/compose.delivery.yml
```

**Structure Decision**: paths above. Outbox classes stay in their current `Email` folders and are changed in place.

## Risks and Rollback

- The unit/recipient migration changes claim, begin, complete, status, retention and bounce functions at once. Test from empty and from schema 38 data; keep old function behavior until the new worker is green.
- A wrong classification can duplicate mail. Every new failure path defaults to `uncertain`.
- The MVP depends on 001 (HTML dispatch fix, envelope lists), 003 (event outbox) and the bounce-only MVP slice of 004; 005 publishes records and 007 packages `delivery` and the bounce listener. Without the 004 slice, preflight check 5 fails and direct stays disabled.
- A relay may rewrite the envelope or content; readiness cannot detect it, so external acceptance inspects received headers.
- Shared IP reputation affects all tenants; keep `direct` disabled per tenant by default and provide pause.
- DNS or MTA-STS outages can delay mail; they must never weaken a cached policy.
- Rollback: disable `EmailDelivery:Enabled` and stop `MailHost`; direct and tenant-relay units stay queued until they expire and are not sent through another path. Do not roll back migrations destructively.

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
| Separate `MailHost` process | Needs its own source addresses, egress rules and scaling (ADR 0252). | Running direct-MX inside the web container ties port 25 egress and IPs to UI/API releases. |
| Delivery units and recipient rows | Per-recipient retry and outcomes are required. | One state per message cannot retry one recipient without resending to others. |
