# Open product and operational decisions

Where a spec says "Proposed default (review)", development uses that value until the product owner changes it. The questions below are the ones a default cannot settle, or where a wrong default is costly.

## Open: needed for the MVP

| ID | Question | Default in the meantime | Spec |
|---|---|---|---|
| OQ-015 | Azure subscription type (Enterprise Agreement or MCA-E, or other) and, if port 25 is blocked, where the external delivery host runs and who operates it. | Support both; preflight blocks direct delivery when port 25 is unreachable. | 002, 007 |
| OQ-016 | Platform domain for EHLO names, bounce hosts, SPF include and unsubscribe links; Azure region, host names and relay provider. | None; required to install. | 002, 007 |
| OQ-017 | Are tenants' DNS zones in the operator's Azure directory or in customers' directories? | Manual instructions; managed identity or a zone-scoped service principal. | 005 |
| OQ-018 | Will the MVP send bulk or marketing mail? | Unsubscribe headers only when the sender requests them. | 002 |
| OQ-019 | Is 30 API requests per minute per source address, status polls included, enough? | Make limits configurable. | 001, 012 |
| OQ-020 | Is 32 KiB enough for each of the HTML and text bodies? | 32 KiB. | 001, 011 |
| OQ-023 | Monthly Azure budget, expected volume and availability target. | No sizing commitment. | 007 |
| OQ-024 | Who handles reverse DNS, the abuse mailbox and blocklist removal, and who may enable direct delivery for a tenant? | Platform administrator. | 002 |
| OQ-029 | Is mandatory MFA acceptable, including enrolment of existing administrators at their next sign-in? | Mandatory. | 012 |
| OQ-030 | On upgrade, retention starts deleting old message content (30 days) and records (90 days). Is that acceptable, and is a ceiling on finished messages needed? | Retention on by default. | 012 |

## Open: selling through Licensing Hub (013)

The 013-PD rows are proposed defaults that development uses until the owner confirms or changes them.

| ID | Question | Default in the meantime | Spec |
|---|---|---|---|
| 013-PD-01 | What may a suspended customer still do? | No sending; sign-in, reading and receiving continue; accepted mail is delivered. | 013 |
| 013-PD-02 | What happens to a cancelled customer, and how long is its data kept? | No sending and no new mail; sign-in and reading continue; kept at least 30 days; nothing is deleted automatically. | 013 |
| 013-PD-03 | May a customer send before the hub confirms the purchase? | No. | 013 |
| 013-PD-04 | What happens while the hub cannot be reached? | The last known state stays. | 013 |
| 013-PD-05 | How long is reported usage kept? | 400 days; unreported usage until it is reported. | 013 |
| 013-PD-06 | What is "the related cost" the owner wants shown? (interpretation of the 2026-12-26 clarification) | The hub's PAU, per report and per day and tag; no money and no totals computed by the platform. | 013 |
| OQ-033 | Should a cancellation reported by the hub be confirmed by a second read, or be reversible by the operator? | Final at once, as Microsoft's `Unsubscribed` is. | 013 |

## Open: services inside an organization (014)

Proposed defaults that development uses until the owner confirms or changes them.

| ID | Question | Default in the meantime | Spec |
|---|---|---|---|
| 014-PD-01 | What does archiving a service stop? | New sending at once; receiving and accepted mail continue; keys are kept; the first service cannot be archived. | 014 |
| 014-PD-02 | Are mail users people of a service or of the organization? | Of the organization; an explicit grant may cross services. | 014 |
| 014-PD-03 | Is a suppressed recipient suppressed for one service or the whole organization? | The whole organization. | 014 |
| 014-PD-04 | Must a domain be movable to another service? | No; use a subdomain for the new service. | 014 |
| 014-PD-05 | Is quantity per service enough, without cost? | Yes: the hub rates the subscription as a whole. | 014 |

## Open: sending limits (015)

Proposed values that development uses until the owner confirms or changes them; the operator changes them in the portal without a release.

| ID | Question | Default in the meantime | Spec |
|---|---|---|---|
| 015-PD-01 | Allowance of a new customer? | 100 recipients an hour, 500 in 24 hours. | 015 |
| 015-PD-02 | Allowance of a standard customer? | 2,000 an hour, 10,000 in 24 hours. | 015 |
| 015-PD-03 | Recipients per message? | 20, the platform's maximum. | 015 |
| 015-PD-04 | Pause automatically? | Yes. | 015 |
| 015-PD-05 | Window of the failure rate? | 24 hours. | 015 |
| 015-PD-06 | Smallest number of answered recipients? | 100. | 015 |
| 015-PD-07 | Smallest number of permanent address failures? | 20. | 015 |
| 015-PD-08 | Share of failures that pauses? | 10 %. | 015 |
| 015-PD-09 | Window of the complaint rate? | 168 hours. | 015 |
| 015-PD-10 | Smallest number of spam complaints that pauses? | 5. | 015 |
| 015-PD-11 | Share of complaints that pauses? | 0.3 % of the answered recipients. | 015 |
| 015-PD-12 | Content score from which a message is refused? | 15, the default of rspamd. | 015 |
| 015-PD-13 | Refuse mail while the content filter cannot be reached? | No, it is accepted and counted. A message the filter was reached about is never accepted without its verdict. | 015 |
| OQ-036 | Which external blocklists or feeds, with which paid subscription, should judge outgoing mail? Without them and without training, only the test string and extreme cases are refused. | None. | 015 |
| OQ-037 | The rspamd project asks to be contacted before rspamd is embedded in a commercial or open-source product ([usage policy](https://docs.rspamd.com/other/usage_policy)). Write to them? | Not contacted; none of their services is used. | 015 |
| OQ-035 | Some feedback loops go by DKIM domain, and the platform signs with each sender's own domain. Should it also sign with a domain of its own, so that the operator enrolls one domain instead of every sending domain? | No; each sending domain is enrolled. | 002 |

## Open: needed after the MVP

| ID | Question | Spec |
|---|---|---|
| OQ-004 | Retention, deletion, legal hold and backup lifecycle for attachments and inbound mail. | 001, 004, 008 |
| OQ-012 | Service objectives, data residency, RTO/RPO and on-call. | 007 |
| OQ-025 | Mail clients mostly allow OAuth only for built-in providers: are app passwords acceptable as the normal route? | 009 |
| OQ-026 | May extracted message text be stored for search without field-level encryption? | 008 |
| OQ-027 | Is a built-in spam score enough, or may an external engine be used? Which blocklists, and who reviews quarantine? | 004 |
| OQ-028 | Publish the client SDK to NuGet? Version 0.1.0 is built, MIT licensed and not published. | 010 |

## Settled by a spec default or a decision

The OQ-005 proposed defaults of [specification 005](005-dns-provisioning/spec.md#open-decisions-oq-005) are in force unchanged as development defaults, not yet reviewed by the product owner. Manual setup uses: only values relevant to a record are shown, SPF for a relay ends `~all`, an existing SPF record gets a proposed merge, DMARC when absent is `p=none` without a report address, TTL 3600 s. Phases 3–5 were implemented for Azure DNS on these defaults; the product owner has still to review them ([ADR 0262](../adr/0262-tenant-dns-records-and-manual-setup.md)).

OQ-001 (staged uploads, 001), OQ-002 (50 MB and 20 files), OQ-003 (object storage with PostgreSQL metadata), OQ-005 (Cloudflare, Azure DNS, Route 53, Google Cloud DNS), OQ-006 (full mailbox model), OQ-007 (OIDC and app passwords, 009), OQ-008 (004), OQ-009 (002), OQ-010 (003), OQ-011 (006), OQ-013 (007), OQ-014 (ClamAV; refuse as retryable when unavailable).

## Resolved decisions

| Topic | Decision |
|---|---|
| ACS relationship | Comparable purpose, independent API/SDK; no ACS wire compatibility. |
| Outbound delivery | Relay and direct-MX, selected per tenant. |
| Client SDK license (OQ-028, 2026-12-28) | MIT, for the .NET client library only; publishing it stays open. |
| Message content | HTML and attachments are in target scope, in addition to plain text. |
| HTML submission | `textBody`, `htmlBody` or both; per-part limits and v1/v2 fingerprint compatibility are defined in ADR 0251. |
| Status/events | Polling plus webhooks for delivery and bounce lifecycle; no opens/clicks. |
| Certificates | Operator-provided and automated ACME for service edge and MTA. |
| Inbound | In scope, with IMAP and mailbox API access. |
| Mailbox authentication | Both OIDC/OAuth2 and service-managed credentials. |
| Tenant DNS | Manual instructions/verification and automated provider integrations. |
| Deployment | Azure first; Docker Compose for development and test; Kubernetes, AWS and Google Cloud later. |
| Attachment transfer | Staged upload, followed by references in the email submission. |
| Attachment limits | Platform ceiling 50 MB and 20 files per message; tenants may set lower. |
| Malware scanning | ClamAV; tenant policy `off` or `required`; unavailable scanner refuses as retryable. |
| Mail servers | Written in-house in .NET (ADR 0252). |
| MVP | Portal, send API with several senders and templates, relay and direct-MX, on Azure. |
| Azure access (OQ-021, 2026-12-24) | Economy: public API and admin portal on Azure Container Apps ingress; portal restricted to an operator IP allow list plus mandatory MFA; no Application Gateway, no VPN. |
| Azure certificates (OQ-022, 2026-12-24) | Free managed certificates (custom API name) and platform certificates; no operator-bought certificates. The portal keeps the platform host name because managed certificates do not work behind IP restrictions. |
| Azure first release (2026-12-24) | After the DNS work, the Azure installation with relay delivery; no direct-MX yet. |
| Administrators and app passwords (OQ-031, 2026-12-25) | A tenant administrator may create an app password for a mail user; the user is told by a message in their mailbox, and the portal says so before creating (009-FR-032). |
| Monthly fee of the plan (OQ-034, 2026-12-26) | Shown as the hub returns it; the platform computes nothing (013-AC-23). |
| Late usage (OQ-032, 2026-12-27) | Licensing Hub takes usage accepted before a suspension or cancellation (up to 24 hours old, within 4 hours of a cancellation); the platform reports it as 013-AC-24 to AC-28 say. |
