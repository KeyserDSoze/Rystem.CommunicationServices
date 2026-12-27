# Sending limits and automatic pause for abuse

**Feature**: 015 · **Date**: 2026-12-27 · **Issue**: #295 (last item), #296 (complaints, content filtering) · **Decisions**: [ADR 0278](../../adr/0278-sending-limits-and-abuse-pause.md), [ADR 0279](../../adr/0279-spam-complaints.md), [ADR 0280](../../adr/0280-content-filtering-of-outgoing-mail.md)

One customer must not be able to harm the reputation the other customers send with. Every organization may send only so many recipients in an hour and in a day, a new one fewer. When the answers of the receiving servers show that an organization writes to many addresses that do not exist, or mailbox providers report that its recipients mark its mail as spam, its sending stops until the operator releases it.

Outgoing mail can also be checked for spam and abuse before it is accepted ([content filtering](../../docs/content-filtering.md)).

No price, plan or quantity of the marketplace takes part: these are technical limits.

## Words

- **Recipient**: the unit everything is counted in. A message to three addresses is three.
- **Allowance**: how many recipients an organization may have accepted in any hour and in any 24 hours.
- **Level**: `starting` (a new organization) or `standard`. Each has a default allowance set by the operator; an organization may also have its own figures, which win over the level.
- **Pause**: the organization may not send. It is not the suspension of a subscription (feature 013): it has its own reason, its own release and it never stops receiving or reading.
- **Permanent address failure**: a receiving server says the mailbox does not exist or is disabled.

## User stories

| ID | Story | Priority |
|---|---|---|
| 015-US-01 | As the operator, a customer cannot send more than its allowance, whatever way it sends and however many replicas run. | P0 |
| 015-US-02 | As the operator, a new customer starts with a small allowance that I raise when I trust it. | P0 |
| 015-US-03 | As the operator, a customer that sends to many dead addresses, or is reported as spam too often, is paused without anyone watching. | P0 |
| 015-US-04 | As the operator, I see every customer's use, failure rate and pause, and I pause and release with a reason. | P1 |
| 015-US-05 | As a customer administrator, I see my limits, how close I am, and why I am paused and what to do. | P1 |
| 015-US-06 | As the operator, mail that is judged spam or abuse is refused before it leaves, with a filter I choose to run and set up. | P1 |

## Acceptance criteria

**Limits**

- **015-AC-01** An acceptance that would take an organization over its hourly or daily allowance, counted over the last 60 minutes and the last 24 hours, is refused whole: nothing is stored, counted or billed. This holds for the public API (inline and template), SMTP submission and both portal test sends, and for any later path, because the check is in the database transaction that queues the message.
- **015-AC-02** Concurrent acceptances, in any number of processes, never exceed the allowance.
- **015-AC-03** A message with more recipients than the per-message maximum, or than a whole hour or day allows, is refused as such and not as something to try again.
- **015-AC-04** The public API answers `429` with code `sending_limit_reached`, the window (`hour` or `day`), the seconds after which the same message fits, and a `Retry-After` header. Too many recipients is `422 too_many_recipients` with the maximum.
- **015-AC-05** SMTP submission answers `451 4.7.1` for an exhausted allowance, at `MAIL` when nothing is left and at the end of `DATA` when the message does not fit, before its content is scanned or stored; too many recipients is `452 4.5.3` at `RCPT`.
- **015-AC-06** A repeat of an accepted request (same idempotency key) is answered as before, also when the allowance is exhausted or the organization paused, and counts nothing.
- **015-AC-07** Organizations that exist at the upgrade and the platform's own organization are `standard`; every organization created afterwards is `starting`.
- **015-AC-08** The operator sets the two level defaults, the per-message maximum and, per organization, the level and its own figures. Out-of-range values are refused. Every change is recorded with who made it.

**Pause**

- **015-AC-09** Sending is paused automatically when, among the recipients answered within the window, there are at least the minimum number of answers, at least the minimum number of permanent address failures, and their share reaches the threshold.
- **015-AC-10** Only an answer of a server about a mailbox counts: accepted by the next server, refused at delivery with `5.1.1`, `5.1.3`, `5.1.6` or `5.2.1` (and `5.4.1` from the recipient's own server on direct delivery), or a later delivery report of an unknown mailbox (`5.1.1`). Deferrals, expiry, connection, DNS, authentication and signing failures, policy, content and system refusals (`5.7.x`, `5.3.x`, `5.6.x`), domain failures (`5.1.2`, `5.1.10`, `5.4.4`), refusals without an enhanced code and uncertain handoffs count neither way. Nothing counts from a relay the organization runs itself: it can answer what it likes. Where one return path serves several recipients of a message (an aligned relay), delivery reports count for up to half of them, so that one recipient cannot write failures about all the others.
- **015-AC-11** Mail to the organization's own verified domains counts neither way, so that it cannot dilute the rate.
- **015-AC-12** The operator can pause an organization with a reason, which the customer sees.
- **015-AC-13** While paused, new mail is refused (API `403 sending_paused`, SMTP `451 4.7.1`, portal test sends too) and mail already queued is held: it is not delivered, not even a message a worker had taken but not yet handed over. Held mail goes out after the release, unless its retry window ended first. Receiving, reading and signing in are unaffected.
- **015-AC-14** Only the platform operator releases a pause, with a reason. It is recorded. The figures that caused it are not counted again.
- **015-AC-15** A pause and a release appear in the customer's and the operator's history; the customer sees a notice on every page of the portal while paused.
- **015-AC-16** One process writes one warning for each automatic pause, with the organization identifier and the counts, and counts it in `rystem.sending.automatic_pauses`: the delivery dispatcher of the API, which exports metrics. A mail delivery host takes only a pause nobody has told of for five minutes. Refusals are counted in `rystem.email.api.sending_refusals` and `rystem.smtp.sending_refusals` by reason. No signal holds an address or any content.

**Complaints**

- **015-AC-19** Sending is also paused automatically when, within the complaint window, there are at least the minimum number of spam complaints and their share of the recipients answered in that window reaches the threshold. A complaint (002-FR-052) counts once for each message and recipient, in the hour its recipient was answered, and only where an answer would count: not through a relay the organization runs, not to its own domains, and not an answer given before complaints were counted. One that arrives after the window does not count. The same switch turns both automatic pauses off.
- **015-AC-20** The operator sets the complaint window, minimum and share; out-of-range values are refused.
- **015-AC-21** The customer sees its complaints, the threshold and, when paused for them, why and what to do; the operator sees each organization's complaints and the threshold. English and Italian.

**Content filtering**

- **015-AC-22** Where a content filter is configured, it judges every message, with the sender's name, before it is accepted: public API (inline, and templates as rendered), both portal test sends and SMTP submission. Only its verdict "reject" refuses. A message is queued only under the name that was judged: when the sender is renamed in between, it is refused temporarily. A refused message is not stored, not counted against the limits and not billed. Without a configured filter nothing is judged. Inbound mail and IMAP are never judged.
- **015-AC-23** A refusal is answered `422 content_rejected` by the API, `554 5.7.1` by SMTP and with a clear message by the portal. No answer holds content or says which rule matched.
- **015-AC-24** A repeat of an accepted API request or template test is answered as before, without being judged again.
- **015-AC-25** When the filter cannot be reached, the message is accepted, counted for the organization and warned about. A message the filter was reached about and gave no verdict on (too slow, too busy, the connection dropped, an answer that is none) is refused temporarily: `503 content_check_unavailable` with `Retry-After`, or SMTP `451 4.7.1`. A setting refuses also while the filter cannot be reached. The platform waits 5 seconds for a verdict, 15 at most. A wrong setting stops the process at start.
- **015-AC-26** A message that is refused anyway is not judged: its sender, the organization's pause and sending limits are checked first, and SMTP submission also scans for viruses first. Acceptance checks them again.
- **015-AC-27** The filter is told the message and the organization identifier, nothing about the client or the envelope. It keeps no message; neither it nor the platform logs content, subjects or addresses. Checks of the submitting server or domain and external lists are off in the shipped settings.
- **015-AC-28** The operator sees, for each organization, how many messages were refused by content, and how many were accepted while the filter could not be reached, in the last 24 hours and 30 days, in English and Italian. The counts pause nobody.
- **015-AC-29** On AKS the filter is an optional component that holds no data, scales by itself, needs no internet and is reached only by the pods that accept mail. The operator can set the score, what happens when the filter cannot be reached, more rules of their own, or name an rspamd elsewhere, with a header it asks for kept in a Kubernetes Secret. The chart leaves it off; the installer runs it unless the settings say otherwise.
- **015-AC-30** A verdict is of the whole message. The shipped rspamd does not answer with part of its checks while the platform still waits, the platform reads the verdict of a reply of any size, and no link is left unread: a message with more than 100,000 different links is refused.
- **015-AC-31** A process has at most 8 checks in progress, 2 of them of one organization. The others wait within the same time and are refused temporarily when no place frees.
- **015-AC-32** A message with more than 500 MIME parts, more than 16 levels of multipart and attached messages, or more than 100,000 occurrences of links is refused as content without asking the filter. So is one the platform does not parse: more than 100 multipart containers, 20,000 header lines or 2 MiB of headers in all, or a header block of more than 1,000 lines or 256 KiB.

**Screens**

- **015-AC-17** The customer's page shows the allowance, what was used in the last hour and 24 hours, the failure figures and, when paused, why, since when and what to do, in English and Italian.
- **015-AC-18** The operator's page lists organizations with level, allowance, use, failure figures and pause, the paused ones first, and lets the operator set the defaults, set a customer's limits, pause and release.

## Proposed values for the owner

All are settings of the operator, validated by the database; recorded as 015-PD in [questioni-aperte](../questioni-aperte.md).

| ID | Setting | Proposed | Allowed |
|---|---|---|---|
| 015-PD-01 | New customer, recipients per hour / per 24 hours | 100 / 500 | 1–1,000,000 / hour to 10,000,000 |
| 015-PD-02 | Standard, recipients per hour / per 24 hours | 2,000 / 10,000 | as above |
| 015-PD-03 | Recipients per message | 20 (the platform's maximum) | 1–20 |
| 015-PD-04 | Automatic pause | on | on, off |
| 015-PD-05 | Window of the failure rate | 24 hours | 1–168 |
| 015-PD-06 | Minimum answered recipients | 100 | 20–1,000,000 |
| 015-PD-07 | Minimum permanent address failures | 20 | 5 to the minimum above |
| 015-PD-08 | Threshold share of failures | 10 % | 2–100 |
| 015-PD-09 | Window of the complaint rate | 168 hours | 1–168 |
| 015-PD-10 | Minimum spam complaints | 5 | 2–1,000,000 |
| 015-PD-11 | Threshold share of complaints, per 1,000 | 3 (0.3 %) | 1–100 |
| 015-PD-12 | Content score from which a message is refused | 15 | 1–1,000 |
| 015-PD-13 | When the content filter cannot be reached | accept | accept, refuse for now |

Raising a customer is a decision of the operator: nothing raises it by itself.

## Not covered, as follow-ups

- Complaints come only from the providers whose [feedback loop](../../docs/spam-complaints.md) the operator registered; Gmail sends none. The share is over all answered recipients, so it is lower than a single provider's figure.
- Loops that go by DKIM domain need each sending domain enrolled (OQ-035).
- The [content filter](../../docs/content-filtering.md) has no learned classifier and no external list: with the shipped settings only its test string and extreme cases are refused. Mail passes unjudged while it cannot be reached, unless the operator chose otherwise. Inbound mail is not judged.
- Failures are seen only where the platform gets them: direct delivery, a relay that refuses at once, aligned relays and the attested report channel. A relay that accepts everything and reports nothing leaves the rate at zero; only the allowance protects there.
- A sender can dilute the rate with mail to mailboxes it controls elsewhere; the allowance bounds how much.
- An organization that sends through its own relay is never paused automatically; the operator can pause it.
- A recipient can report its own address, and up to half of the others on the same message of an aligned relay, as not existing. It takes at least the minimum number of such reports; the operator releases the pause.
- The operator's page lists at most 500 organizations (paused first, then by use) and has no search.
- No sudden-increase rule: the allowance bounds volume, and without a history of the customer a rule would stop legitimate campaigns.
- No limit per service.
- No e-mail to anyone about a pause: no background job may write into a mailbox today. No webhook or event feed for organizations.
