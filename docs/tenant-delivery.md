# How an organization's mail leaves

Each organization uses one delivery option, chosen in the portal under **Delivery** among those the platform operator allows. A message keeps the option it was accepted with; it is never moved to another one.

| Option | What happens | Who sets it up |
|---|---|---|
| Platform relay | Mail goes through the relay of the platform. | Platform operator, **Platform delivery**. |
| Your relay | Mail goes through a relay you configure (host, port, encryption, user, password). | Organization administrator. |
| Direct delivery | The platform hands each message to the recipient's own mail server. | Platform operator enables it and allows it for the organization; see [running direct delivery](direct-mx-operations.md). |

## Sender domain for direct delivery

Besides the verified domain and its DKIM key, direct delivery needs three records. **Delivery** shows each with its full name and value, and **Check now** reads them again.

| Record | Name (default label `bounce`) | Why |
|---|---|---|
| MX | `bounce.<your domain>` | Delivery reports come back to the platform. |
| SPF (TXT) | `bounce.<your domain>` | Allows the platform's addresses to send with this return address. |
| DMARC (TXT) | `_dmarc.<your domain>` | Recipients require it; `p=none` is enough. |

The same records appear in **Domains → Set up domain** and can be applied by a connected DNS provider.

Until they are all found, sending is refused with `409 sender_domain_not_ready`. Records are checked every minute while something is missing and every six hours once ready; a result older than 24 hours does not count. If a record disappears, queued mail waits.

With a relay these records are not required, and the envelope sender stays your From address: the aligned return path for relays is not built.

## What happens to a message

With direct delivery each recipient is handled on its own:

- **Accepted**: the recipient's server took it. This does not prove it reached the mailbox.
- **Waiting**: a temporary refusal, an unreachable server or a limit. It is tried again after about 1, 5, 15, 30, 60, 120 and then every 240 minutes, until the retry window ends.
- **Refused**: a permanent answer, or a domain that does not exist or does not receive mail. An address answered with `5.1.1` (no such user) is added to the suppression list.
- **Uncertain**: the connection was lost after the message started to be transferred. It is never sent again, so that nobody receives it twice.

**Messages** shows these states, why a message waits and, for direct delivery, how the connection was encrypted.

A recipient's server can accept a message and return it later. The [bounce listener](bounce-listener.md) then shows the recipient as *returned as undeliverable* or *delivery delayed*; an address that does not exist (`5.1.1`) is added to the suppression list.

## Not available yet

Delivery events and webhooks, unsubscribe headers, complaint handling, MTA-STS, DANE and dedicated address pools are not built.
