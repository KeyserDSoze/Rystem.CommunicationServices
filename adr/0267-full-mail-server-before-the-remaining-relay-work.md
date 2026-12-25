# ADR 0267 — The full mail server is built now

Status: accepted by the product owner, 2026-12-25. Amends the MVP scope and order of ADR 0252.

## Decision

The in-house mail server is built now and is part of the first release: direct delivery, inbound SMTP, mailboxes, IMAP and authenticated submission. Relay delivery stays as a per-organization choice.

Order:

1. Direct-MX delivery in the `delivery` role of `MailHost` (002).
2. Inbound SMTP and bounce reception (004), with the certificates it needs (006).
3. Mailboxes (008), with the content store and malware scanning contracts of 001 that they depend on.
4. IMAP, submission and mailbox authentication (009).

Unsubscribe support and per-recipient events come after the mail server, except for the parts direct delivery and bounce recording cannot work without.

## Consequences

The first release is considerably larger. Production use of the mail server needs hosts with a fixed address, port 25 where the provider allows it, reverse DNS and certificates; none of it is verified by local tests. Every new listener and capability stays disabled by default, as ADR 0252 requires.
