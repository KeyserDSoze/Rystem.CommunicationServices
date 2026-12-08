# Email submission contract (internal)

The domain contract supports a bounded plain-text email with a managed sender UUID, canonical From mailbox, 1–20 unique ordered To mailboxes, nonblank subject up to 200 UTF-8 bytes, nonempty text body up to 32 KiB UTF-8 after CRLF normalization, and case-sensitive idempotency key of 1–128 ASCII letters/digits/dot/underscore/hyphen. No arbitrary headers, HTML, attachments, CC/BCC or raw MIME. Local mailbox parts preserve case; domains are normalized. The sender must be verified and authorized separately.

The versioned SHA-256 fingerprint is specified in ADR 0041. It is not a secret or encryption; never log it or message payload. Future durable submission must bind the idempotency key to tenant and API key, compare the fingerprint, reserve quotas and enqueue in one database transaction. Same scope/key/payload returns the original message ID; differing payload conflicts. These semantics are planned, not implemented yet.

No HTTP endpoint, outbox, suppression, retry, DKIM integration or SMTP delivery in this increment.

Update (#76): the internal PostgreSQL enqueue now implements the scoped idempotency and atomic quota semantics above (ADR 0042); no public route or worker yet. Duplicate returns original ID only with current authorization, and the 10,000 retained-message cap denies new rows without charging quota.

Update (#77): persisted worker lifecycle supports exclusive claims, bounded retries, accepted/failed/uncertain terminal states and a durable handoff marker. No transport or public status endpoint yet; see ADR 0043.

Update (#79): internal status reads return only message UUID, state, attempts, timestamps and enumerated failure to the original currently active API key. AcceptedByTransport means SMTP acceptance, not delivery. No HTTP status or bounce ingestion yet.

Update (#80): status metadata adds aggregate temporary/hard bounce counts from trusted per-recipient feedback. Transport acceptance is not final delivery; no public DSN or webhook ingestion yet.

Update (#81): internal maintenance purges terminal recipients/subject/body after 30 days, retains status and idempotency until deletion after 90 days. After deletion the same key can create a new message; late feedback after payload purge is denied. No hosted maintenance schedule yet.

Update (#85): opt-in hosted retention runs bounded maintenance cycles using a dedicated role. See database-runtime.md for settings; disabled by default.

Update (#86): MimeKit builds bounded UTF-8 plain-text MIME with server Date, stable Message-ID from persisted UUID and authorized sender domain, and exact From/To envelope. Internal transport contract only; actual SMTP and dispatch fence remain pending.

Update (#87): internal MailKit adapter requires configured trusted relay and mandatory TLS, exact signed MIME/envelope, accepted/uncertain result. No hosted dispatch, public endpoint or positive relay acceptance yet.

Update (#89): isolated real Postfix acceptance lab exercises mandatory TLS, recipient refusal and two synthetic Maildir deliveries with independent DKIM verification. No production relay or worker activation yet.

Update (#90): durable begin now requires exact current signing revision, alongside current authorization and suppression. No unfenced begin function. Stale signing proof can retry before handoff; post-begin ambiguity cannot retry.

Update (#91): Business dispatcher coordinates one lease, MIME, current signing revision, durable begin, SMTP and completion. Ambiguous begin never sends or retries; post-begin unknown outcomes remain uncertain. No hosted worker yet.

Update (#92): hosted dispatch is available with explicit opt-in, dedicated role validation and trusted relay settings. Disabled by default; no public send API yet. See database-runtime.md.

Update (#93): hosted dispatch acceptance exercises restricted authorization/enqueue, persisted signed dispatch, revocation/suppression after enqueue, restart and idempotent replay, plus independent DKIM verification of delivered Maildir copies.

Update (#94): strict bounded RFC 3464 machine-part parser and internal provenance-correlated application; only failed 5.1.1 hard and delayed 4.x temporary. Actual trusted relay acquisition remains pending.
