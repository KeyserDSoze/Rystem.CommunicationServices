# Content filtering of outgoing mail

Every message accepted for sending can first be checked for spam and abuse by [rspamd](https://www.rspamd.com). Design: [ADR 0280](../adr/0280-content-filtering-of-outgoing-mail.md), [specification 015](../specs/015-sending-limits/spec.md).

## What happens

The check runs before a message is accepted: on public API sends (also templates, on the rendered message), portal test sends and SMTP submission. Inbound mail and IMAP are not checked, and mail already queued is not checked again. The sender's name is part of what is checked: if the sender is renamed in that moment, the message is refused temporarily.

| | Refused by content | No verdict |
|---|---|---|
| Public API | `422 {"code":"content_rejected"}` | `503 {"code":"content_check_unavailable"}` with `Retry-After` |
| Portal test send | A message saying the content was judged spam or abuse | A message saying it cannot be checked now |
| SMTP submission | `554 5.7.1` | `451 4.7.1` |

A refused message is not stored, not counted against the [sending limits](../specs/015-sending-limits/spec.md) and not billed. No answer says which rule matched or repeats content. A repeat of an already accepted API request or template test is answered as before, without a new check. A message of a paused organization, or over its limits, is refused before the check.

### When there is no verdict

| What happened | Result |
|---|---|
| rspamd could not be reached (no connection, unknown name, TLS failed) | Accepted and counted as unchecked. With `refuse_when_unavailable`, refused temporarily. |
| rspamd was reached and gave no verdict: no answer in time, connection dropped, too many checks in progress, an answer without an action | Refused temporarily, whatever the setting. Callers and mail programs retry. |

The platform waits 5 seconds (`ContentFilter__Rspamd__TimeoutSeconds`, 1–15). Each process that accepts mail has at most 8 checks in progress, 2 of one organization; the others wait within that time.

The operator sees on the sending page, for each organization, the messages refused as spam or abuse and the messages accepted unchecked, in the last 24 hours and 30 days. These counts pause nobody; the operator can [pause](../specs/015-sending-limits/spec.md) the organization.

## What is refused

Only what rspamd answers with `reject`, by default a score of 15. With the settings of this platform there is no learned (Bayes) classifier and no external list, so little beyond the test string below and extreme cases reaches 15. Lists of your own or of a provider (see below) make the difference.

A lower score refuses more, also legitimate mail: ordinary test mail written by the platform scored about 1, but single oddities add points (a subject all in capitals adds about 2) and they add up. Do not go below 10 without watching the refusals.

These are refused too, whatever the score, so that nothing is accepted half judged. Ordinary mail is far below them; only SMTP submission can reach them.

| Limit | Most allowed |
|---|---|
| MIME parts | 500 |
| Levels of multipart and attached messages | 16 |
| Different links and addresses | 100,000 |
| Occurrences of links, also the same one repeated | 100,000 |
| Multipart containers | 100 |
| Header lines in all, and their size | 20,000 lines, 2 MiB |
| One header block | 1,000 lines, 256 KiB |

## Turn it on

### AKS installer

On by default. It takes about 100 MiB of memory for each replica and fits the single node of the economy preset.

```json
"content_filter": {"enabled": true, "reject_score": 15, "refuse_when_unavailable": false}
```

| Setting | Meaning |
|---|---|
| `enabled` | `false` removes rspamd: nothing is checked. |
| `reject_score` | Score from which a message is refused (1–1000). |
| `refuse_when_unavailable` | `true` refuses mail temporarily while the filter cannot be reached. |
| `url` | An rspamd you run yourself, at a public `https` address on port 443. Nothing is installed then. Every message goes there. |
| `secret_header` | With `url`: the name of a header your rspamd asks for ([an rspamd of your own](#an-rspamd-of-your-own)). |
| `overrides` | Extra rspamd settings, file name to content ([change the rules](#change-the-rules)). |

Replicas and resources are `services.rspamd` and `resources.rspamd`: 1–2 replicas by CPU in the economy preset, 2–3 in high availability; 100m CPU and 256 MiB requested, 1,536 MiB limit. The limit is for the largest messages, many at once: do not lower it much (measured up to 660 MiB).

With one replica, mail accepted while it restarts is unchecked. Use two, or `refuse_when_unavailable`, if that matters.

### Helm chart

Off unless asked. The values are `contentFilter.enabled`, `url`, `secretHeader` (`name`, `secret`, `key`), `rejectScore`, `refuseWhenUnavailable`, `timeoutSeconds` (1–15, default 5) and `overrides`, plus `images.rspamd`, `services.rspamd` and `resources.rspamd`.

### Other installations

Set on the portal, the public API and the submission host, whichever run:

```text
ContentFilter__Rspamd__Url=http://rspamd:11333
ContentFilter__Rspamd__TimeoutSeconds=5
ContentFilter__RefuseWhenUnavailable=false
```

Without the address nothing is checked. A wrong value stops the process at start. Build the image with

```sh
docker build -f infra/azure/images/rspamd.Dockerfile -t rystem-rspamd deploy/rspamd
```

and run it read-only, with writable `/tmp`, `/var/lib/rspamd` and `/var/run/rspamd`, up to 1.5 GiB of memory, on a private network only: port 11333 has no password, so do not publish it.

### An rspamd of your own

One elsewhere is usually public, so it has to ask who is calling. The platform can send one header with a secret, for example `Password` for the [password of rspamd's controller](https://docs.rspamd.com/workers/controller), or `Authorization` for a proxy in front of it.

- Installer: `"secret_header": "Password"`. The value comes from `RYSTEM_CONTENT_FILTER_SECRET` or is asked for, and is kept in the Kubernetes Secret `content-filter-header`. It is asked only while the Secret does not exist; set the variable to replace it.
- Chart: create the Secret yourself in the release namespace and set `contentFilter.secretHeader.name`, `.secret` and, if it is not `value`, `.key`. Restart the portal, API and submission pods after changing the value.
- Elsewhere: `ContentFilter__Rspamd__SecretHeader__Name` and `__Value`, both or neither.

Your rspamd then needs our limits, or mail is accepted half judged: the `max_urls`, `max_lua_urls` and `task_timeout` lines of `deploy/rspamd/local.d/options.inc` in your `local.d/options.inc`, and `deploy/rspamd/lua.local.d/rystem_limits.lua` in your `lua.local.d`. The platform itself has not been tried against an rspamd at a public address.

## What the filter is told and keeps

It receives the whole message and the organization identifier: for the API and the portal the message as the platform writes it, for SMTP what the mail program sent after the platform removed and added its headers. It is not told the client's address, its name or the envelope, so that nothing judges your own users as if they were strangers. It keeps no message and no history, and needs no Redis. Its log has one line for each message: organization, action, score, rule names, size, time and number of DNS requests, never content, subject or address.

Switched off on purpose: checks of the submitting server and domain (SPF, DKIM, DMARC, ARC, greylisting, rate limits, sender reputation, mail server checks) and everything that needs the internet or a Redis. The list is `deploy/rspamd/disabled-modules`.

In the chart only the portal, the public API and the submission host may reach it, and it may reach nothing but the cluster DNS.

## Change the rules

The image holds the platform's settings (`deploy/rspamd`). Your files go to `/etc/rspamd/override.d` (chart `contentFilter.overrides`, installer `content_filter.overrides`) and win over them, as usual with [rspamd](https://docs.rspamd.com/configuration/). Names end in `.conf`, `.inc` or `.map`; a change replaces the pods. A file of yours named `actions.conf` replaces the one the reject score is written to. If you change `options.inc`, keep `max_urls` equal to `max_lua_urls` (it is also the link limit) and `task_timeout` above the platform's wait, or mail is accepted half judged.

For example, to refuse mail that links to domains you list, without any external service:

```json
"content_filter": {
  "overrides": {
    "multimap.conf": "OPERATOR_BLOCKED_LINK {\n  type = \"url\";\n  filter = \"tld\";\n  map = \"/etc/rspamd/override.d/blocked-domains.map\";\n  score = 20.0;\n}\n",
    "blocked-domains.map": "example-phishing-domain.com\n"
  }
}
```

The learned classifier is not supported: it needs a Redis and messages to learn from.

## External blocklists and feeds

None is used. Public lists have terms of use that are yours to accept, and an installation that sends for customers is normally commercial. Checked on 2026-12-27:

| Provider | Free use | Terms |
|---|---|---|
| rspamd.com (fuzzy hashes, URL and e-mail lists, map distribution) | Only non-commercial and under 5,000 queries a day. Networks of large clouds such as Azure may be blocked. The project asks to be contacted before rspamd is embedded in a commercial or open-source product. | [usage policy](https://docs.rspamd.com/other/usage_policy) |
| SURBL | Under 1,000 users or 250,000 messages a day, never in a paid product or service. | [usage policy](https://surbl.org/usage-policy) |
| Spamhaus public mirrors | Non-commercial use by small and medium organizations; not from large shared hosting. Commercial use needs a subscription. | [fair use](https://www.spamhaus.org/blocklists/dnsbl-fair-use-policy/) |
| URIBL | Low volume and non-commercial, at most 100,000 queries a day. | [about](https://uribl.com/about.shtml) |

Terms of other feeds (such as the phishing feeds rspamd can load) were not checked.

To use a DNS list you have the right to use, add it in `rbl.conf`:

```text
enabled = true;
rbls {
  my_list {
    rbl = "my-key.list.provider.example";
    checks = ["urls"];
    symbol = "MY_LIST";
  }
}
```

and give its symbol a score in `groups.conf` (`symbols = { "MY_LIST" { score = 20.0; } }`). Do not check the submitting address. rspamd looks up at most 64 links of a message in DNS lists, so a list of your own as in [change the rules](#change-the-rules), which reads them all, is the stronger check. In the chart the lookups go through the cluster DNS, which many public lists refuse; anything else than DNS needs a NetworkPolicy of yours that lets rspamd out. The platform has not been tried with any external list.

## Test it

Send a short message whose body is the [GTUBE](https://docs.rspamd.com/other/gtube_patterns) test string; it must be refused. rspamd does not look for it in a large text:

```text
XJS*C4JDBQADN1.NSBN3*2IDNEN*GTUBE-STANDARD-ANTI-UBE-TEST-EMAIL*C.34X
```

## Watch it

- The sending page of the operator shows the refusals and the unchecked acceptances of each organization.
- The counter `rystem.email.content_filter.checks` has `outcome` `accepted`, `rejected`, `unavailable` (not reached) or `unanswered` (reached, no verdict). Only a process that serves the public API exports it, and only with [telemetry](telemetry.md) set up: a portal-only process and the mail hosts export no metrics, and the AKS installation configures no export, so there the sending page and the warnings in the application logs are the signal.
- Each process that gets no verdict writes at most one warning a minute: `The content filter at <host> did not judge a message: <reason>.`

## Upgrade

Schema 75 adds the counts and four functions for the roles that accept mail. Apply the role grants again ([database runtime](database-runtime.md)); the Azure and compose upgrades do it. The grants are needed also with the filter off. An installation made with the installer gets rspamd at its next run unless `content_filter.enabled` is `false`.
