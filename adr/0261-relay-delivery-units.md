# ADR 0261 — Relay delivery units, per-recipient outcomes and the handoff boundary

Status: accepted for specification 002 phases 2–4 (schemas 47 and 48). Extends ADR 0052, ADR 0252 and ADR 0255. Supersedes the decision of ADR 0052 that every failure after the fence is `uncertain`, and the five-attempt limit.

## Context

One relay was configured for the whole deployment. A relay that could not be reached left the message `uncertain`, so it was never tried again, although nothing had left.

## Decision

**A transport per organization.** `platform_relay` or `tenant_relay`, chosen in the portal and recorded on each message at enqueue. `direct` is refused until it exists. The recorded kind is never replaced, and a saved relay has no fallback; the platform relay saved in the portal replaces the deployment's `EmailSmtp` settings. Relay passwords are stored with AES-256-GCM, bound to their owner, destination and user, under `EmailDelivery:CredentialKey`. An organization's own relay must resolve to public addresses, and the connection goes to the address that was checked.

**Units and recipients.** A message has delivery units (`email_outbox_deliveries`), one for all recipients of a relay, and a result per recipient (`email_outbox_recipients`). The message state is derived from them. The delivery role has five functions and no table privilege: claim, route, begin, complete, release.

**The handoff boundary.** The transport connects, negotiates TLS and authenticates first. The durable fence (`rystem_delivery_begin`) comes after that and before `MAIL`.

| Failure | Result |
|---|---|
| DNS, address policy, connect, greeting, EHLO, TLS, AUTH (even `535`) | every recipient deferred |
| Refused recipient, or negative reply to `MAIL`, `DATA` or the message | `4xx` deferred, `5xx` rejected |
| Connection lost or timed out before the message data started | deferred |
| Connection lost, timed out or unreadable reply after it started | `uncertain`, never sent again |
| `2xx` final reply, whatever happens afterwards | accepted |
| Process lost after the fence, or result not recorded | `uncertain` by lease recovery |

"Data started" means that the server answered `354` or the client wrote `BDAT`. MailKit's upload progress cannot prove that nothing was sent, so the protocol lines are observed without being stored.

**Retry.** About 1, 5, 15, 30, 60, 120 and then every 240 minutes (±10%) until the organization's retry window ends the recipients still waiting (`expired`). There is no attempt limit.

**Rechecks.** Route and begin repeat the authorization fence. Before anything of a message has left, one suppressed recipient (or a bounce hold) fails the whole message, also while the relay cannot be reached; afterwards only that recipient fails. An enhanced status `5.1.1` in a rejection suppresses the address.

**Readiness.** Send readiness reports the selection, with the same rule as enqueue.

## A claim is used only once it is committed (delivery review, #282)

PostgreSQL sends a result row larger than its output buffer before it commits the statement that made it. The store queried the unsubscribe options and the attachments on a second connection with the claim's reader still open: that connection did not see the lease, got nothing, the rebuilt message did not fit its fingerprint and the message was failed for good.

- The claim is read to its end and closed before anything else happens with its row. A claim whose commit fails gives nothing.
- A message that cannot be put together as it was accepted (fingerprint, content, attachments, unsubscribe options or sender name) is **never** failed for it, neither on first sight nor later. Before, it was failed at once; one test of a damaged sender name now expects it to stay. Nothing is recorded: the lease runs out, the unit waits again a minute later, and the message expires after 120 hours if it never fits. The worker reports `RecoveryRequired`, so a warning is logged each time.
- Why not fail it: the reason can be in the reader (a race like this one, a worker of another release during an upgrade, a setting of the process), and a failed message cannot be brought back. Giving the unit back at once instead would only make it spin. A message that really is damaged costs one claim every few minutes until it expires, and its workers pause 30 seconds after each.

## Deviations from the plan of specification 002

- The dispatcher inside the application delivers both relay kinds; the separate `MailHost` delivery role is phase 6.
- Changes are `POST`, not `PUT`, like the rest of the administration API.
- The authorization epoch fence (ADR 0255) stays; units do not take a new snapshot.
- No delivery events are written: the event outbox of specification 003 does not exist yet.
- The relay session keeps a 45 second limit.

## Consequences

The upgrade is offline and needs new grants for the auth, tenant and worker roles. Existing organizations get the platform relay; new ones must choose before anything is accepted (`409 transport_not_configured`). Mail of an unreachable relay now waits up to the retry window instead of ending `uncertain`, so the queue can grow during an outage, up to the capacity of ADR 0254. Passwords depend on the credential key being kept.
