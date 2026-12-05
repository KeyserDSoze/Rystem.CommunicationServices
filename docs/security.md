# Email security requirements

Implemented: pure authorization rules for explicit sender/group grants, tenant boundaries, active verified domain/sender, key expiry/revocation. Initial administration persistence and hashed bootstrap/password replacement are also implemented (ADR 0003). Bootstrap administrator authentication with persistent session digests, credential-version invalidation, CSRF and throttling is implemented (ADR 0004). Platform-only organization provisioning with a transactional creation audit and tenant-aware login is implemented (ADR 0005). Tenant membership management, session revocation on enable/disable, transactional membership audit and last-enabled-administrator protection are implemented (ADR 0006). Migration 005 adds RLS and an optional restricted data source for membership/current-organization operations (ADR 0007, #18). Migration 006 adds offline initialization and separate restricted runtime roles, mandatory outside Development/Testing (#20, ADR 0008). Schema 7 adds transactional bootstrap/password audit, bounded tenant audit retrieval, organization rename and direct-source login throttling (#22, ADR 0009). Tenant suspension/reactivation, retention and deployment/ingress verification remain open; no production deployment yet. No actual key issuance or send endpoint yet.

Before real delivery:
- DNS ownership challenge with random tenant-bound TXT token; validate SPF, DKIM selector and DMARC alignment; verify again periodically. Use unique domain ownership policy; prevent domain takeover. DKIM signing and rotation; protect private keys at rest. PTR/EHLO alignment and reputation checks for direct delivery.
- ACME via Let's Encrypt for HTTPS or SMTP TLS certificates, HTTP-01/DNS-01 with staging, renewal and secure deployment. TLS certificates are distinct from DKIM keys and do not establish sender authorization.
- API keys: cryptographic random secret, display once, store only digest with public ID; constant-time verification, expiration, rotation, revocation and rate limits. Authenticated tenant context, no client-supplied authorization state. Audit grant/membership changes.
- Admin bootstrap: requested admin/admin only for explicit loopback development mode. First access restricted to password replacement; block all other admin actions until completed. Production requires unique secret at initialization; use password hashing, secure cookies, CSRF, lockout, audit and MFA roadmap.
- No open SMTP relay; limits per tenant/key/domain, suppression of bounced/complaint addresses, message and attachment size caps, header injection protection, safe MIME library, malware scanning policy, outbound TLS and explicit failure policy.
- Durable outbox, retries for transient errors, idempotency, terminal failure and delivery semantics (relay accepted != delivered). Do not record bodies, recipients or secrets in telemetry. Retention and deletion policy before production.

References:
- https://support.google.com/mail/answer/81126
- https://letsencrypt.org/docs/challenge-types/
- https://learn.microsoft.com/en-us/troubleshoot/azure/virtual-network/troubleshoot-outbound-smtp-connectivity
