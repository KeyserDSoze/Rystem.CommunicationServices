# ADR 0279 — Spam complaints from provider feedback loops

Status: accepted. Features [002](../specs/002-tenant-delivery/spec.md) (002-FR-033, 002-FR-052), [004](../specs/004-inbound-smtp/spec.md) and [015](../specs/015-sending-limits/spec.md). Operator guide: [spam complaints](../docs/spam-complaints.md).

## Context

A recipient who marks a message as spam harms the reputation all customers send with. Some mailbox providers send the sender a report for it, in the Abuse Reporting Format (ARF, RFC 5965). Nothing read those reports, so such mail paused nobody.

A report is an e-mail anybody can write. Everything a report needs to name a message (its `Message-ID`, its return path) is visible to whoever received the message.

## Decision

**Same listener, one new address.** Reports arrive at `fbl@<bounce host>`, in both listener modes; a report sent to a valid return-path address is read too. `FeedbackOnly` accepts nothing else new. What a report does never depends on the address it is delivered to: whoever delivers it chooses that, and one report could otherwise be applied to one message after another.

**Only a listed signer is believed.** A report changes something only with a valid DKIM signature whose `d=` is on the operator's list. The list is a platform setting next to the bounce host (**Platform delivery**), empty by default, at most 20 entries. An entry is `domain` or `domain from@address`: `d=` must match exactly, and the second form also requires that `From`. It is for a provider that signs with the domain its own users send from, who could otherwise write reports. The check also requires: one `From`, one `To` with one address and one `Content-Type`, all signed; no `l=`; no `rsa-sha1`; not past `x=`; only the first five signatures are looked at. A report without a trusted signature suppresses, records and counts nothing: it raises a counter and one log line that names the claimed signing domains, so that the operator can see whom to list. Without a key from the DNS, or without a resolver while a listed provider's signature could count, the listener answers `451` and the sender retries.

**Written to the platform.** The signed `To` must be `fbl@<bounce host>` or one of the report addresses the operator lists next to the providers (at most 20, empty by default). A valid signature only says that the provider wrote the report: anybody with a loop at that provider can have one written about mail of their own that carries another's `Message-ID`, and send it on. The report addresses are for an operator who enrolls with a mailbox of its own, which redirects to `fbl@`.

**Bounded input.** A report is at most 10 MiB, only its first 128 KiB are read for its content, MIME nesting is bounded and at most eight reports are parsed at once. Of a report only the trusted signing domain is stored, and only signing domain names are logged.

**Only mail the platform sent.** Only `Feedback-Type` `abuse` and `fraud` count. The message is identified by signed content: the return-path token (`Original-Mail-From` or `Return-Path`), or the `Message-ID` the platform writes (32 hexadecimal digits, `@`, the sender domain). SMTP submission replaces a client's `Message-ID` of that form, or with encoded words, since an organization could otherwise send its own mail under identifiers it received from another. The `From` of the reported message may be hidden; when shown it must be one address of that domain, and a report with an ambiguous author is refused. Messages are matched for 30 days, while their content is retained. When `Original-Rcpt-To` names a recipient of the message, the complaint is about that one if the message was handed over to it, and otherwise about nobody (asked again while a delivery is running). When it names no recipient of the message (hidden, or a forwarded address), it is about the only one the message, or the delivery of the token, was handed over to; with several, nobody in particular: the complaint counts for the organization and suppresses no address.

**Effect, once for each message and recipient:**

- the address is suppressed for that organization with reason *complaint*, which the organization cannot release (it is kept aside when the list is full, like an unknown mailbox);
- an `email.complained` event with reason `complaint`;
- one complaint counted toward the automatic pause.

**Its own threshold.** Complaints are a few per thousand and arrive days late, so they have their own window (168 hours), minimum (5) and share (3 per 1,000 of the answered recipients of that window), set by the operator. Only mail answered since complaints are counted (`complaints_since`, set by schema 74) counts: after an upgrade from schema 72 or earlier, older answers were never counted and a complaint would be compared with nobody. The pause is the one of [ADR 0278](0278-sending-limits-and-abuse-pause.md): same switch, same held queue, same release. As there, nothing counts through a relay the organization runs or for mail to its own domains; the address is suppressed all the same.

**Least privilege.** The listener's role gets two more functions: read the bounce host and the list, and record one complaint. It still reads no table. The database decides what a complaint may change.

## Rejected

- Suppressing on an unverified report, or keeping it for review: anybody could silence an address or pause a customer.
- Believing the signature alone, or taking the return-path token from the address a report is delivered to: see above.
- Trusting the sending address or SPF of the report: providers do not publish where reports come from.
- A list in the deployment configuration: providers are added while the platform runs.
- Finding the message by recipient address alone: a report must be about one message the platform sent.
- One threshold for failures and complaints: 10 % is right for dead addresses and useless for complaints.

## Consequences

- Nothing happens until the operator registers [feedback loops](../docs/spam-complaints.md) and lists their signers.
- Not every provider sends reports: Gmail does not. The share is computed over all answered recipients, so mail to providers without a loop lowers it.
- A complaint that arrives after the complaint window suppresses the address but no longer counts toward a pause; after 30 days it does nothing.
- A provider that writes its report to the return path of each message has no effect: its `To` is neither `fbl@` nor a listed address.
- The signature and the `To` show that a listed provider wrote to the platform, not that the reported message is the platform's: its DKIM signature on the quoted header is not checked, because providers remove or change headers. Two things remain open. A provider that lets the owner of a loop name an unconfirmed destination would let them aim it at `fbl@`. Whoever controls a sending domain enrolled by DKIM domain can have reports written about mail it did not send through the platform; the `From` and recipient rules limit what those can change.
- A report that hides the recipient, about a message with several recipients, counts and suppresses nobody.
- The status endpoint keeps the delivery state of a complained recipient; the complaint is in the events. The `complained` state reserved by specification 003 is not returned.
- Mail submitted over SMTP keeps the `Message-ID` of the sending program, so only a report that quotes the return path is matched to it.
- Listing a signer without `from@address` when its users send with that domain lets those users report mail they received: they can suppress their own address and count complaints against the sender.
- The listener needs a DNS resolver (`EmailDns__ResolverAddress`); without one it believes no report and asks for signed ones again.
- Upgrading (schema 74) needs the role scripts again: two new functions are granted, and the suppression list and pause announcement functions are recreated.
