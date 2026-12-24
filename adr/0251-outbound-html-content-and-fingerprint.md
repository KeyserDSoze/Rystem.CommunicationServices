# ADR 0251 — Outbound HTML content and fingerprint compatibility

Status: accepted for the HTML-only runtime increment; attachment storage and scanning remain undecided.

The public submission JSON accepts optional `textBody` and `htmlBody`, and requires at least one normalized non-empty part. Each supplied part keeps the existing 32 KiB UTF-8 limit, CRLF-to-LF normalization, strict Unicode validation and control-character rules. The service treats HTML as opaque content: it does not execute or sanitize markup, and administrative clients must not render it as trusted UI. Arbitrary headers, raw MIME, attachments, CC and BCC remain outside this increment.

Text-only submissions preserve the exact ADR 0041 v1 fingerprint serialization and stored `fingerprint_version=1`. Any submission with HTML uses v2 (`rystem.email.submission.v2`), serializing the same sender, ordered recipients and subject followed by normalized text (empty when omitted) and normalized HTML. The idempotency key remains excluded. Durable replay compares the version, fingerprint and unpurged content; the existing payload-purge/idempotency horizon is unchanged.

PostgreSQL schema 38 stores `html_body`, permits fingerprint versions 1 and 2, enforces that version 1 has no HTML and version 2 has HTML, and purges both body fields with the existing terminal payload. The restricted enqueue function receives the version and both alternatives atomically. Worker claim returns the HTML field so restart-safe dispatch composes either one HTML part or a standards-compliant `multipart/alternative`. Plain-text MIME, sender authorization, DKIM fence and SMTP uncertainty behavior remain unchanged.

The migration replaces the enqueue function signature and recreates the worker claim function because PostgreSQL cannot change its table return type in place. Database operators must re-grant the new 18-argument enqueue function and the worker claim function to their existing restricted roles after applying schema 38; no direct table grants are required.

This decision does not choose staged-upload authorization, attachment limits, object storage, scanner/provider policy, unavailable-scanner behavior, attachment retention or backup lifecycle. Those remain blocked by OQ-001 through OQ-004 and OQ-014 and require a separate ADR before attachment schema or runtime work.

Verification is recorded in [`specs/evidenze.md`](../specs/evidenze.md). Local green tests establish implementation behavior only, not production readiness.

## Correction, 2026-12-24

The first HTML increment (`2ecc2bb`) composed HTML messages but the SMTP relay adapter still accepted only a single `text/plain` body, so HTML submissions ended as `uncertain` without reaching the relay. The adapter now accepts exactly the composer's three shapes (plain, HTML, or plain then HTML in `multipart/alternative`), each part base64 UTF-8. Evidence: `MailKitEmailTransportTests` and the `smtp-html` and `smtp-alternative` cases of the SMTP TLS laboratory, with independent DKIM verification of the received bytes. No delivery to a real relay or mailbox provider was tested.
