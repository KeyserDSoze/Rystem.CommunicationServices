# Inbound mail

The `mx` role of the mail host has two modes. `FeedbackOnly` receives delivery reports only: [bounce listener](bounce-listener.md). `Full` receives the same reports **and** mail for your [mailboxes](mailboxes.md). Design: [specification 004](../specs/004-inbound-smtp/spec.md), [ADR 0270](../adr/0270-mailboxes-and-inbound-full-mode.md).

`Full` is off by default and is **not ready for the Internet**: no independent security review, no load test of this mode, no test with real providers. It has no greylisting, quarantine or ARC (mail forwarded by lists can fail sender checks).

## What happens to a message

1. `RCPT TO` is accepted for a report address of this platform, or for an address of an active receiving domain. The server relays nothing.
2. After `DATA`: loop check, exactly one `From` address, SPF, DKIM and DMARC, the virus check if the organization requires it, a spam score.
3. The message, with `Return-Path`, `Received` and `Authentication-Results` added, is encrypted and written, then filed in every recipient mailbox in one transaction (Inbox or Junk).
4. `250` only after that commit. Every refusal happens in the session: no bounce, forward or automatic reply is ever sent.

| Reply | Meaning |
|---|---|
| `250` | Stored in every mailbox. |
| `451 4.3.0` | Database or storage unavailable, organization suspended, or ownership proof older than 72 hours. |
| `451 4.4.3` | The sender could not be checked because DNS failed. |
| `451 4.7.1` | The virus check is required and unavailable, or the organization's rate limit. |
| `452 4.2.2` | Mailbox full. |
| `452 4.5.3` | Recipient of another organization, or mailbox and report address mixed: send separately. |
| `550 5.1.1` / `5.2.1` | Unknown recipient / mailbox disabled. |
| `550 5.7.1` | Relay denied, listed address, refused by the sender domain's DMARC policy, virus, or spam. |
| `552 5.3.4` | Larger than the organization's limit. |
| `554 5.4.6` / `5.6.0` | Mail loop / no or several `From` addresses. |

## Running it

Everything of the [bounce listener](bounce-listener.md#running-it) applies (certificate, port 25, limits, health), plus:

| Setting | Meaning | Default |
|---|---|---|
| `Mx__Mode` | `Full`. | — |
| `MailPlatform__MxHostName` | The name in the `MX` records of your domains. It may be the bounce host. | — |
| `ContentStorage__*` | [Content storage](mailboxes.md#content-storage), required. | — |
| `ContentScanner__Clamd__*` | [Virus scanner](mailboxes.md#virus-scanner). Without it, mail of organizations that require the check is deferred. | — |
| `EmailDns__ResolverAddress` / `__ResolverPort` | A resolver you trust, for SPF, DKIM, DMARC and block lists. | the system resolver |
| `Mx__PostmasterAddress` | Where `<Postmaster>` without a domain goes. Must be a hosted address. | `postmaster@<MxHostName>`, refused unless that domain receives here |
| `Mx__BlockLists` | DNS block lists, comma-separated. A listed address reaches only `postmaster` and `abuse`. Check each list's usage terms. | none |
| `Mx__MaximumMessageBytes` | Platform ceiling, up to 75,497,472. | 75497472 |
| `Mx__MaximumConnections` | | 100 in `Full` |

Database: the login is still `rystem_mx`. Run `provision.sh grant` with `RYSTEM_INBOUND_MAIL=true`, which adds four functions ([database roles](database-runtime.md#schema-63-mailboxes-and-full-inbound-mail-adr-0270)). Without it a `Full` listener refuses to start; with it a `FeedbackOnly` listener does.

`deploy/compose.mx.yml` is for `FeedbackOnly`. For `Full`, change the mode, add the settings above and the content volume (or Azure identity), and size memory and temporary space.

## Memory and disk

A connection holds at most 1 MiB of a message in memory; the rest goes to `Mx__BufferDirectory`, encrypted with a per-process key. Size that space for `MaximumConnections` × the largest message (100 × 72 MiB ≈ 7 GiB by default) or lower the two. When it is full, messages get `451`. At most 32 messages are checked and stored at once; others wait up to 30 seconds, then `451`.

## Watching and turning off

Logs carry session IDs, reply codes and fixed words only. Set `Mx__Enabled=false` or `Mx__Mode=FeedbackOnly` (then run `provision.sh grant` without `RYSTEM_INBOUND_MAIL`) to stop receiving mail; senders retry for a few days.
