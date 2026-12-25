# ADR 0272 — Mail event outbox and polling

Status: accepted for specification 003 phases 1 to 3 (schema 68). Webhooks (phases 4 to 9) are not decided here.

## Context

An application could read the state of a message but not what happened to each recipient, and nothing recorded the history. State changes happen in several restricted SQL functions and will happen in more.

## Decision

**Events are appended by triggers, not by each function.** Deferred constraint triggers on the outbox, on its recipient states and on the bounce records call one owner-only function, `rystem_mail_event_append`. The event therefore commits or rolls back with the change, every present and future producer is covered, and no function signature or grant of the delivery pipeline changes. Running at commit, the triggers see the final attempt count, reason and transport of the unit.

**One change is one event.** A deduplication key per tenant is derived from the message, the recipient position and the outcome (and the attempt, for deferrals). The same report or completion applied twice adds nothing.

**Ordering is per message.** A counter row per message gives strictly increasing sequence numbers. It is taken at commit, after every other lock of the transaction, and the transactions that change a message's recipients already hold that message's row, so it adds no lock order to the existing ones.

**No foreign keys.** Events outlive their message until their own 30 days, and a reference to the organization would take a row lock that delivery functions could deadlock on. The counter of a deleted message is removed with it.

**Events carry no address and no text.** Only identifiers, positions, codes and a closed list of reasons; table constraints and the payload writer both refuse anything else.

**Reading is per message.** The key that sent a message reads recipient states and events through its status login; an administrator reads events of the organization's messages through the tenant role. There is no tenant-wide feed. Status and recipients are read in one repeatable-read transaction.

**The public edge admits two parameters on one path.** It refused every query string; `after` and `limit` are now allowed on the events path only.

## Differences from the plan

- Triggers instead of calls added to each state function.
- The payload type is `MailEvent` in `Domains/Mail/MailEventPayload.cs`.
- A recipient's state is derived from the recipient and bounce records, not from the last event, so that it survives event retention. Its reason comes from the event while that exists and is derived more coarsely afterwards.
- DNS drift and operation events (005 T051) are not written: the 003 catalog is closed and every event belongs to a message.

## Consequences

Schema 68. `rystem_outbox_status` executes three functions and `rystem_tenant` one more. No events exist for history before the upgrade. `email.complained` has no producer until complaint reports are processed.
