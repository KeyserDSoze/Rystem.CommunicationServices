# ADR 0255 — The send fence follows authorization changes, not DNS refreshes

Status: accepted for 002-FR-010 (schema 42). Changes ADR 0024, ADR 0028 and ADR 0056.

## Context

`email_domains.verification_version` served two purposes. It is the concurrency token of DNS verification, so every periodic or manual attempt raises it. It was also what the send fence and DKIM signing compared. With DNS refresh on by default (ADR 0254), a queued message processed around a refresh could not be signed or handed off: it ended as `failed` with `authorization_denied` when the refresh fell between signing and handoff, and otherwise used up its retries until `retry_exhausted`.

## Decision

- `email_domains` gains `authorization_version`, the value captured at enqueue and compared at handoff. A database trigger raises it only for a real change: enable or disable, release, claim change, ownership proof removed, or proof established again after it had lapsed or expired. The tenant suspension trigger raises it too. Renewing a live proof, reserving a verification attempt and a resolver outage leave it unchanged.
- `dkim_proof_floor` records the verification version at the last such change. Signing accepts a selector publication proof observed at or after it, instead of one observed at exactly the current verification version. The proof must still be unexpired (at most 24 hours and never beyond the ownership proof), and a refresh that finds the record missing still clears it.
- Signing snapshots report `authorization_version` as their domain version, so the handoff function and the worker are unchanged. Signatures and result columns of the replaced functions are unchanged, so existing grants remain.
- Existing rows start with both values equal to the verification version: messages queued before the upgrade keep the outcome they would have had.

Everything else the fence checks is unchanged: tenant, key, sender and group state and versions, proof expiry, suppression and holds.

## Consequences

- A selector proof stays usable for signing while its domain is being refreshed. The portal keeps showing it as unverified until it is checked against the current verification version, and activation still requires that.
- A message denied by a real change is never sent. When the change prevents signing before the handoff, the message is retried and ends as `retry_exhausted`, as before; `authorization_denied` is recorded when the handoff fence is reached.
- The tenant database guard refuses a tenant role that may update either new column.

## Alternatives

Re-snapshotting authorization at each attempt would let a disabled and re-enabled domain release old mail. Stopping refresh from raising the verification version would remove the fence against stale DNS answers.
