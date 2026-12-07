# API key administration HTTP API

All endpoints are under /api/admin/email/api-keys. Require administrator session with completed first password change; every POST requires X-CSRF-TOKEN and the corresponding cookie. HTTPS except explicit loopback development mode. Existing admin middleware sets Cache-Control: no-store. Never enable request/response body capture for these endpoints. Tenant and actor are exclusively derived from session. Unknown JSON properties in issue/rotate/grant bodies are rejected.

| Method | Path | Body | Success |
| --- | --- | --- | --- |
| GET | /?after=uuid&limit=50 | — | 200 metadata array |
| POST | / | issue request | 201 key and secret |
| POST | /{id}/rotate | {"lifetimeDays":60} | 201 replacement key and secret |
| POST | /{id}/revoke | no body required | 204 |

Example issuance request:

```json
{
  "name": "Integration",
  "lifetimeDays": 30,
  "grants": [
    {"action": "email.send", "target": "sender", "targetId": "c1aa2c26-3b01-450d-90f1-0abf609f975c"},
    {"action": "email.send", "target": "group", "targetId": "5b735c0e-33d9-4c48-bbb6-a6b8ebdf5c83"}
  ]
}
```

Names use the existing bounded ASCII contract; lifetime 1–365 days; 1–100 distinct explicit grants. Target strings are exactly sender or group; UUIDs must be nonempty and belong to the authenticated tenant. No wildcard, numeric target kind, client tenant field or other action. No grant changes on rotation.

Metadata fields: id, name, createdAt, expiresAt, revokedAt, replacedBy, grants (action, target, targetId). Listing is UUID-ordered, exclusive after cursor, default 50/max 100. A successful issuance or rotation returns an object with key (metadata) and secret (the complete bearer credential). Only this response discloses the secret, after the database commits. Store it securely immediately. It is not recoverable through the API. If the response is lost, inspect metadata and explicitly revoke/reissue; the old key is not restored after rotation. Never put secrets in URLs, logs or browser persistent storage. Listing, revocation and failures never return digest or secret.

400 invalid request, CSRF or transport; 401 missing session; 403 password change required/actor denied; 404 unknown or foreign resource; 409 revoked/expired/ineligible target or quota conflict. Revocation is idempotent and can revoke an expired key. Revoke does not cascade to its replacement. No public API-key authentication endpoint or send endpoint yet. Schema 25 and scoped grants in database-runtime.md required; no new migration.
