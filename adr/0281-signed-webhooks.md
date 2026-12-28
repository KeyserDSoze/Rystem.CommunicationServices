# ADR 0281 — Signed webhooks

Status: accepted. Feature [003](../specs/003-events-webhooks/spec.md), schema 76. Guide: [webhooks](../docs/webhooks.md).

## Context

The [event outbox](0272-mail-event-outbox.md) records what happens to each message and applications could only ask. Telling them means an outgoing request to an address a customer chose: a way to reach whatever the platform can reach, unless bounded.

## Decision

**Deliveries are made where events are made.** `rystem_mail_event_append` also inserts one delivery for each active webhook that asked for the type (at most 5), in the producer's transaction. It locks no webhook row and no foreign key can refuse it, so webhooks cannot fail or slow the sending of mail. A webhook that is not active gets nothing; a replay recovers it while events are kept.

**PostgreSQL is the queue.** A claim takes an advisory lock, gives each organization turns, takes at most 4 deliveries of one webhook at once and new events before replayed ones, and leases them for 60 seconds. A process that stops after sending leaves a lease to run out and the same event is sent again: delivery is at least once, and receivers deduplicate by `webhook-id`.

**A dispatcher of its own.** Runtime profile `Webhooks`, off by default, with a login that executes four functions and reads no table. It decrypts signing secrets; the portal only encrypts them (AES-256-GCM, a key of its own, the tenant, webhook and secret bound as associated data). Any number of replicas run; the autoscaler reads how many deliveries are due.

**What the sender pod can do in the database is more than that login.** Like the other hosts of the application it starts with the runtime connections too, so it also holds the `rystem_auth` and `rystem_tenant` logins and can act as them: the sign-in and provisioning functions, and the data of any organization whose identifier it sets. The dispatch role bounds what the dispatch code does, not what someone who takes over the process could do, and this is the one process that talks to addresses customers choose. A start-up without those two connections would be needed to narrow it; it is not done.

**Where a request may go.** `https`, a DNS name, port 443 or 8443, checked when saved and again at every attempt: the name is resolved, any address that is not public refuses the request, and the connection goes to a checked address with the usual certificate and name validation. No redirects, proxy, cookies or connection reuse; 10 seconds; the answer is read a little and thrown away. Saving a name that does not resolve yet is accepted; the test tells. Private destinations exist for tests only and Production refuses the setting. The deployment also restricts egress.

**The format is Standard Webhooks' symmetric `v1`,** with a published test vector and a verifier with no dependencies (`tools/webhooks/verify-signature.py`). The body is rendered from the stored event, so retries are byte-identical; only the timestamp and signature change. The recipient's address is the one joined value, sent only when the webhook asked for it both when the event happened and at sending, while the message keeps it.

**States and limits.**

- A webhook is `pending` until a test answers `2xx`, and again after its address changes or it is turned on; `disabled` by an administrator, after `410`, or after 5 days of failures without a success. Turning off or deleting cancels what waits; deleting removes the history. What a replay queued is removed instead of cancelled, so replaying and turning off over and over stores nothing.
- 10 attempts over about three days; a test is tried once. A secret that cannot be read postpones without using an attempt.
- Tests, redeliveries and replays: 10 a minute for each organization. A replay queues at most 10,000 events, one at a time for each webhook, and all replays of an organization at most 50,000 in 24 hours (`replay_quota_exceeded`). Both counts are kept apart from the webhooks, so a new webhook does not start them over.
- Events and delivery history are removed after 30 days. One run of retention, at most once a minute, removes up to 200,000 deliveries: more than five times the events it removes, since each event makes up to five.

**What is kept and told.** Of an answer: time, status, duration and a fixed failure category. Changes are in the organization's audit; an automatic disable has no person as actor. Metrics count attempts by outcome alone, and logs hold no address, URL, secret or message.

**Installation.** The Azure installer turns webhooks on (`webhooks.enabled`); the application, the chart and Terraform keep them off unless asked. The `webhooks` service may connect to public addresses on 443 and 8443.

## Consequences

- A receiver that is slow holds up only its own 4 places.
- No order is guaranteed: consumers order by `sequence` per message.
- One claim at a time across replicas bounds the claim rate, not the sending: each claim takes up to 32 deliveries.
- One secret key at a time: replacing it needs a new secret for every webhook, with no overlap.
- Customers cannot get a fixed source address or client certificates from this design; the NAT gateway of the Azure installation happens to give one address, which is not promised.
