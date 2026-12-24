# Open product and operational decisions

These questions do not prevent documenting the target. Resolve them before implementing or enabling the affected capability. Do not infer the answers from existing limits or local acceptance labs. The HTML-only content contract is resolved by ADR 0251; OQ-001–004 and OQ-014 now block attachment work and enablement, not the HTML slice.

| ID | Topic | Decision/evidence required | Owner proposed | Blocks |
|---|---|---|---|---|
| OQ-001 | Staged upload lifecycle | Staged upload is selected. Define upload authorization/binding to tenant and sender, upload token/reference shape, expiry, retry/resume, cleanup and filename/media-type handling. | Product / API / Security | 001 attachments |
| OQ-002 | Attachment limits | Limits are tenant- and message-specific. Define configurable count, per-file and total size ceilings, platform minimum/maximum bounds and behavior when a tenant changes limits with staged uploads in flight. | Product / Operations | 001 attachments |
| OQ-003 | Durable content storage | Decide DB versus object storage for MIME parts; define encryption, atomic references, orphan cleanup, backup and restore. Existing artifact store is not automatic email storage. | Architecture / Operations | 001 attachments |
| OQ-004 | Mail content lifecycle | Confirm payload retention, deletion, legal hold and backup lifecycle for attachments and inbound messages. | Product / Privacy / Operations | 001, 004 |
| OQ-005 | DNS provider integrations | Name supported providers and define tenant consent, scoped credentials, record ownership, conflict handling and rollback. | Product / Security | 005, 006 |
| OQ-006 | Mailbox model | Define mailbox versus alias/shared mailbox/catch-all, folders, search, quotas, deletion and retention. | Product | 004 |
| OQ-007 | Mailbox identity | Define OIDC issuer/claims/scopes, OAuth2 IMAP flow, local credential policy, recovery, revocation and identity linking. | Product / IAM / Security | 004 |
| OQ-008 | Inbound abuse controls | Define recipient validation, spam/greylisting, malware, quarantine, maximum message size and behavior under scanner/storage outage. | Security / Operations | 004 |
| OQ-009 | Direct-MX operation | Decide shared/dedicated IPs, PTR/rDNS, EHLO, egress, IP warm-up, reputation, tenant isolation and abuse response. | Mail Operations / Network / Security | 002 |
| OQ-010 | Webhook contract | Define signature algorithm/key rotation, timestamps/replay window, retries/backoff, ordering, deduplication, destination validation and payload fields. | Product / Security | 003 |
| OQ-011 | ACME operation | Define ACME account/key custody, DNS-01 adapters, hostname inventory, renewal thresholds, activation, rollback and outage behavior. | Platform / Security / Operations | 006 |
| OQ-012 | Service objectives | Define throughput, tenant scale, latency/availability SLOs, regional/data-residency needs, RTO/RPO and support/on-call roles. | Product / Operations | 002–007 |
| OQ-013 | Deployment phase gates | Define the acceptance evidence required to progress from Docker/on-prem and Kubernetes to each cloud provider. | Product / Platform / Operations | 007 |
| OQ-014 | Tenant malware-scanning policy | Tenant-configurable scanning is selected. Define allowed tenant policy values, scanner/provider, quarantine behavior and what happens on timeout or scanner outage; platform-wide minimum safeguards remain required. | Product / Security / Operations | 001; public attachment enablement |

## Resolved decisions

| Topic | Decision |
|---|---|
| ACS relationship | Comparable purpose, independent API/SDK; no ACS wire compatibility. |
| Outbound delivery | Relay and direct-MX, selected per tenant. |
| Message content | HTML and attachments are in target scope, in addition to plain text. |
| HTML submission | `textBody`, `htmlBody` or both; per-part limits and v1/v2 fingerprint compatibility are defined in ADR 0251. |
| Status/events | Polling plus webhooks for delivery and bounce lifecycle; no opens/clicks. |
| Certificates | Operator-provided and automated ACME for service edge and MTA. |
| Inbound | In scope, with IMAP and mailbox API access. |
| Mailbox authentication | Both OIDC/OAuth2 and service-managed credentials. |
| Tenant DNS | Manual instructions/verification and automated provider integrations. |
| Deployment | Docker/on-premises and Kubernetes first, then Azure, AWS and Google Cloud. |
| Attachment transfer | Staged upload, followed by references in the email submission. |
| Attachment limits | Configured per tenant and per email; exact values and platform bounds remain open. |
| Malware scanning | Configurable per tenant; exact policy, provider and unavailable behavior remain open. |
