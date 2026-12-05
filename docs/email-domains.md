# Email domain registration and DNS verification (#25)

Use an authenticated administrator after first access, with same-origin session cookie and a valid X-CSRF-TOKEN for POST requests.

| Method | Path | Result |
|---|---|---|
| GET | /api/admin/email/domains?limit=50 | Own-tenant domain list, UUID cursor `after`, limit 1–100 |
| POST | /api/admin/email/domains | Register pending domain |
| POST | /api/admin/email/domains/{id}/verify | Check ownership using DNS |

Register with JSON `{"name":"example.com"}`. Response 201 includes tenantId, id, name, txtName, txtValue, verified (false initially), verifiedUntil (null initially). Copy the returned TXT owner/value into your DNS provider:

```text
Type: TXT
Name: _rystem-verification.example.com
Value: rystem-verification=<the exact value returned by the API>
```

The example is a placeholder, not a valid token. Some DNS providers require only the relative owner `_rystem-verification`. After propagation, call the verify endpoint. Do not send proof values in the verification request: the backend queries DNS directly. 200 means the exact record was found and exclusive ownership acquired/renewed; the proof is current for 24 hours. 422 means proof missing/mismatched and freshness is cleared. 503 means DNS unavailable; prior freshness is not extended. 409 means duplicate registration, maximum 100 names per tenant, ownership conflict or stale verification attempt. 404 means unknown/foreign domain. 401/403 indicate missing session/insufficient privilege; 400 invalid input/CSRF. 

The challenge is public DNS data. Each registration has its own token. Pending domains do not reserve ownership globally; after verification the first owner keeps the claim even when proof expires or is removed. No release/transfer yet. Keep the TXT record in place. The system uses the configured system resolver; real DNS validation and periodic rechecks are pending #26. SPF/DKIM/DMARC, senders and API keys are not implemented by this increment. 

Upgrade to schema 9 offline and update role grants per [database runtime](database-runtime.md). Domain audit events are stored in email_domain_audit. See ADR 0011.
