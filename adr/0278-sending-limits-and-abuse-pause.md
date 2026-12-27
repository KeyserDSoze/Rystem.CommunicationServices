# ADR 0278 — Sending limits and automatic pause for abuse

Status: accepted. Feature [015](../specs/015-sending-limits/spec.md).

## Context

All customers of an installation send from the same relay or the same addresses. The limits that existed count requests (60 a minute per key, 200 per organization) or one mailbox user (30 messages a minute, 1,000 recipients a day): none bounds what one organization sends in a day, and nothing stops a sender whose list is dead.

## Decision

**In the database, at the one place every message passes.** A trigger before the insert into `email_outbox` refuses or counts, in the transaction of the acceptance and under the organization's row lock that every acceptance already takes. No process keeps a counter, so replicas add no allowance, and a path added later is covered. SMTP submission also asks at `MAIL` and `RCPT` for a readable refusal, and before scanning and storing a message whether all its recipients fit, so that refused messages leave no content behind.

**Counters, not scans.** Accepted recipients are added to one row per organization and minute; an hour or a day is a sum. A minute leaves a window only when all of it is older than the window, so no 60 minutes ever hold more than the hourly figure. Rows are dropped after a day.

**The rate is computed from answers.** A trigger on the state of each recipient, and one on delivery reports, add to one row per organization and hour: answered recipients and permanent address failures. A failure counts in the hour its recipient was answered, so the share never passes 100 %. The same trigger pauses, in the same transaction: no worker has to run, and replicas cannot disagree.

**Only mailbox answers count** (015-AC-10). Policy refusals and blocklists, authentication, DNS, connection and signing failures are ours or the relay's, not evidence about the customer's list. Domain failures are decided by our own DNS and never reach a server, so they do not count either. A relay the customer runs is not evidence: it could accept anything to hide dead addresses elsewhere. A return path shared by several recipients lets any of them forge a report about the others, so such reports count for at most half of them.

**A pause holds the queue.** New mail is refused, `rystem_delivery_claim` skips the organization and `rystem_delivery_begin` refuses the handoff of what was claimed before. An abuser's queued thousands do not leave while the operator looks.

**Separate from billing.** The pause is its own row, not a subscription state and not the deactivation of the organization: receiving, reading and signing in go on, and only the operator ends it.

**Levels.** `standard` for organizations that existed before and for the platform's own, `starting` for new ones. The operator raises a customer by level or by figures of its own.

**Signals.** The dispatcher claims each automatic pause once and writes the warning and the counter, whichever process recorded the answer that caused it. Mail delivery hosts export no metrics, so they claim only a pause left unclaimed for five minutes.

## Rejected

- Counting `email_outbox` rows of the last day at each acceptance: the cost grows with the customer, and retention or an edit of the rows would change the allowance.
- In-memory or gateway limits: each replica would give its own allowance, and SMTP does not pass a gateway.
- Counting every bounce: a blocklisted relay or a broken DNS would pause every customer at once.
- A sudden-increase rule without a history of the customer.

## Consequences

- Refusals reach the applications of customers: `429 sending_limit_reached`, `403 sending_paused`, `451`.
- Mail held by a pause can expire; it was accepted and, on a marketplace installation, stays counted.
- Upgrading needs the new grants: run `provision.sh prepare` and `grant` (or the installer) as for any schema.
- Spam complaints are still not seen; see the follow-ups of the specification.
