# ADR 0253 — Address roles, fingerprint v3 and the MVP send contract

Status: accepted for Cc, Bcc, Reply-To and fingerprint v3 (implemented, schema 39). The sender display name (schema 40) and the OpenAPI description are implemented following the proposed defaults of [specification 001](../specs/001-outbound-content/spec.md), which still await product owner review. Extends ADR 0041 and ADR 0251.

## Address roles

- The send request accepts optional `cc`, `bcc` and `replyTo` arrays. An empty array, `null` and an omitted property are equivalent.
- `recipients` remains the To list and needs at least one address. To, Cc and Bcc hold at most 20 addresses in total, unique across the three lists after normalization. `replyTo` holds at most 5 unique mailboxes; it is not a recipient and need not be a verified sender.
- Bcc addresses exist only in the SMTP envelope. The composer writes `To`, `Cc` and `Reply-To` and never a `Bcc` header. An address that the caller also uses as `from` or `replyTo` appears in that header because of that role.
- Sender authorization, tenant suppression, bounce hold, quotas, idempotency, bounce feedback, feedback correlation and DSN requests apply to every envelope recipient. Suppression does not apply to `replyTo`.
- The relay adapter keeps a closed header list: `Cc` and `Reply-To` are required exactly when the envelope has them, `Bcc` is refused, and the three address headers must hold exactly the envelope's bare mailboxes in order, without display names or groups. `From` must hold the envelope address and exactly the sender's configured display name, or none. MimeKit turns punycode domains back into Unicode when parsing, so the comparison uses the encoded form; before this change a recipient on an internationalized domain was refused and ended as `uncertain`.

## Fingerprint v3

A request with any Cc, Bcc or Reply-To address uses `rystem.email.submission.v3`. Requests without them keep v1 or v2 byte for byte. `lp` is a big-endian uint32 length followed by strict UTF-8; counts are big-endian uint32; `flag` is one byte, `0` for an absent body and `1` for a present one.

```text
lp("rystem.email.submission.v3") lp(senderId:N) lp(from)
count(to) lp(to)*  count(cc) lp(cc)*  count(bcc) lp(bcc)*  count(replyTo) lp(replyTo)*
lp(subject) flag(text) lp(text|"") flag(html) lp(html|"")
count(attachments) descriptorDigest*
```

The attachment count is always zero until attachments are implemented, so adding them needs no new version. Version 4 remains reserved for the unsubscribe option of feature 002.

## Persistence

`email_outbox.recipients` keeps all envelope recipients in To, Cc, Bcc order, so the suppression, bounce, hold and feedback functions apply unchanged, and a feedback recipient position is its index in that concatenation. Schema 39 adds `to_count`, `cc_count` and `reply_to`; they are null for v1 and v2, which means that every recipient is To. Payload retention clears `reply_to` with the other content; the two counts are not personal data and remain until the row is deleted. The worker rebuilds the roles from these columns and refuses a row whose recomputed fingerprint differs.

The enqueue function takes three more arguments and the worker claim returns three more columns, so both are recreated and must be granted again. Migration 038 now also accepts version 3 in its two checks, so that an upgrade repair replaying it cannot fail on newer rows.

Old application or worker processes cannot run against schema 39: stop them, migrate, grant and restart together.

## Sender display name

The display name is sender configuration, not a request field: optional, set by the tenant administrator, strict UTF-8 NFC, trimmed, 1–100 characters and at most 200 bytes, without control, line separator or bidirectional control characters and without `@`, `<` or `>`. It is copied to the message at acceptance, is in no fingerprint, is purged with the payload, and renaming does not change the authorization version.

- Names containing the encoded-word marker `=?` are refused: recipients would decode it into text that the other rules never saw.
- The composer writes the `From` value itself: atoms, one quoted string, or base64 UTF-8 encoded words of at most 75 characters. MimeKit 4.18's own folding lost repeated spaces or mixed quoted and encoded words for some valid names, so the received name differed from the configured one. The relay adapter still parses the message and compares the name.
- `email_senders.profile_version` guards renames; `version` keeps fencing authorization. The enqueue function copies the name, so it keeps its signature; the worker claim returns one more column and is recreated.

## OpenAPI description

A reviewed, hand-maintained OpenAPI 3.1 JSON file kept with the code, served anonymously at `/api/email/openapi.json` over HTTPS only when the public API is enabled, without admin routes, with contract tests against the running host. The document lists its own route. The contract tests exercise every described status code except 500, which answers only internal states that cannot be produced from outside. An independent validator with a fully pinned dependency set runs in CI. The reference public edge admits the description route for GET only; it is the third admitted path besides submission and status.

## Verification

Recorded in [`specs/evidenze.md`](../specs/evidenze.md). Local tests and the synthetic TLS relay do not establish delivery, header rendering or Bcc handling by a real relay or mailbox provider.
