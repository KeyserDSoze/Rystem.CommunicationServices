# Sender and group administration API

Issue #66 / ADR 0032. All routes require the existing authenticated administrator session with password change completed. All POSTs require the current antiforgery cookie and X-CSRF-TOKEN. Tenant and actor identity come only from the session; client tenant fields cannot switch scope. The service rechecks actor and tenant inside the transaction. Responses are no-store and follow the existing HTTPS/loopback policy.

Base path: /api/admin/email.

| Method | Path | JSON body | Success |
| --- | --- | --- | --- |
| GET | /senders?after=uuid&limit=50 | — | 200 array |
| POST | /senders | {"domainId":"uuid","address":"Sales@example.test","displayName":"Acme Billing"} (displayName optional) | 201 sender |
| POST | /senders/{id}/enabled | {"enabled":false} | 200 sender |
| POST | /senders/{id}/display-name | {"displayName":"Acme Billing","expectedVersion":0} (null clears) | 200 sender |
| GET | /sender-groups?after=uuid&limit=50 | — | 200 array |
| POST | /sender-groups | {"name":"Operations"} | 201 group |
| POST | /sender-groups/{id}/enabled | {"enabled":false,"expectedVersion":0} | 200 group |
| POST | /sender-groups/{id}/members/{senderId} | {"included":true,"expectedVersion":0} | 200 group |

Sender DTO: id, domainId, address, enabled, version, displayName (string or null), profileVersion. Group DTO: id, name, enabled, version, senderIds (array). All IDs are UUIDs. Lists use ascending UUID order, exclusive after cursor, default limit 50 and maximum 100. The response version of a group is required for subsequent mutations; stale versions return 409. Sender enable/disable remains serialized and last-writer-wins, with returned version for future dispatch fencing.

400 invalid/missing fields, malformed IDs/parameters on matched routes or CSRF; 401 missing/expired session; 403 forced password change or actor denied; 404 unknown/foreign IDs (also absent group membership removal); 409 duplicate, stale version, disabled or ineligible domain/sender/group, or bounds. The enabled flag expresses administrative intent only and is not DNS proof or send permission. Group re-enable does not validate all existing members. See ADR 0029–0031. No public send API, signing capability or API-key issuance. Schema 40 and the restricted grants in database-runtime.md are required.

## Display name

Optional, set by the tenant administrator and shown to recipients as `From: Name <address>`; it is not a send request field. The value is normalized to Unicode NFC and trimmed, then must hold 1–100 characters and at most 200 UTF-8 bytes. Refused with 400: control characters (including tabs and line breaks), line and paragraph separators, bidirectional controls, `@`, `<`, `>` and the encoded-word marker `=?`, which recipients would decode into text that was never checked.

Both `displayName` and `expectedVersion` are required when renaming; `expectedVersion` is the sender's `profileVersion` and a stale value returns 409. A change is audited as `sender.display_name_changed` and increments only `profileVersion`: `version`, which fences authorization, is unchanged, so queued messages stay authorized. Each message keeps the name in force when it was accepted, also across a later rename or removal. The name is in no idempotency fingerprint and is removed with the message payload by retention. See ADR 0253.
