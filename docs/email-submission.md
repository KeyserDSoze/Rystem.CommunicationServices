# Email submission contract (internal)

The current domain contract supports bounded plain-text and/or HTML content with a managed sender UUID, canonical From mailbox, 1–20 unique ordered To mailboxes, nonblank subject up to 200 UTF-8 bytes, and a case-sensitive idempotency key of 1–128 ASCII letters/digits/dot/underscore/hyphen. Each supplied content part is limited to 32 KiB UTF-8 after CRLF normalization. Optional Cc and Bcc share the 20-recipient limit with To, and up to 5 Reply-To mailboxes are accepted (see the schema 39 update below). Up to 20 [attachments](public-email-api.md#attachments), named by staged uploads. No arbitrary headers or raw MIME. Local mailbox parts preserve case; domains are normalized. The sender must be verified and authorized separately.

Text-only submissions retain the exact v1 SHA-256 fingerprint from ADR 0041. Submissions containing HTML use v2 from ADR 0251 and include both normalized alternatives. Submissions with Cc, Bcc, Reply-To or attachments use v3 from ADR 0253, which covers every list and its role, and for every file a digest of its name, type, length and content digest, in order. A fingerprint is not a secret or encryption; never log it or message payload. Durable submission binds the idempotency key to tenant and API key, compares version and fingerprint, reserves quotas and enqueues in one database transaction. Same scope/key/payload returns the original message ID; differing payload conflicts.

A [templated](email-templates.md) request is rendered into the same submission before enqueue, so its stored content keeps the fingerprint above. Its replay is decided by a second digest of what the caller sent (`rystem.email.template-request.v1`, [ADR 0266](../adr/0266-email-templates.md)); an inline and a templated request never match each other.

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

Update (ADR 0251, schema 38): the opt-in public API and durable outbox support HTML-only and combined text/HTML submissions. MIME uses an HTML part or `multipart/alternative`; text-only v1 fingerprint and replay semantics are preserved. Attachments, staged upload, storage and scanning remain unimplemented and blocked on the open decisions in `specs/questioni-aperte.md`.

Update (ADR 0253, schema 39): the public API and durable outbox support Cc, Bcc and Reply-To. To, Cc and Bcc are all envelope recipients for suppression, bounce feedback, quotas and DSN requests; MIME carries To, Cc and Reply-To and never a Bcc header. The relay adapter refuses any other address header or content. The adapter now accepts recipients on internationalized domains; signing a sender on an internationalized (`xn--`) domain still fails. No real relay or mailbox provider was tested.

Update (ADR 0282, schemas 77 to 79): attachments. Enqueue decides a replay first, ignoring upload expiry and policy; a new message needs every upload to be of the same organization, key and sender, ready, unexpired and, while the policy requires it, found clean, and takes the current limits. Message and references are written in one transaction. The dispatcher reads the files from the content store, scans those that still owe a scan and writes the message through an encrypted temporary folder; the handoff is refused in the database while a verdict is missing. New failures: `attachment_rejected`, `message_too_large`. Retention of the files follows the message's content.
