# DKIM keys — cryptographic foundation

The infrastructure primitive DkimKeyProtector generates RSA 2048 keys and protects PKCS#8 private material with AES-256-GCM. It requires an operator-provided 32-byte random wrapping key and a versioned key identifier. It is not yet exposed via HTTP or configured at runtime.

Public material contains the immutable identity, RSA public key, selector and exact DNS owner/value. Example (placeholder only, not a usable key):

```text
s<key-id-hex>._domainkey.mail.example.net
v=DKIM1; k=rsa; h=sha256; p=<base64 DER RSA public key>
```

Publish the returned segments as strings in a single TXT RR, not multiple records; each generated segment is at most 255 ASCII octets. The public encoding follows RFC 6376 section 3.6.1; independent MIME verifier interoperability remains a release requirement. The selector is derived from the immutable key UUID. The owner name must fit DNS length constraints; long registered names can be ineligible for this selector format.

The protected envelope authenticates tenant/domain/key identity and canonical public key, wrapping key identifier and format. Opening requires the expected trusted context and the correct wrapping key; altered ciphertext, wrong context or wrong key fail closed. JSON excludes the encrypted envelope. The eventual admin API must return only public metadata; never return the envelope, private key or wrapping key. The wrapping secret must be supplied by a trusted secret provider outside PostgreSQL, never a hard-coded default. The current component copies the wrapping key and clears that copy on disposal; callers own the input and returned RSA handles. Do not log them. This is not a substitute for runtime isolation, key custody or secure backups.

No schema migration or API in #49. #50 implements pending key persistence, tenant authorization, audit and bounded creation. #51 implements selector verification, activation/rotation/revocation, interoperable MIME signing and dispatch checks. #10 covers deployment secret management and backup/restore. Key generation is not permission to send. See ADR 0022.

## Pending key administration (schema 14, #52)

Opt in with EmailDkim__Enabled=true, EmailDkim__WrappingKeyId (versioned identifier), and EmailDkim__WrappingKeyBase64 (base64 of exactly 32 random nonzero bytes). Supply the latter from a trusted external secret configuration source, never checked-in configuration, command arguments or logs. Enabled administration validates the key configuration at startup; disabled by default (routes absent). No default or generated-on-start key. Keep the same KEK and identifier across replicas/restarts. Changing the secret or identifier without a rewrapping/migration plan risks permanent loss of private keys; the current startup validates format, not existing-envelope decryptability. Actual secret provider integration, key rotation and backup recovery remain #51/#10.

GET /api/admin/email/domains/{id}/dkim lists public metadata of current domain identities, including pending keys for disabled/unverified domains (for administrative inspection). POST to the same route with X-CSRF-TOKEN creates a pending key only for active tenant, ready actor, claimed/enabled/fresh/policy-allowed domain. Returns 201 with id, domainId, selector, txtName, txtValue, txtSegments, publicKey, createdAt, status=pending; no encrypted envelope or KEK identifier. POST can return 404 (foreign/retired), 409 (invalid domain state, name length, storage cap or changed version), 403 (stale actor), 429 (Retry-After 60) when generation quota/slot is exhausted. No client-supplied key or selector.

Three generation reservations per tenant per fixed minute, one concurrent generation per process, four retained keys per domain and 100 retained keys per tenant (including retired domain identities). Reservations persist before generation; failures/cancellation after reservation consume capacity. This is not a distributed global CPU limit. Completion rechecks actor/domain version and capacity under tenant-first locking. Pending creation and audit commit together. No ordinary delete/update of keys; releasing a domain hides its keys without reassigning or deleting them. Storage caps include tombstones until retention/lifecycle is implemented. No DNS queries, activation or signing in this increment. See ADR 0023 and database-runtime.md.

## Selector publication verification (schema 15, #53)

POST /api/admin/email/domains/{id}/dkim/{keyId}/verify with X-CSRF-TOKEN. Requires the opt-in DKIM configuration, a ready administrator, and a fresh claimed/enabled/admitted domain. The selector and expected value are derived from the stored public key; callers cannot supply arbitrary DNS names. Publish the exact generated TXT value as one resource record (multiple character strings within that record are supported by the resolver). The conservative comparison requires exactly one TXT RR at the exact owner and an ordinal match of its concatenated value. Equivalent but differently formatted DKIM records are not accepted by this MVP check.

A successful check returns 200 with public metadata, publicationVerified=true and publicationVerifiedUntil, while status remains pending. Missing, mismatched, duplicate or revoked (empty p) record returns 422 and clears publication proof. A temporary DNS failure returns 503, does not extend existing proof, and is audited. Foreign or retired identities return 404, stale state 409, and exhausted DNS budget 429 with Retry-After: 60. Each admitted check consumes one logical attempt from the shared tenant/global manual DNS budgets and the existing process concurrency limit.

Publication freshness lasts at most 24 hours, never beyond the observed ownership proof, and is tied to the exact domain verification version. Any subsequent domain verification attempt (manual or periodic), disable/release, or tenant suspension/reactivation invalidates the effective publication proof; it must be checked again. Expired and invalid proof is masked as false/null in listing. Overlapping selector attempts use a monotonic version; only the latest can complete once. No DNS transaction spans network I/O. Audit records contain outcome and immutable IDs only. There is no activation, signing or automatic selector refresh yet. See ADR 0024.
