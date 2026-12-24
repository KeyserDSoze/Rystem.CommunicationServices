# Email domain registration and DNS verification (#25)

Use an authenticated administrator after first access, with same-origin session cookie and a valid X-CSRF-TOKEN for POST requests.

| Method | Path | Result |
|---|---|---|
| GET | /api/admin/email/domains?limit=50 | Own-tenant domain list, UUID cursor `after`, limit 1–100 |
| POST | /api/admin/email/domains | Register pending domain |
| POST | /api/admin/email/domains/{id}/verify | Check ownership using DNS |
| POST | /api/admin/email/domains/{id}/enabled | Enable or disable domain |
| POST | /api/admin/email/domains/{id}/release | Irreversibly retire registration and release ownership |

Register with JSON `{"name":"example.com"}`. Response 201 includes tenantId, id, name, txtName, txtValue, verified (false initially), verifiedUntil (null initially), enabled (true initially), claimed (false initially). Copy the returned TXT owner/value into your DNS provider:

```text
Type: TXT
Name: _rystem-verification.example.com
Value: rystem-verification=<the exact value returned by the API>
```

The example is a placeholder, not a valid token. Some DNS providers require only the relative owner `_rystem-verification`. After propagation, call the verify endpoint. Do not send proof values in the verification request: the backend queries DNS directly. 200 means the exact record was found and exclusive ownership acquired/renewed; the proof is current for 24 hours. 422 means proof missing/mismatched and freshness is cleared. 503 means DNS unavailable; prior freshness is not extended. 409 means duplicate registration, maximum 100 names per tenant, ownership conflict or stale verification attempt. 404 means unknown/foreign domain. 401/403 indicate missing session/insufficient privilege; 400 invalid input/CSRF. 

The challenge is public DNS data. Each registration has its own token. Pending domains do not reserve ownership globally; after verification the first owner keeps the claim even when proof expires or is removed. Explicit release is now supported; no automatic transfer. Keep the TXT record in place. The system uses the configured system resolver; real DNS validation and periodic rechecks are pending #26. SPF/DKIM/DMARC, senders and API keys are not implemented by this increment. 

Upgrade to schema 13 offline and update role grants per [database runtime](database-runtime.md). Domain audit events are stored in email_domain_audit. See ADR 0011.

## DNS records and guided setup

The portal lists every record a domain needs with its status and remedy, and leads from registration to ready to send: see the [tenant guide](dns-records.md), [admin API](admin-api.md#dns-records) and [ADR 0262](../adr/0262-tenant-dns-records-and-manual-setup.md). Its check reads through the same trusted resolver and the same budgets as verification, and records no proof. With a connected DNS provider zone the platform can also [publish the records](dns-providers.md) after a preview and confirmation; the proofs are recorded the same way.

## Lifecycle (#29)

POST to /{id}/enabled with JSON `{"enabled":false}` to disable or `{"enabled":true}` to enable. Success returns 204. Disable clears proof freshness but retains an acquired claim. Enable requires a new successful verification before sending can be authorized. Disabled domains cannot be verified (409). Repeating an unchanged state returns 204 with no duplicate audit.

POST to /{id}/release to permanently retire that registration (204). This clears its claim, enabled state and proof, and invalidates outstanding DNS lookups. The retired ID is no longer listed or usable; subsequent operations on it return 404. To register the name again use POST with the name: the API issues a new ID and TXT challenge. Old sender/key relationships must never follow the name. Another tenant still needs its own DNS proof to claim the name. No physical deletion or implicit transfer.

Current registrations are limited to 100 and retained identities to 1000 per tenant. The total cap includes retired identities until a retention policy is implemented. All lifecycle operations require authenticated tenant administrator and CSRF. Audit is transactional. See ADR 0012. DNS diagnostics and automated refresh are #30/#31.

## Manual verification limits (#32)

The verify endpoint allows ten DNS attempts per tenant per fixed one-minute window, across all its domains and administrators. A separate process-wide limit allows eight concurrent manual verification operations without queuing. Exceeding either returns HTTP 429 with Retry-After: 60. Missing proof and DNS outages consume a reserved attempt. Restarting or switching API replicas does not reset the tenant budget. The concurrency cap is per process, not distributed.

The real DNS adapter is exercised against a deterministic loopback UDP responder in CI, including multisegment TXT, unrelated owner names, aliases, NXDOMAIN, NODATA and SERVFAIL. System resolver configuration remains operator-controlled; no client-supplied resolver. This does not yet verify public DNS, DNSSEC, TCP fallback or deployed resolver trust. Automatic refresh is now implemented (#34); public-zone/deployment policy remains #35. Upgrade offline to schema 13 and apply the new tenant grants.

## Periodic refresh (#34)

Opt in only with a trusted resolver: set EmailDns__RefreshEnabled=true and ConnectionStrings__PostgresDnsWorker to the dedicated EXECUTE-only role described in [database runtime](database-runtime.md). A combined host serving the public API enables it by default, with DKIM publication refresh, and needs the same connection and resolver or an explicit `EmailDns__RefreshEnabled=false` ([ADR 0254](../adr/0254-continuity-of-sending.md)); elsewhere the default is disabled. The hosted worker processes previously claimed, enabled domains in active organizations, never initial claims. Each job is persisted with a 60-second lease and verification version; replicas cannot hold the same live lease. Expired work can be recovered after restart.

| DNS result | Proof | Next attempt |
|---|---|---|
| Exact TXT | Valid 24h | 12h |
| Missing/mismatch | Cleared | 1h |
| Unavailable | Not extended | 15m |

Manual verification, domain state transitions and tenant suspension/reactivation invalidate outstanding work. System audit identifies refresh outcomes without an administrator actor. The worker handles one job per process at a time and is not a distributed global request limiter. Public-zone policy, deployment resolver trust, DNSSEC and TCP fallback still require #35. Do not treat this as production readiness.

## Trusted resolver configuration (#36)

Set EmailDns__ResolverAddress to the numeric IPv4/IPv6 address of an operator-controlled recursive resolver. EmailDns__ResolverPort defaults to 53. Production administration refuses startup without a valid explicit endpoint; Development/Testing can fall back to system DNS when no endpoint or strict policy is configured. The HTTP client never chooses the resolver. Manual verification and periodic refresh share the same configured adapter.

Set EmailDns__RequireAuthenticatedData=true to require the AD flag from the trusted DNSSEC-validating resolver; unsigned or unauthenticated responses are then treated as unavailable, without renewing freshness. This is optional and false by default. It is not local DNSSEC validation. Keep the resolver/network path trusted, allow UDP and TCP to its configured port, and validate bogus-signature rejection in deployment. TCP fallback after a truncated UDP response is covered by loopback tests. Public suffix/private-zone policy and real deployment DNSSEC/egress validation remain #37.

## Domain admission policy (#38)

A name must be below a known registrable public suffix, not a bare public suffix. The bundled Public Suffix List includes both ICANN and PRIVATE rules, including wildcard and exception rules. Unknown roots and special-use zones are denied; a domain under a private-section suffix (for example a tenant-owned subdomain of a hosting platform) still needs its own TXT proof. The PSL is a conservative boundary, not evidence that DNS is public, mail is routable or ownership is valid.

Production cannot allow test domains. Testing allows .test/.example fixtures by default; Development requires EmailDns__AllowTestDomains=true to allow those fixtures. All other policy checks remain active.

A previously claimed but now disallowed name is returned with policyAllowed=false, verified=false and verifiedUntil=null, even before its stored proof is cleared. Manual verification returns 422 without a DNS query; the periodic worker likewise clears freshness without a DNS query on its next due attempt. The existing claim remains until explicit release. These outcomes use the existing missing-proof audit actions (meaning no acceptable proof). Pending and disabled names are still subject to admission; release remains available. Future authorization and dispatch must re-evaluate policy as well as current DB state.

The pinned PSL snapshot and MPL-2.0 license are in src/backend/Domains/Email/PublicSuffix. The snapshot is not fetched at runtime. Reviewed refresh and real public resolver/deployment gates remain #39. See ADR 0016.

## Distributed DNS budget (#40)

All HTTP replicas and periodic workers share a PostgreSQL fixed-window budget per application schema: 120 logical verification attempts/minute total, at most 90 from either manual or automatic lane. This reserves 30 slots for the other lane, in addition to the existing manual 10/minute per tenant and eight concurrent manual operations per process. A denied manual attempt returns 429 with Retry-After: 60; a denied worker claim leaves the domain due and retries on the normal idle cadence. Restarting a replica does not reset counters. Budget denial does not consume tenant quota or advance verification versions. Reserved operations may consume capacity even if no DNS packet is sent (policy rejection/cancellation); the budget is not a DNS packet limiter. Schema 13 requires the new restricted function grant. See ADR 0017.

PSL maintenance (#41): see [maintenance guide](psl-maintenance.md). CI checks the snapshot bytes and UTC check age (maximum 30 days); weekly read-only candidate workflow downloads from the official endpoint for review. Runtime uses the embedded list only. Actual deployed DNS trust remains #42.

DNSSEC laboratory (#43): the dedicated CI job exercises real cryptographic validation with BIND and Unbound, using a local trust anchor. See [lab guide](dnssec-lab.md). Production public root-chain, resolver and network trust remain #44.

## SPF and DMARC publication diagnostics (#46)

POST /api/admin/email/domains/{id}/diagnostics with X-CSRF-TOKEN and a ready administrator session. Requires a currently claimed, enabled, verified, policy-allowed domain in the actor's active tenant. No caller-supplied DNS name. Returns 404 for a foreign/retired identity, 409 for unavailable ownership or stale domain state, 403 for stale actor, and 429 with Retry-After: 60 for exhausted capacity. Two logical DNS attempts are reserved atomically from the existing tenant and global manual budgets, with the same process semaphore as verification. A failure to reserve both rolls back both. No mutation of domain proof, version, lease or schedule; the actor and domain version/freshness are rechecked after DNS. DNS unavailability is a per-record observation in a 200 response.

Example response shape:

```json
{
  "domainId": "00000000-0000-0000-0000-000000000001",
  "scope": "exact-owner-publication-only",
  "spf": {"status": "present"},
  "dmarc": {"status": "present", "policy": "reject", "dkimAlignment": "s", "spfAlignment": "r", "testMode": "n"}
}
```

SPF checks the exact domain TXT for the v=spf1 version marker (missing/present/multiple/unavailable); present is NOT syntax validation or authorization of an IP. DMARC checks _dmarc.<domain> for the first version tag and summarizes a single record's p, adkim, aspf and t tags; duplicate/malformed selected records are reported distinctly. Absent p is null; defaults for the summarized alignment and test tags are r/r/n. Unknown tags and full grammar are not evaluated. Raw DNS strings and reporting addresses are not returned. No inherited policy discovery, SPF mechanism evaluation, DKIM signing, or authentication pass/fail. RFC 7208 and RFC 9989 are the references; actual DNS tree walk, alignment and envelope/relay evaluation remain #48, keys #47. This is diagnostic only and never authorizes sending.

DKIM cryptographic foundation (#49): see [DKIM keys](dkim-keys.md). RSA key generation and protected envelope are implemented; no key issuance API, persistence or signing yet. #50/#51 remain.

Update (#61): schema 18 extends the optional DNS worker with active DKIM selector refresh when DKIM is enabled, using the same distributed budget and a sequential domain-then-selector loop. See docs/dkim-keys.md and ADR 0028.
