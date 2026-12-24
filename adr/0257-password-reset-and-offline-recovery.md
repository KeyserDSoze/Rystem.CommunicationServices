# ADR 0257 — Colleague password reset and offline administrator recovery

Status: accepted for 012-FR-010 and 012-FR-011 (schema 44).

## Context

A lost password had no way back without editing the database. Bootstrap never resets an existing account, and membership offered only create, enable and disable.

## Decision

- `POST /api/admin/organizations/current/administrators/{id}/reset` sets a temporary password on another administrator of the caller's organization. It refuses the caller's own account and the platform administrator. The `SECURITY DEFINER` function `rystem_reset_password` repeats the membership checks (tenant lock, current actor version) and is granted to the authentication role, the only runtime role that handles password hashes; the tenant role gains no column grant. It ends the target's sessions and writes `administrator.password_reset`; a trigger forgets the target's known browsers. A disabled account stays disabled.
- `Applications --reset-administrator` recovers any account with the schema owner connection, following the shape of `--verify-restored-database`: one argument, settings from configuration, no listener, no migration. The function `rystem_recover_administrator` is granted to nobody, and startup validation refuses a runtime role that can execute it.

## Consequences

- An administrator can take over a colleague of the same organization. That is the existing trust level (they can already disable each other) and is audited.
- The platform administrator cannot reset administrators of other organizations over HTTP; the operator uses the command.
- Anyone holding the owner connection could already change the database; the command makes the supported change complete and audited.
- Schema 45 extends both functions to remove the second factor, and a reset now needs the actor's code ([ADR 0258](0258-administrator-second-factor.md)).
