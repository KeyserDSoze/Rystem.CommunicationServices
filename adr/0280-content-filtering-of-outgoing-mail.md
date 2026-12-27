# ADR 0280 — Content filtering of outgoing mail

Status: accepted. Feature [015](../specs/015-sending-limits/spec.md). Operator guide: [content filtering](../docs/content-filtering.md).

## Context

Nothing read the content of outgoing mail except the virus scan of submitted messages. Spam or phishing of one customer harms the reputation all customers send with before the [limits and the pause](0278-sending-limits-and-abuse-pause.md) or [complaints](0279-spam-complaints.md) react.

## Decision

**A port in Business, rspamd behind it.** `IContentFilter` judges a complete MIME message and answers accept, reject or unavailable. The first adapter asks [rspamd](https://www.rspamd.com) over HTTP (`POST /checkv2`). Without a configured address there is no filter.

**Before acceptance, in the services that queue mail.** Public API sends (inline, and templates on the rendered message), both portal test sends and SMTP submission. A later path that queues mail has to call the same check. Inbound mail, IMAP and queued mail are not judged. The API and portal write the message with the composer the dispatcher uses; submission judges what the mail program sent.

**Outside the database transaction.** The limits stay the transaction's job ([ADR 0278](0278-sending-limits-and-abuse-pause.md)); the filter is asked before it, so no lock waits for another service. Consequences:

- a repeat of an accepted request has to be recognized first, without storing anything: two new functions (`rystem_api_key_outbox_replay`, `rystem_admin_outbox_test_replay`);
- SMTP asks whether the message fits the limits and scans for viruses first, so those refusals cost no check; an API message over the limit is judged and then refused.

**Only `reject` refuses.** Other actions of rspamd are ignored, and the image switches them off so that a lower reject score stays usable. A refused message is not stored, counted or billed; the answer names neither rule nor content (`422 content_rejected`, `554 5.7.1`).

**Fail open by default.** A filter that does not answer within the timeout (5 seconds) must not stop all mail of all customers: the message is accepted, counted as `unavailable` and warned about. `ContentFilter:RefuseWhenUnavailable` refuses temporarily instead (`503`, `451 4.7.1`).

**The count, not the message.** Refusals are counted per organization and hour (schema 75, kept 31 days) and shown to the operator for 24 hours and 30 days. They pause nobody: the share of wrong verdicts is not known, and the operator can pause.

**Judging content only.** rspamd is told the message and the organization, nothing about the connection or the envelope. Checks of the submitting server or domain (SPF, DKIM, DMARC, ARC, reputation, address blocklists, greylisting, rate limits) would judge our own users and are off, as is everything that needs the internet or a Redis. No external blocklist or feed is used: their [terms](../docs/content-filtering.md#external-blocklists-and-feeds) do not allow free commercial use. No controller or milter worker; no history; logs without content, subjects or addresses.

**Settings in the image, the operator's on top.** As for the virus scanner, our settings are part of an image built from the upstream one (pinned by digest): `deploy/rspamd`. The operator's files are mounted as `override.d`, which rspamd reads after ours, so nobody has to copy our files to change one setting.

**Deployment.** A stateless Deployment with its own autoscaling, no volume and no Azure identity; only the pods that accept mail reach it, and it reaches only the cluster DNS. An rspamd run elsewhere (public HTTPS, port 443) can be named instead. The chart is off by default like its other optional parts. **The installer switches it on by default**: it took 85–101 MiB of memory in tests and requests 100m CPU and 128 MiB, which fits the single node of the economy preset beside everything else.

## Rejected

- Judging in the database or by the dispatcher after acceptance: the sender would learn nothing, and a refused message would have been counted and billed.
- A filter written in the platform, or SpamAssassin: rspamd is maintained, answers over HTTP and needs little memory.
- Refusing on `add header` or `greylist`: they are verdicts about delivery into a mailbox.
- Our settings as a ConfigMap over the upstream image: the same files would have to be kept for the chart, compose and hand-run installations.
- Fail closed by default: one failing pod would stop transactional mail.

## Consequences

- With the settings shipped, only the GTUBE test string and extreme cases reach a score of 15. The filter is a place for the operator's lists, score and rules; it is not by itself protection against a careful spammer.
- Mail the filter cannot judge in time passes, unless the operator chose otherwise.
- Acceptance takes one more request; the message is written twice (for the check and later for delivery).
- The check and the storing are not atomic: of two concurrent requests with one idempotency key both may be judged, and one is stored.
- Upgrading (schema 75) needs the role scripts again, with or without a filter: roles that accept mail get new functions.
- The rspamd project asks to be contacted before rspamd is embedded in a product ([open question](../specs/questioni-aperte.md)).
