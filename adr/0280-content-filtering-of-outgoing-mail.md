# ADR 0280 — Content filtering of outgoing mail

Status: accepted. Feature [015](../specs/015-sending-limits/spec.md). Operator guide: [content filtering](../docs/content-filtering.md).

## Context

Nothing read the content of outgoing mail except the virus scan of submitted messages. Spam or phishing of one customer harms the reputation all customers send with before the [limits and the pause](0278-sending-limits-and-abuse-pause.md) or [complaints](0279-spam-complaints.md) react.

## Decision

**A port in Business, rspamd behind it.** `IContentFilter` judges a complete MIME message and answers accept, reject, unavailable or unanswered. The first adapter asks [rspamd](https://www.rspamd.com) over HTTP (`POST /checkv2`). Without a configured address there is no filter.

**Before acceptance, in the services that queue mail.** Public API sends (inline, and templates on the rendered message), both portal test sends and SMTP submission. A later path that queues mail has to call the same check. Inbound mail, IMAP and queued mail are not judged. The API and portal write the message with the composer the dispatcher uses; submission judges what the mail program sent.

**The sender's name is judged, and only that name is sent.** The name is read just before the check and written into the judged message. The acceptance tells its transaction which name that was, and a trigger on the outbox refuses to queue another: a rename in between answers `503`, and the retry is judged under the new name.

**Outside the database transaction.** The limits stay the transaction's job ([ADR 0278](0278-sending-limits-and-abuse-pause.md)); the filter is asked before it, so no lock waits for another service. Consequences:

- a repeat of an accepted request has to be recognized first, without storing anything: two functions (`rystem_api_key_outbox_replay`, `rystem_admin_outbox_test_replay`);
- a message that is refused anyway must not load the filter: two more functions (`rystem_api_key_content_precheck`, `rystem_admin_content_precheck`) return the sender's name and whether the organization may send now. SMTP asks whether the message fits and scans for viruses first. Acceptance checks again, under its lock.

**Only `reject` refuses.** Other actions of rspamd are ignored, and the image switches them off so that a lower reject score stays usable. A refused message is not stored, counted or billed; the answer names neither rule nor content (`422 content_rejected`, `554 5.7.1`).

**Fail open only when the filter cannot be reached.** No connection, no name or no TLS means rspamd never had the message: it is accepted, counted for the organization and warned about. `ContentFilter:RefuseWhenUnavailable` refuses it temporarily instead. Once rspamd could be reached, a message without a verdict is refused temporarily (`503`, `451 4.7.1`) whatever the setting: no answer within the timeout (5 seconds, 15 at most), a dropped connection, no free place or a reply without an action. Otherwise a message made to be slow or large would choose not to be judged, and so would everybody's mail while it overloads the filter.

**Bounded work.** A process has at most 8 checks in progress and 2 of one organization; the rest wait within the same timeout. So one organization's burst waits behind itself. The bound is per process, not for the installation.

**Nothing is judged in part.** rspamd leaves unread what is nested deeper than 32 levels, comes after thousands of parts or after its link limit (10,240, of which the lists see 1,024), and at its `task_timeout` of 8 seconds answers "no action" with what it has. So:

- the platform refuses, without asking, more than 500 parts, more than 16 levels, or more than 100,000 occurrences of links, after the bounded scan inbound mail already passes before a parser (`MimeBounds`). Occurrences are counted because memory follows them, also for one link repeated;
- different links are counted by rspamd, which alone knows what it reads as one (relative addresses, IP numbers, encoded names, links in attachments it takes for HTML): the image sets `max_urls` and `max_lua_urls` to 100,001 and its own rule (`lua.local.d/rystem_limits.lua`) rejects a message that reaches it;
- `task_timeout` is 20 seconds, longer than the platform waits;
- the platform reads the reply up to its action and leaves the rest, which can be large.

**The count, not the message.** Refusals and unchecked acceptances are counted per organization and hour (schema 75, kept 31 days) and shown to the operator for 24 hours and 30 days. They pause nobody: the share of wrong verdicts is not known, and the operator can pause.

**Judging content only.** rspamd is told the message and the organization, nothing about the connection or the envelope. Checks of the submitting server or domain (SPF, DKIM, DMARC, ARC, reputation, address blocklists, greylisting, rate limits) would judge our own users and are off, as is everything that needs the internet or a Redis. No external blocklist or feed is used: their [terms](../docs/content-filtering.md#external-blocklists-and-feeds) do not allow free commercial use. No controller or milter worker; no history; logs without content, subjects or addresses.

**Settings in the image, the operator's on top.** As for the virus scanner, our settings are part of an image built from the upstream one (pinned by digest): `deploy/rspamd`. The operator's files are mounted as `override.d`, which rspamd reads after ours, so nobody has to copy our files to change one setting.

**Deployment.** A stateless Deployment with its own autoscaling, no volume and no Azure identity; only the pods that accept mail reach it, and it reaches only the cluster DNS. An rspamd run elsewhere (public HTTPS, port 443) can be named instead, with one header of its own (such as a password) whose value comes from a Kubernetes Secret; the limits of the image are then that rspamd's to set. The chart is off by default like its other optional parts. **The installer switches it on by default.** It takes about 100 MiB for ordinary mail; it requests 100m CPU and 256 MiB and may use up to 1,536 MiB, because the largest messages accepted, many at once, were measured at up to 660 MiB.

## Rejected

- Judging in the database or by the dispatcher after acceptance: the sender would learn nothing, and a refused message would have been counted and billed.
- A filter written in the platform, or SpamAssassin: rspamd is maintained, answers over HTTP and needs little memory.
- Refusing on `add header` or `greylist`: they are verdicts about delivery into a mailbox.
- Our settings as a ConfigMap over the upstream image: the same files would have to be kept for the chart, compose and hand-run installations.
- Fail closed by default: one failing pod would stop transactional mail.
- Fail open on every missing answer: tried first. A 10 MiB message, four at once, had rspamd killed and everyone's mail accepted unjudged.
- Counting different links in the platform: it cannot read them as rspamd does.
- Letting rspamd read any number of links: 960,000 different ones, two at once, took 1.4 GB.
- rspamd's `max_tasks`: it drops further connections instead of queuing them.

## Consequences

- With the settings shipped, only the GTUBE test string and extreme cases reach a score of 15. The filter is a place for the operator's lists, score and rules; it is not by itself protection against a careful spammer.
- While the filter cannot be reached mail passes unjudged, unless the operator chose otherwise. A restart of the only replica is such a time.
- While it is overloaded mail is refused temporarily: API callers and mail programs retry. Messages near the largest size, many at once, take several seconds each.
- The platform's count of occurrences can be got around by writing a link as only rspamd reads it. What was tried stayed within the memory limit (750 MiB at 8 checks at once). Were rspamd still to run out, it restarts, the messages it held are refused temporarily, and mail accepted meanwhile is counted as unchecked.
- Acceptance takes one more request and one more query; the message is written twice (for the check and later for delivery).
- The check and the storing are not atomic: of two concurrent requests with one idempotency key both may be judged, and one is stored.
- Upgrading (schema 75) needs the role scripts again, with or without a filter: roles that accept mail get new functions.
- The rspamd project asks to be contacted before rspamd is embedded in a product ([open question](../specs/questioni-aperte.md)).
