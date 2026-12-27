# Selling the platform as SaaS through Licensing Hub

**Feature**: 013 · **Date**: 2026-12-26 · **Issue**: #295 (first slice) · **Decision**: [ADR 0276](../../adr/0276-marketplace-saas-through-licensing-hub.md)

One installation is sold on the Azure Marketplace as a multi-tenant SaaS offer. The platform never calls Microsoft: it talks only to the company Licensing Hub (IP API key, signed webhooks). The hub prices the usage; the platform only counts what is used.

## Owner clarification (2026-12-26)

In the owner's words, translated: "We decide in Licensing Hub anyway, so we will set up in Licensing Hub how the subscription works; in this app we have to check whether the subscription is active, and [provide] the information of having sent emails and other things, with the related cost."

1. The platform holds no subscription or pricing rule. It checks that the subscription is active and reports usage.
2. Usage is reported per consumption tag. Sent e-mail (`email_sent`) is the only billed item today; another can be added without redesigning the record of usage, the reports or the screens. No other billable item exists.
3. Customers and the operator see quantity and cost in PAU as the hub returns them. This reading of "the related cost" is an interpretation (013-PD-06), still to be confirmed by the owner.

## User stories

| ID | Story | Priority |
|---|---|---|
| 013-US-01 | As the owner, I switch the marketplace mode on in my installation; a self-run installation is unchanged while it is off. | P0 |
| 013-US-02 | As a buyer, after I submit the hub landing page my organization exists, my purchase is confirmed and I sign in with Microsoft. | P0 |
| 013-US-03 | As the vendor, every recipient accepted for sending is reported to the hub once, even after failures and with several replicas. | P0 |
| 013-US-04 | As the vendor, a suspended or cancelled customer cannot send, even if an event is lost. | P0 |
| 013-US-05 | As a customer administrator, I see my plan, status, included, used and remaining quantity, what was reported and what it costs. | P1 |
| 013-US-06 | As the operator, I see the subscriptions, their quantities and costs, the reporting backlog and errors. | P1 |

## Words

- **Subscription**: one Marketplace purchase, identified by `marketplace.subscriptionId`. It is one service and one organization. The same Microsoft Entra tenant may have several.
- **State**: `pending` (not yet confirmed), `active`, `suspended`, `unsubscribed`.
- **Meter**: something the platform counts. Today only `email`, one for each accepted recipient.
- **Consumption tag**: the hub's code under which a meter is reported; for `email` it is `email_sent` unless configured otherwise.
- **PAU**: the hub's unit of cost. The platform never converts it to money.

## Acceptance criteria

**Mode**

- **013-AC-01** With `Marketplace:Enabled` off (the default) no marketplace route exists, no worker runs, no Microsoft sign-in is offered and acceptance behaves as before.
- **013-AC-02** With it on, a missing or weak setting stops the host at start.

**Webhook and provisioning**

- **013-AC-03** A request without the right key, or whose signature, signed headers or body do not match, or older or newer than five minutes, is refused with 401 and changes nothing.
- **013-AC-04** `webhook.test` and unknown event types are acknowledged and change nothing.
- **013-AC-05** `landing.submitted` creates one organization named after the customer and its first administrator from `activatedBy.objectId` and `activatedBy.tenantId`, never from an e-mail address. Repeated and concurrent deliveries create nothing more. A second purchase of the same tenant is a second organization.
- **013-AC-06** The answer is 2xx before the hub is asked to confirm; confirm is retried until it succeeds.
- **013-AC-07** Without `activatedBy` no organization is created and nothing is confirmed; the operator sees why.
- **013-AC-08** Events arriving twice or out of order do not undo a newer state. `unsubscribed` is final.
- **013-AC-09** The state is reconciled with the hub's status at least every five minutes and after every lifecycle event, so that a lost event cannot leave a cancelled customer sending.

**Sending rules**

- **013-AC-10** In `pending` or `suspended`, sending is refused: public API `403 subscription_inactive`, SMTP submission `550 5.7.1` with a reason, portal test sends too. Sign-in, reading and receiving keep working. Mail already accepted is still delivered.
- **013-AC-11** In `unsubscribed`, additionally no new mail is received. Nothing is deleted automatically.

**Usage**

- **013-AC-12** Each recipient accepted by the public API or SMTP submission is one unit, recorded in the acceptance transaction. Refused requests, repeated requests with the same idempotency key and portal test sends record nothing.
- **013-AC-13** Usage is sent to the hub in batches with a stable `Idempotency-Key` and body; retries and several replicas neither lose nor double count. A batch of an active or suspended subscription that the hub refuses is kept, retried and shown (AC-25 to AC-28 say what happens after a stop).
- **013-AC-14** A customer administrator sees plan, state, the hub's included, used, remaining and billable quantities with their period, and the platform's reported and waiting quantities. The operator sees every subscription with backlog and errors. No price or amount in a currency appears anywhere.
- **013-AC-20** No fee, proration, cancellation charge, included quantity or price is set or worked out in the platform: only the state of the subscription decides whether it may send, and the fee it shows is the hub's (AC-23).
- **013-AC-21** Usage is recorded, batched and reported for each meter. A batch keeps the tag configured when it was formed (`Marketplace:Tags:Email`), so a retry is the same request even after the setting changes. Usage of a meter without a tag waits and is not lost.
- **013-AC-22** The cost the hub answers to a report (rated PAU, included, billable, remaining) is kept with the report, and the hub's days of the last 31 (reconciliation: quantity, included, billable, rated PAU, what was sent to Microsoft) are read and kept. Customer and operator views show these figures as given, never added, rounded or converted, and say "not yet rated" where the hub gave none. The hub's days and periods are shown as UTC dates.
- **013-AC-23** Where the hub's status carries the recurring fee (`fee.monthlyPau`, `accruedPau`, `periodStart`, `periodEnd`, `accrual`), the subscription page shows it as given, the monthly fee first: the charged amount stays 0 until the hub closes a day. Where a day of the reconciliation carries `usageEvent.feePau`, the day shows it. What the hub does not say (an older hub) is not shown. A subscription the hub does not bill (`billed: false`, test or trial) says the fee is not charged. The value is taken only while the hub says `Subscribed` and otherwise the last one is kept, so that a stop never turns a paying subscription into a test or trial one. After a cancellation the status is not read again: the charged amount is not shown and the page points to the cost by day.
- **013-AC-29** A figure that can no longer be true is not shown. After a cancellation the included, used and remaining quantities are not shown and the page points to the cost by day. When the hub says the plan has no bundle (`license_not_found`), neither the fee nor the quantities of the previous plan are shown. A report set aside as not billed shows no cost.

**Usage around a suspension or cancellation** (contract of the hub, section 4.2)

The hub takes usage accepted before the stop: it must say when it happened (`occurredAt`), be at most 24 hours old and, after a cancellation, arrive within 4 hours of it.

- **013-AC-24** A batch holds usage of one UTC day only, and never usage accepted before and after the instant at which the subscription was suspended or cancelled. That instant is the earlier of when the platform learnt it and of `endedAt` in reconciliation. `occurredAt` is the latest acceptance of the batch.
- **013-AC-25** A suspension, cancellation or reinstatement makes waiting reports due at once, and usage of a stopped subscription is sent before other usage.
- **013-AC-26** When the hub refuses (`409 subscription_not_active`) a batch of a stopped subscription that holds usage of more than one instant, it is split in two by time and both are offered again, so that the part before the hub's own instant is not lost with the rest. A batch of which no part could pass (latest instant older than 24 hours, or cancelled more than 20 hours ago, the hub's widest window) is not split.
- **013-AC-27** After a cancellation a transient failure (call limit, unreachable, unexpected answer) is retried within a minute while the usage is less than 24 hours old, hourly afterwards. Only a definitive refusal (`409 subscription_not_active` or `idempotency_conflict`) that is not split sets the batch aside as **not billed**: it is kept, not sent again and shown to the operator. Younger batches that were never sent are set aside with it; one already sent is asked about again, since the hub may have it. While suspended nothing is set aside: refused usage waits and is sent at once after a reinstatement.
- **013-AC-28** Where a day of the reconciliation carries `usageEvent.latePau`, the day shows it; an older hub returns none.

**Calls and figures**

- **013-AC-19** All replicas together call the hub at most 270 times a minute, confirm and status before usage. An answer that is not the hub's (no `accepted`, no `active`, no state) never counts as success.

**Sign-in**

- **013-AC-15** Customer administrators sign in with Microsoft (multi-tenant app, authorization code with PKCE, state, nonce, issuer, tenant and audience checked). Only the recorded object and tenant sign in; no account is matched by name or e-mail.
- **013-AC-16** The second factor stays mandatory: a Microsoft sign-in counts as one only when the ID token's `amr` contains `mfa`; otherwise the platform's authenticator is required as for any account.
- **013-AC-17** An administrator adds colleagues of the same Entra tenant by object ID. A visitor who is not an administrator is shown their own object ID to send to one.
- **013-AC-18** A Microsoft account has no password here: password sign-in, change and reset do not apply to it. A colleague can remove its second factor.

## Proposed defaults for the owner

Confirm or change; they are recorded as 013-PD in [questioni-aperte](../questioni-aperte.md).

| ID | Default |
|---|---|
| 013-PD-01 | Suspended: no sending; sign-in, reading and receiving continue; accepted mail is delivered. |
| 013-PD-02 | Unsubscribed: no sending and no new mail; sign-in and reading continue; data kept at least 30 days; no automatic deletion at all. |
| 013-PD-03 | No sending before the hub confirms the purchase. |
| 013-PD-04 | While the hub cannot be reached, the last known state stays. |
| 013-PD-05 | Reported usage is kept 400 days; unreported usage is kept until reported. |
| 013-PD-06 | "The related cost" is the hub's PAU: per report and per day and tag. The platform shows no total of its own, because the hub returns none for a period. |

## Out of scope (next slices)

- Several "services" inside one customer organization (since added: [014](../014-organization-services/spec.md)).
- Per-organization sending limits and automatic suspension for abuse (since added: [015](../015-sending-limits/spec.md)).
- Deleting or exporting the data of a cancelled customer.
- E-mail invitations for colleagues.

## What can still be lost

The hub takes late usage for 4 hours after a cancellation and 24 hours after the acceptance. If neither the platform nor the hub can talk for that long, the usage is set aside as not billed. The hub does not say the instant of a suspension, so the split of AC-26 finds it by trying. What a suspended subscription had not reported is never billed if it is cancelled instead of reinstated.
