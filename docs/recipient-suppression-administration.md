# Recipient suppression administration

Base: /api/admin/email/suppressions. Requires tenant administrator session, completed first password change, existing HTTPS policy and X-CSRF-TOKEN. All responses use no-store.

| Method | Path | JSON body | Success |
| --- | --- | --- | --- |
| POST | /api/admin/email/suppressions | {"address":"person@example.net"} | 204 |
| POST | /api/admin/email/suppressions/list | {"after":null,"limit":50} | 200 |

List returns entries (address, createdAt, source, actorId) and nextAfter. Pass nextAfter in the JSON body of the next request, not the URL. A full page may have an empty successor; null indicates the end. Default limit 50, max 100. Source manual has actorId; source hard_bounce or complaint may retain an original manual actorId if the entry was promoted. Source complaint ([spam complaints](spam-complaints.md), schema 74) is never releasable; an entry stays or becomes one when a complaint arrives for it. No internal source-message ID is returned.

Addresses are normalized and case-folded; repeated add preserves the original audit record. Unknown fields and invalid input return 400, missing session 401, forbidden 403, capacity exceeded 409. Tenant identity is derived from the session, never from input. No automatic unsuppression or hold release. Do not log request/response bodies or email address cursors. Configure the scoped role according to database-runtime.md (schema 29 suppression grants, current schema 33).

## Explicit manual release (#83)

List entries now also include revision (UUID) and canRelease (boolean). POST /api/admin/email/suppressions/release with JSON {"address":"person@example.net","revision":"<current revision UUID>","reason":"confirmed_error"} and X-CSRF-TOKEN. Reason must be confirmed_error or confirmed_reconsent; administrator must verify the basis. 204 success; 409 missing/stale/protected or audit capacity; 400 invalid; 401/403 session/actor failure. Never retry using a newly fetched revision without renewed review. Only new post-migration manual entries can be released; legacy manual entries and hard bounce exclusions remain protected. Release records audit and does not release tenant holds, requeue messages or erase audit. Do not log bodies. Schema 33 requires regrant of list and new release function.

## Overflow hold reconciliation (#84)

GET /api/admin/email/suppressions/hold returns held and hold (null or revision, heldAt, evidenceComplete, remaining). POST /api/admin/email/suppressions/hold/reconcile with {"revision":"<current hold UUID>"} and CSRF returns released, moved, remaining. At most 100 entries move into permanent hard-bounce suppression per call. Free manual slots via reviewed release; a full list leaves the hold in place. Only complete holds with all evidence reconciled and audit capacity can clear. Older or evidence-cap-overflow holds remain blocked even when remaining is zero; no bypass. Stale/missing revision returns 409. No addresses in hold metadata. Schema 34 requires additional scoped function grants.

Update (#94): internal DSN application only permits hard suppression from independently correlated, provenance-verified failed 5.1.1 evidence. Live feedback acquisition not yet enabled.

Update (#101): schema 37 guarantees persisted hard exclusions always have release_allowed=false, repairs existing inconsistent metadata without changing revision/audit. Scoped list/release already independently denied hard release.
