# ADR 0012 — Domain lifecycle and irreversible identity retirement

Status: accepted (#29, parent #26).

Migration 010 introduces enabled and retired flags. Existing identities are enabled and not retired. The domain response exposes enabled and claimed, separately from current verified freshness. Disabling clears verification freshness but preserves exclusive ownership if already claimed. Re-enabling requires a fresh DNS verification, and does not restore prior freshness. Disabled registrations reject verification. Same-state enable/disable is idempotent and produces no additional event.

Release is an explicit tenant-admin operation with CSRF and transaction-local RLS. It permanently retires the identity, clears ownership and verification, and disables the record. Retired records are hidden from normal listings; verification, enable/disable and repeated release return 404. The partial tenant/name unique index allows a new registration with a new UUID and a new random TXT challenge. Existing retired rows and their audit remain; no ordinary runtime update can revive them (restrictive RLS UPDATE policy). The global claimed-name index remains exclusive. Another tenant can claim the released name only with its own valid proof. There is no automatic transfer or privileged bypass.

Every write locks the active tenant, rechecks administrator identity/version/first-access and uses the existing lock order. Status changes increment verification_version; DNS finalization requires the exact current version and an enabled non-retired record. A stale asynchronous DNS result cannot reclaim a released identity or restore disabled verification. Release/enable/disable and audit commit together. Audit includes domain.disabled, domain.enabled and domain.released without TXT values.

Cap current domain registrations at 100 and total retained identities at 1000 per tenant to limit storage growth until retention is implemented. No physical deletion is exposed. The tenant runtime role needs UPDATE on enabled and retired in addition to prior grants; no DELETE. The database owner remains trusted and can bypass RLS.

Future sender and key persistence (#27/#28) must refer to the immutable domain ID and require current enabled, claimed, not retired, fresh verification and active tenant. Never reassociate old sender identities or grants by DNS name after release/re-registration. Disabled domains cannot authorize dispatch. #5 must revalidate at dispatch, coordinate with lifecycle, and not revive old queued messages under a replacement identity.

Periodic DNS revalidation, abuse controls and controlled resolver tests remain #30; SPF/DKIM/DMARC and signing keys remain #31. Audit retention and deployment verification remain #24. No real send endpoint or production release.

Update (#32): ADR 0013 adds persistent manual DNS budgets and controlled DNS resolver tests. Periodic refresh and resolver/public-zone policy remain #33.
