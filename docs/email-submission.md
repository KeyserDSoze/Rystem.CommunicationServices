# Email submission contract (internal)

The domain contract supports a bounded plain-text email with a managed sender UUID, canonical From mailbox, 1–20 unique ordered To mailboxes, nonblank subject up to 200 UTF-8 bytes, nonempty text body up to 32 KiB UTF-8 after CRLF normalization, and case-sensitive idempotency key of 1–128 ASCII letters/digits/dot/underscore/hyphen. No arbitrary headers, HTML, attachments, CC/BCC or raw MIME. Local mailbox parts preserve case; domains are normalized. The sender must be verified and authorized separately.

The versioned SHA-256 fingerprint is specified in ADR 0041. It is not a secret or encryption; never log it or message payload. Future durable submission must bind the idempotency key to tenant and API key, compare the fingerprint, reserve quotas and enqueue in one database transaction. Same scope/key/payload returns the original message ID; differing payload conflicts. These semantics are planned, not implemented yet.

No HTTP endpoint, outbox, suppression, retry, DKIM integration or SMTP delivery in this increment.
