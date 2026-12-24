# ADR 0263 — Cloudflare, Route 53 and Google Cloud DNS adapters; undo and drift

Status: accepted for specification 005, phases 6 and 7 (schema 53–55). None of the adapters is verified against the real service (005-SC-005). Extends [ADR 0262](0262-tenant-dns-records-and-manual-setup.md).

## Context

Azure DNS was the only provider. Organizations keep their zones at Cloudflare, Amazon Route 53 and Google Cloud DNS as well. Published records could not be taken back from the portal, and nothing noticed when somebody changed them elsewhere.

## Decision

**Plain `HttpClient`, no provider SDK.** The plan proposed `AWSSDK.Route53` and `Google.Apis.Dns.v1`. The platform needs four operations per provider (zone, records by name, one atomic change, sign-in), and both SDKs bring their own credential discovery, retries and endpoint configuration that would have to be switched off again. The adapters are a few hundred lines on one shared base: fixed hosts, no redirects, 1 MiB answers, a 15 second deadline, reads retried twice (never when throttled), writes sent once. No package is added. Signature Version 4 is checked against signatures computed by AWS's own `botocore` 1.45.8; the service account assertion is standard RS256.

**The zone is confirmed.** A zone identifier typed by a tenant is used only after the provider reports it to be a public zone named like the domain given with it.

**One kind of credential each.** A Cloudflare API token, a long-term AWS access key, a Google service account key. The Cloudflare Global API Key is refused by its form. Only what signing in needs is encrypted; a Google key file's `token_uri` and other addresses are dropped, never followed. Temporary AWS credentials, role assumption and Google workload identity federation are not supported.

**Strongest condition each provider has.** Route 53 deletes the set with exactly what was read and creates it again in one batch; Google sends the read set as the deletion. Both send preserved values back byte for byte. Cloudflare has no conditional write: the set is re-read immediately before one atomic batch that deletes by record ID. A concurrent addition survives beside the platform's value; an in-place edit of a record being removed, made between the read and the batch, is not detected. This is documented rather than hidden behind a second write that could itself overwrite.

**A refused write is re-read.** Providers report a failed condition in different ways. When a write is refused, the set is read again and a difference is reported as a conflict.

**Undo is a new plan.** It goes through the same preview, approval, worker and conditional writes as any change. It restores a previous value only where the zone still holds what the platform wrote, and owns again only what it had owned. Revoked DKIM keys are not restored. An undo cannot be undone.

**Drift is reported, never repaired.** A worker compares published records with the zone and public DNS an hour after publishing and every six hours, within the organization's provider budget. Findings are shown in the portal and audited. Events through the outbox of specification 003 are not published: that outbox does not exist yet.

## Consequences

- `rystem_dns_provisioning` can also execute `rystem_dns_drift_claim` and `rystem_dns_drift_complete`; `rystem_tenant` reads the two drift tables under row-level security.
- Operators allow outbound HTTPS to the hosts of the providers they switch on.
- There is no simulator for the three new providers, and the Azure Terraform configuration does not set them up.
- External acceptance with real accounts is required before any provider is declared supported.
