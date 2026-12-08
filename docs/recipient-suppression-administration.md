# Recipient suppression administration

Base: /api/admin/email/suppressions. Requires tenant administrator session, completed first password change, existing HTTPS policy and X-CSRF-TOKEN. Both responses use no-store.

| Method | Path | JSON body | Success |
| --- | --- | --- | --- |
| POST | /api/admin/email/suppressions | {"address":"person@example.net"} | 204 |
| POST | /api/admin/email/suppressions/list | {"after":null,"limit":50} | 200 |

List returns entries (address, createdAt, source, actorId) and nextAfter. Pass nextAfter in the JSON body of the next request, not the URL. A full page may have an empty successor; null indicates the end. Default limit 50, max 100. Source manual has actorId; source hard_bounce has null actorId. No internal source-message ID is returned.

Addresses are normalized and case-folded; repeated add preserves the original audit record. Unknown fields and invalid input return 400, missing session 401, forbidden 403, capacity exceeded 409. Tenant identity is derived from the session, never from input. No deletion, automatic unsuppression, or hold release. Do not log request/response bodies or email address cursors. Configure the scoped role according to database-runtime.md (schema 29 suppression grants, current schema 32).
