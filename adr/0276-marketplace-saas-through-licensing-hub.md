# ADR 0276 — Marketplace SaaS through Licensing Hub

Status: implemented, verified with stand-ins and the hub's local stack; never run against Azure, Microsoft Entra or the Azure Marketplace. Feature [013](../specs/013-marketplace-saas/spec.md).

## Decision

**Optional mode.** `Marketplace:Enabled` is off by default. All marketplace behaviour depends on rows that only the webhook creates.

**One subscription, one organization.** The key is `marketplace.subscriptionId`. The Entra tenant only limits who can sign in.

**No rules of sale here.** Plans, fees, proration, cancellation charges, included quantities and prices live in Licensing Hub. The platform checks that the subscription is active and reports what was used (owner clarification, 2026-12-26).

**Meters and tags.** A usage row names a meter; the only one today is `email`, recorded by the trigger below. A batch holds one meter and the hub tag configured for it when it was formed, so retries stay equal. Another item needs a place that records its rows, its tag in `Marketplace:Tags`, and a label; tables, reporting and views do not change. A meter counts whole units.

**Rules in the database.** A trigger on the insert into `email_outbox` refuses acceptance unless the subscription is `active`, and another records one usage row per accepted message (`api_key` and `mailbox` origins). Every acceptance path, present and future, passes through that insert, in its own transaction; a status change locks the organization row first, as every acceptance does, so there is a clear before and after. SMTP submission also asks at `MAIL` and `RCPT` for a readable refusal.

**Outbox to the hub.** Usage rows are grouped into immutable batches. The batch identifier is the `Idempotency-Key` and the body is rebuilt from the stored batch, so a retry is byte-equivalent. Replicas take rows with `SKIP LOCKED` and batches with a lease.

**One call budget.** The hub allows 300 requests a minute for the key. The budget is a row in the database that every claim draws on: a burst of 30 and 4 a second, so at most 270 in a minute, with 10 kept for confirm and status. Usage that has no call merges into the next batch. A `429` for the key pauses all replicas for 30 seconds.

**Cost is quoted, never computed.** Each report keeps what the hub answered (`ratedPau`, included, billable, remaining; a `duplicate` answer repeats the first). The workers also read the hub's reconciliation of the last 31 days: hourly, daily once cancelled, and about five minutes after a report, with a lower claim on the call budget than usage. Views show those figures as received and "not yet rated" where there are none. The portal pods never call the hub.

**Late usage.** The stop instant is kept when a state changes (a database trigger, whoever changed it), with `endedAt` of reconciliation when it comes. The claim orders stopped subscriptions first and cuts batches at UTC midnight and at that instant; the result of a refused report splits or sets aside, under the same per-subscription lock as events. It splits only while some part could still pass, so usage already too old does not become one call per message.

**Events are hints, status is the truth.** Events are checked (static key and HMAC over time, event ID, type and raw body, five minutes), de-duplicated on the idempotency key and on the signed event ID, and applied in one transaction: restrictive events at once, older ones ignored. Every lifecycle event and a five-minute timer then read the hub's status. A state read is discarded if an event changed the subscription meanwhile.

**Sign-in.** Authorization code with PKCE against the multi-tenant endpoint; the ID token is checked against the metadata of its own tenant. The identity is the pair tenant ID and object ID. No e-mail matching and no linking to a password account.

**Second factor.** Operators keep local accounts with mandatory TOTP. For Microsoft sign-in the platform accepts Microsoft's second factor only when the signed ID token says so (`amr` contains `mfa`, an optional claim the owner adds to the app registration). Otherwise the platform's own authenticator is required. Nobody is locked out by a missing claim, and no tenant without MFA gets in with a password alone.

**Least privilege.** A new role `rystem_marketplace` executes the webhook and worker functions and reads no table. The chart gives the webhook key and signing secret to the `api` pods, the hub API key to the `dispatch` pods, and the Entra client secret to the `portal` pods.

## Rejected

- Recording usage in the application code of each path: a new path could forget it, and a crash between the two writes would lose it.
- Deactivating the organization on suspension: it would also stop sign-in and receiving.
- Trusting `amr`-less Entra tokens as two factors, or a second TOTP for everyone: the first cannot be verified, the second punishes tenants that already enforce MFA.
- One organization per Entra tenant: a customer buys once per service.

## Consequences

- Since the hub takes usage accepted before a suspension or cancellation (contract 4.2), batches never mix UTC days or the two sides of a stop, stopped subscriptions are flushed first, a refused mixed batch is split by time, and only what the hub will never take is set aside and shown (013-AC-24 to AC-27). The instant of a suspension is not told by the hub: splitting finds it.
- If the hub is unreachable the last known state stays; a cancelled customer whose events are also lost keeps sending until the hub answers.
- Upgrading needs the new role: run `provision.sh prepare` (or the installer) before the grants.
