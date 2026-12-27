# Sending from a mail program (SMTP submission)

The `submission` role of `MailHost` takes mail from signed-in users and queues it. Delivery hosts and the application send it, as they send other mail. Setup and accounts: [mail programs](mail-authentication.md). The relay library for applications that send through another server is a different thing: [email submission](email-submission.md).

Ports: 465 with implicit TLS, 587 with STARTTLS. Nothing is accepted without TLS and sign-in.

## Who may send what

The envelope sender and the single `From` address are the same address, and it is:

- a mailbox the user owns, or one where the user may **send as**;
- an enabled sender identity (**Senders**) on a verified domain with active DKIM.

Aliases cannot be used as sender yet. This is checked again just before the message leaves: what was withdrawn meanwhile is not sent.

## What happens to a message

`250` means it is stored encrypted and queued. It gets the DKIM signature, retries, suppression and bounce handling of all other mail, and appears in **Messages** as *Mail program*, without its subject.

`Bcc`, `Return-Path`, `Received`, `Authentication-Results`, `DKIM-Signature`, `ARC-*` and `Resent-*` headers are removed, and so are the headers that known relay providers read as instructions (`X-SMTPAPI`, `X-MC-*`, `X-SES-*`, `X-Mailgun-*`, `X-PM-*` and others): a provider that is not on the list still receives its own; `Date`, `Message-ID` and `MIME-Version` are added when missing. A `Message-ID` of the form the platform writes (32 hexadecimal digits before the `@`), or written with encoded words, is replaced, because [spam complaints](spam-complaints.md) are matched by it. No copy is put in Sent: the mail program does that. A client that sends again after losing the answer sends twice.

## Limits and answers

| Limit | Answer |
|---|---|
| 20 recipients, or the operator's lower [limit of one message](../specs/015-sending-limits/spec.md) | `452 4.5.3` |
| 10 MiB per message | `552 5.3.4` |
| 30 messages a minute and 1,000 recipients a day per user | `451 4.7.1` |
| The organization's send budget | `452 4.3.1` |
| The organization's hourly or daily [sending limit](../specs/015-sending-limits/spec.md) | `451 4.7.1` |
| Sending of the organization paused | `451 4.7.1` |
| Sender not allowed (envelope / `From`) | `553 5.7.1` / `550 5.7.1` |
| Suppressed recipient | `550 5.7.1` |
| The sender's [service](../specs/014-organization-services/spec.md) is archived | `550 5.7.1` |
| Sending held after bounces | `451 4.7.1` |
| No delivery method, or domain not ready | `451 4.3.5` |
| Virus check required and unavailable | `451 4.7.1` |
| Virus found | `554 5.7.1` |
| Judged spam or abuse by the [content filter](content-filtering.md) | `554 5.7.1` |
| Content check required and unavailable | `451 4.7.1` |

A revoked app password or a disabled user also ends sessions that are only idle, within 60 seconds. A large message gets more time to reach a relay, up to about four minutes; below about 64 KiB/s it can end as *uncertain* and is not sent again. A process that sends through a relay and is stopped during such a transfer may record it as uncertain too.

Internationalized addresses and headers (`SMTPUTF8`), delivery status notifications and `CHUNKING` are not supported.

Refusals by the sending limits or the pause are counted in `rystem.smtp.sending_refusals`, tagged only with `reason`; no exporter is built for the mail host yet. Automatic pauses are told by the delivery dispatcher of the API (`rystem.sending.automatic_pauses` and one warning with the organization identifier); a mail delivery host tells only a pause left for five minutes.

## When a queued message waits

| Shown reason | Meaning |
|---|---|
| `content_unavailable` | The host that sends cannot reach the content store: give it the same `ContentStorage__*` settings and volume. |
| `content_unreadable` | The stored message cannot be decrypted or is damaged: check the storage and the keys. It is not dropped. |
| `encoding_unsupported` | The receiving server takes no 8-bit text and the message was written with it. It fails. |

Stored messages are removed after use only where mail maintenance runs (`Mail__MaintenanceEnabled`).

## Settings

`MailHost__Role=submission`, `Submission__Enabled=true`, `MailPlatform__SubmissionHostName`, certificate usage `Submission`.

| Setting | Meaning | Default |
|---|---|---|
| `Submission__Port` / `ImplicitTlsPort` | STARTTLS / implicit TLS. | 5870 / 4650 |
| `Submission__HealthPort` | Private health port. | 8081 |
| `Submission__ListenAddress` | | all |
| `Submission__MaximumConnections` / `MaximumConnectionsPerSource` / `ConnectionsPerMinutePerSource` / `MaximumConnectionsPerPrincipal` | Both ports together. | 2000 / 50 / 300 / 30 |
| `Submission__LoginTimeoutSeconds` | | 60 |
| `Submission__AuthenticationFailureDelayMilliseconds` | | 1000 |
| `Submission__MaximumConcurrentMessages` | Messages checked and stored at once. | 8 |
| `Submission__MaximumUploadBytes` / `MaximumUploadBytesPerPrincipal` | Messages being received, counted as 10 MiB each; over it, `451 4.3.1`. | 384 MiB / 40 MiB |
| `Submission__RevalidateSeconds` | 1–30. | 30 |
| `Submission__DrainSeconds` / `BufferDirectory` | | 30 / temporary folder |
