# Sender and group administration API

Issue #66 / ADR 0032. All routes require the existing authenticated administrator session with password change completed. All POSTs require the current antiforgery cookie and X-CSRF-TOKEN. Tenant and actor identity come only from the session; client tenant fields cannot switch scope. The service rechecks actor and tenant inside the transaction. Responses are no-store and follow the existing HTTPS/loopback policy.

Base path: /api/admin/email.

| Method | Path | JSON body | Success |
| --- | --- | --- | --- |
| GET | /senders?after=uuid&limit=50 | — | 200 array |
| POST | /senders | {"domainId":"uuid","address":"Sales@example.test"} | 201 sender |
| POST | /senders/{id}/enabled | {"enabled":false} | 200 sender |
| GET | /sender-groups?after=uuid&limit=50 | — | 200 array |
| POST | /sender-groups | {"name":"Operations"} | 201 group |
| POST | /sender-groups/{id}/enabled | {"enabled":false,"expectedVersion":0} | 200 group |
| POST | /sender-groups/{id}/members/{senderId} | {"included":true,"expectedVersion":0} | 200 group |

Sender DTO: id, domainId, address, enabled, version. Group DTO: id, name, enabled, version, senderIds (array). All IDs are UUIDs. Lists use ascending UUID order, exclusive after cursor, default limit 50 and maximum 100. The response version of a group is required for subsequent mutations; stale versions return 409. Sender enable/disable remains serialized and last-writer-wins, with returned version for future dispatch fencing.

400 invalid/missing fields, malformed IDs/parameters on matched routes or CSRF; 401 missing/expired session; 403 forced password change or actor denied; 404 unknown/foreign IDs (also absent group membership removal); 409 duplicate, stale version, disabled or ineligible domain/sender/group, or bounds. The enabled flag expresses administrative intent only and is not DNS proof or send permission. Group re-enable does not validate all existing members. See ADR 0029–0031. No public send API, signing capability or API-key issuance. Schema 20 and the restricted grants in database-runtime.md are required. No new schema migration.
