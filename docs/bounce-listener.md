# The bounce listener

A receiving server can accept a message and return it later. The bounce listener receives those delivery reports for [direct delivery](direct-mx-operations.md), marks the recipient and, when the mailbox does not exist, adds the address to the suppression list. It also receives the [spam complaints](spam-complaints.md) of mailbox providers. Design: [specification 004](../specs/004-inbound-smtp/spec.md) (`FeedbackOnly` mode), [ADR 0269](../adr/0269-bounce-listener.md), [ADR 0279](../adr/0279-spam-complaints.md).

In this mode it is not a mail server for people: it has no mailboxes, delivers nothing, relays nothing and keeps no message. It accepts only return-path addresses of this platform and `fbl@<bounce host>`. `Full` mode adds [mailbox delivery](inbound-smtp.md).

No step here has been run against a real provider, and the parser and session code have had no independent security review.

## What happens to a report

1. The recipient's server looks up the MX of `bounce.<sender domain>`, which points at your bounce host, and connects on port 25.
2. The listener accepts `b+<32 characters>@<label>.<domain>` when `<domain>` is the bounce host or a verified sender domain, and `fbl@<bounce host>`, where [spam complaints](spam-complaints.md) arrive. Everything else is refused with `550 5.1.1`, `postmaster` and `abuse` included (a deliberate departure from RFC 5321: there is no mailbox).
3. The first 128 KiB of the report are read for its delivery status (RFC 3464), which comes before the returned message. Only the token in the address decides which message and recipient it concerns: a report can change nothing else, and a guessed or old token changes nothing. Only messages delivered directly are concerned, for 30 days after they finished; relays report through their own private channel.
4. `250` is answered only after the result is committed.

| Report | Effect |
|---|---|
| `failed`, `5.1.1` | Recipient *returned as undeliverable*, address suppressed (no manual release). |
| `failed`, any other status | Recipient *returned as undeliverable*. Not suppressed. |
| `delayed` | Recipient *delivery delayed*. A later failure replaces it, never the reverse. |
| [Spam complaint](spam-complaints.md) signed by a listed provider | Address suppressed, complaint recorded. |
| `delivered`, `relayed`, automatic replies, anything else | Accepted and ignored. |

A report that names a forwarded address marks the one recipient the token stands for, but never suppresses it: the missing mailbox is behind the address, not necessarily the address itself.

## What you need

- A server with a fixed public address and **inbound port 25** open. It may be the delivery server.
- A name for it (the **bounce host**), with an A or AAAA record. Use the same name as `Bounce host name` in **Platform delivery**, as `MailPlatform__MxHostName` and in the certificate.
- A certificate for that name ([certificate files](tls-certificates.md)). In production the listener does not start without one.
- Private, encrypted connectivity to PostgreSQL.
- For [spam complaints](spam-complaints.md), a DNS resolver you trust, set in `EmailDns__ResolverAddress`.

Sender domains need no extra step: the records the portal already asks for include the MX of `bounce.<domain>`.

## Running it

It is the `MailHost` image (`--target mailhost` of `deploy/Dockerfile`) with `MailHost__Role=mx`. `deploy/database/provision.sh` creates its login `rystem_mx` and needs `RYSTEM_MX_PASSWORD`. The role may run four functions and read no table; a role that can do more stops the process.

`deploy/compose.mx.yml` publishes port 25 on the container's 2525. Paths file:

```text
RYSTEM_MAILHOST_IMAGE=<reviewed image>
RYSTEM_MX_ENV=<private environment file>
RYSTEM_MX_CERTIFICATES=<folder with fullchain.pem and privkey.pem, owned by UID 1654>
RYSTEM_MX_HOSTNAME=mx.example.net
```

Private environment file (mode 0600):

```text
ConnectionStrings__PostgresMx=Host=...;Database=...;Search Path=rystem;Username=rystem_mx;Password=...;SSL Mode=VerifyFull
```

```sh
docker compose --env-file <paths file> -f deploy/compose.mx.yml up -d mx
```

| Setting | Meaning | Default |
|---|---|---|
| `Mx__Enabled` | Off: no mail port is opened. | `false` |
| `Mx__Mode` | Required when enabled. `FeedbackOnly`, or `Full` to also receive [mail for mailboxes](inbound-smtp.md). | — |
| `MailPlatform__MxHostName` | The name the listener announces and its certificate carries. | — |
| `Mx__Port` / `Mx__ListenAddress` | Where mail is accepted, inside the container. | `2525`, all addresses |
| `Mx__HealthPort` | Private health port. Never publish it. | `8081` |
| `Mx__BufferDirectory` | Where reports larger than 128 KiB are held while they are handled. | the temporary folder |
| `Mx__MaximumConnections` | Connections of the node. | 500 |
| `Mx__MaximumConnectionsPerSource` / `Mx__ConnectionsPerMinutePerSource` | Per IPv4 address or IPv6 /64. | 10 / 60 |
| `Mx__DrainSeconds` | Time a session in progress gets on shutdown. | 120 |
| `EmailDns__ResolverAddress` / `__ResolverPort` | Resolver for the signature keys of complaint reports. | none: signed reports are answered `451` / 53 |
| `MailHost__ProxyProtocol__Mode` | `Off` or `Required`. Behind a load balancer that sends PROXY protocol v2. | `Off` |
| `MailHost__ProxyProtocol__TrustedPeers` | Addresses or networks the header is honoured from; anyone else is dropped. | — |

Health: `GET /health/live` (the process) and `/health/ready` (listening, certificate loaded, database answers) on the health port. `dotnet MailHost.dll --health-probe` checks readiness for a container health check. A disabled listener is alive and not ready.

The client address decides the per-source limits. Publishing the port through Docker keeps it for IPv4; if a proxy or Docker's userland proxy hides it, every sender shares one limit.

## Limits and replies

| Limit | Value |
|---|---|
| Message | 10 MiB, one recipient |
| Command line / text line / header section | 1,024 octets / 998 octets plus CRLF / 256 KiB and 500 fields |
| Wait for a command / for more data / for one whole message | 300 s / 60 s / 5 minutes |
| Session | 10 minutes, 100 messages, 10 protocol errors, 20 greetings, `NOOP`, `RSET`, `VRFY` or `HELP` without a message |
| Unknown recipients | replies slow after 5, closed at 10 |

| Reply | Meaning |
|---|---|
| `250` | Recorded or deliberately ignored. |
| `451` | Temporary: the database or buffer failed, or the report arrived before its own delivery was recorded. The sender retries. |
| `421` | Too many connections or errors, a timeout or shutdown. |
| `452 4.5.3` | A second recipient: send it separately. |
| `500`, `554` | Bare CR or LF, NUL, or bytes sent too early. The connection is closed. Under TLS, early data that arrives apart from its command may go unnoticed; where a message ends never depends on it. |
| `550 5.1.1` | Not a report address of this platform. |
| `552` | Too large. |

`STARTTLS` accepts TLS 1.2 and 1.3; plain text is accepted too, as between mail servers. There is no `AUTH`, `VRFY` answers nothing about addresses, and `BDAT` (chunking) is not offered.

## Memory and disk

A connection holds at most about 200 KiB of a message in memory; the rest goes to a file in `Mx__BufferDirectory`, encrypted with a key that exists only in that process and unlinked at once. The worst case is `MaximumConnections` × 10 MiB of temporary space. `compose.mx.yml` gives 256 MiB and a memory limit of 1 GiB; when the space is full, reports are answered `451` and retried. A few source addresses that send large messages and then stall can keep it full (26 connections of 10 MiB fill 256 MiB, each for at most five minutes, and may come back): reports over 128 KiB then wait for as long as that lasts. Block such sources at the firewall. At most eight reports are parsed at once, and only their first 128 KiB.

## Watching it

Logs carry random session IDs, reply codes and fixed reason words only: no addresses, names, subjects, content or tokens. Every report answered is one information line with its reply code, and a complaint report one more with what happened to it ([spam complaints](spam-complaints.md#watching-it)). The meter `Rystem.CommunicationServices.MailHost` counts `rystem.smtp.sessions` (by how they ended), `rystem.smtp.messages` (by reply class) and `rystem.feedback.reports` (complaint reports by result); no exporter is built for it yet.

## Upgrading and turning it off

Schema 62 adds two functions and changes no data: upgrade offline as usual, run `provision.sh prepare` and `grant` (a new role, `rystem_mx`, is needed even without the listener), then start the new images. Schema 74 adds two more for complaints and recreates functions of other roles: run `prepare` and `grant` again.

To stop, set `Mx__Enabled=false` or stop the container. Senders retry for a few days and then drop their reports; nothing else is affected. Direct delivery stays enabled but its bounce host check fails at the next run, so addresses stop being usable within a day.

## Trying it locally

The [local stack](getting-started.md#try-it-on-your-machine) runs the listener as the bounce host of direct delivery. `tools/e2e/bounce_back.py` plays a receiving server that returns a message; nothing leaves the machine.
