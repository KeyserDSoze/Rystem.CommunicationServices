# ADR 0262 — Tenant DNS records: consent, custody, ownership, conflicts and providers

Status: accepted for specification 005. Implemented: shared lookup, desired records, planner, guided manual setup (phases 0b–2, schema 49) and, for Azure DNS only, connections, preview and apply (phases 3–5, schema 52). The other providers, undo and drift (phases 6–7, schema 55) follow in [ADR 0263](0263-dns-provider-adapters.md). The Azure adapter is not verified against Azure. The product owner has not reviewed the provider defaults (OQ-005).

## Context

To send mail that receivers trust, an organization has to publish an ownership proof, DKIM keys, SPF and DMARC in a zone the platform does not control. The portal showed two of these records on separate screens, without copy controls or a way to tell what was wrong.

## Decision

**The server computes the records.** `Domains/Mail/Dns` composes them from the domain, its DKIM keys and what sending needs (`Domains/Mail/SenderDnsRequirements`). Callers never supply names or values. Before the domain is verified only the ownership record is asked for.

**One lookup port.** `IDnsLookup` asks the operator's validating resolver (ADR 0015). A temporary failure is `unavailable`, never `missing`. Features 002 and 004 use the same port.

**Reading is not proving.** `POST …/dns/verify` observes and returns a status per record. It stores nothing and renews no proof; ownership and DKIM proofs are still recorded only by their own verifications. A check reserves two attempts of the existing manual DNS budget (ADR 0013, ADR 0017) and makes at most ten lookups.

**Only relevant values are shown.** For each record the portal receives only the values of its kind (for example SPF records, not other TXT values of the name), at most five of 1,000 characters.

**Never a second SPF record.** When one exists, the proposal is the same record with the missing include placed before `all`. Several records are combined into one. No proposal is made when that would be unsafe (`redirect=`, syntax errors, more than ten lookups): the portal says what to add by hand. An existing DMARC record is never replaced; when none exists, `p=none` without a report address.

**Where the SPF include comes from.** For the platform relay, the operator sets `MailPlatform:SpfInclude`. For its own relay the organization enters the provider's include per domain; it is stored with the relay host and ignored after the host changes. Without a value the record is `not_configured`, never guessed. Feature 002 phase 7 (return-path host, direct delivery) extends `SenderDnsRequirements`.

## Provider decisions

**Consent.** Provider use needs a versioned, audited consent by a tenant administrator naming provider, zone and record types. Integrations are disabled by default.

**Custody.** Credentials are write-only, sealed with a dedicated wrapping key bound to tenant, connection, provider and zone, and erased on revocation. The platform managed identity is used only for a zone a platform administrator assigned to exactly that tenant. Ambient credential chains and tenant-supplied endpoints are refused.

**Ownership.** The platform records each value it creates and removes only those. An identical existing value is satisfied, not adopted. Releasing a domain or revoking a connection deletes nothing.

**Conflicts.** `DnsPlanner` already encodes the rules of the specification's plan: existing SPF and MX change only with explicit approval, DMARC is never written over, alias or routing-policy sets and foreign values on our selectors are blocked. Every write will come from a previewed plan that is re-checked before applying.

**Providers.** Azure DNS first, then Cloudflare, Route 53 and Google Cloud DNS, each behind one bounded `IDnsZoneProvider` with conditional writes. Manual mode never depends on a provider.

## Azure DNS implementation

**SDK.** `Azure.ResourceManager.Dns` 1.1.1 (MIT, Microsoft) with the existing `Azure.Identity`, both pinned. It builds the requests and carries the etag conditions; a tested hand-written client would have had to repeat that. Endpoints are the fixed public cloud, the transport follows no redirect and bounds answers, reads are retried twice (never when throttled), writes are sent once, and record sets are read by name.

**Two-step apply.** A plan lives ten minutes and keeps, per name and type, a fingerprint of what was read, including an alias at the name. Submitting creates at most one operation per plan. A worker with its own execute-only login claims it with a five-minute lease, re-checks domain, connection and zone assignment, skips sets whose fingerprint changed, writes conditionally and reads again; only confirmed values become owned. An operation found half done after a lease expired is read and reported, never replayed.

**Name servers.** When the public name servers of the zone differ from those of the connected Azure zone, cannot be read, or part of the domain is delegated, the preview is shown and cannot be applied.

**Simulator.** The local stack needs a provider without an Azure account. It is compiled only with the MSBuild property `RystemSimulatedProviders=true` (Dockerfile argument `SIMULATED_PROVIDERS`, set only by `deploy/compose.e2e.yml`). A configuration switch alone was rejected: it could be set in production.

**Not built.** `IDnsZoneResolver` waits for its only consumer, the challenge publisher. The Terraform configuration creates the identity and zone roles but no wrapping key, so connections with a client secret need that key supplied by the operator.

## Consequences

- Runtime role `rystem_tenant` gets `SELECT, INSERT` and limited `UPDATE` on `email_dns_domain_settings`.
- A status of `not_configured` exists beside the five of the specification, for a value the platform cannot compute yet.
- `published` means the trusted resolver answered with that value. It promises nothing about authentication results or delivery, and public resolvers may still serve older answers.
