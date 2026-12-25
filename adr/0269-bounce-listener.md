# ADR 0269 — SMTP engine and bounce listener

Status: accepted for specification 004 phases 1, 2 and 6, specification 002 phase 11 and specification 006 phase 3 (schema 62). Follows ADR 0252, ADR 0267 and ADR 0268. Records decisions of 004 T002; the Proposed defaults of 004 and OQ-008 still need the owner's confirmation.

## Context

Direct delivery could not be enabled: check 5 of 002-FR-047 needs a mail server at the bounce host, and the platform had none. A receiving server is the first part of the platform that accepts connections from anyone.

## Decision

**Own server code, no library and no MTA.** The grammar and the `DATA` decoder are pure code in `Domains/Mail/Smtp` with a seeded fuzz test; the session engine is in `MailHost/Smtp` over its own bounded buffered reader, so that what a client sent too early is visible.

**Strict, and closing when in doubt.** Only CR LF ends a line. A bare CR or LF or a NUL, data before the greeting or `354`, plaintext after `STARTTLS` and `BDAT` end the connection; nothing after them is interpreted. No leniency switch.

**One engine, two seams.** `SmtpProfile` holds limits and certificate usage; `IInboundMailHandler` decides who is accepted and what happens to the message. Mailbox delivery (008) and submission (009) add handlers and profiles; `IRecipientDirectory` (ADR 0252) is called by the mailbox handler, after the report handler, when 008 defines it. The engine knows neither tenants nor reports.

**The listener reads no report.** `FeedbackMailHandler` maps `IFeedbackReportHandler` results to replies. Recognition, parsing, correlation and effects are `FeedbackReportService` (002).

**Internet reports are a lower-trust path.** The return-path token is the only evidence: it proves the reporter saw the envelope. It can change only the recipients of its delivery unit, only for direct deliveries, for 30 days; only `failed` with `5.1.1` for the address written to suppresses; `delayed` is replaced by a failure and never the reverse. A forwarded address marks the unit's single recipient as bounced without suppressing it. Relay units have tokens too, which travel as `ENVID` to servers further on: accepting them here would bypass the attestation of the private channel. Aligned return paths for relays (002 T035) must revisit this. A report that arrives before its delivery is recorded is answered `451`. The private report channel (ADR 0065) and its trust rules are unchanged; its correlation and suppression functions are reused as patterns and `rystem_suppression_record` directly.

**Parsing.** Only the first 128 KiB are given to the parser: an AI security review found that MimeKit needs gigabytes and minutes for megabytes of crafted headers or parts (tests reproduce it). A status part that does not fit is ignored. This bound replaces the 1,000-part limit of 004-FR-008 in `FeedbackOnly`. MimeKit finds `message/delivery-status`; each recipient's fields are rewritten to the strict subset of `DeliveryStatusReportParser`, which decides what they mean. The strict MIME reader of the private channel is not used: Internet reports would fail it.

**Two functions, one role.** `rystem_feedback_accepts` and `rystem_feedback_record` take the organization lock first. `rystem_mx` may execute only them; the process refuses to start otherwise.

**Tighter limits than a mail server for people.** One recipient, 10 MiB, 128 KiB in memory, 60 s between data, 5 minutes per message, 10 minutes per session, 20 idle commands.

**A separate process role.** `MailHost:Role=mx` composes only what bounce intake needs. Off by default, `Mx:Mode` must be stated, `Full` is refused, and outside Development and Testing it does not start without a certificate.

**Certificates from files.** `ICertificateSource` with the file source of 006 phase 3; last good certificate on a bad replacement.

## Consequences

Schema 62, functions only. Deployments must provision `rystem_mx` even without a listener, because `provision.sh` covers every role file.

Accepted risk: the temporary space is shared, so a few stalling senders can defer reports over 128 KiB. Keeping only the parsed beginning would avoid it, but 004-FR-031 requires the report unmodified for later DKIM verification of complaints.

Deliberate departure from RFC 5321: `postmaster` is refused at return-path hosts, because there is no mailbox.

Open: independent security review (004 T026; an AI review by a second agent of the same kind was done and its findings fixed), Postfix peer lab (T024), external open-relay and smuggling scans and real DSNs (T027–T029), complaint reports, delivery events (003), metrics export, Azure packaging of both mail host roles (007 T049).
