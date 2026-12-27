# Services inside an organization

**Feature**: 014 · **Date**: 2026-12-26 · **Issue**: #295 · **Decision**: [ADR 0277](../../adr/0277-services-inside-an-organization.md)

## Owner decision (2026-12-26)

"Each customer can have several separate services (for example different apps), each with its own domains, senders, keys and usage."

## Words

- **Service**: a named area of one organization, for example one application. It is not a subscription and has no members of its own.
- **First service**: the one every organization is born with. It can be renamed, never archived.
- **Archived**: kept, readable, restorable, and closed to new things.

## User stories

| ID | Story | Priority |
|---|---|---|
| 014-US-01 | As a customer administrator, I keep the domains, senders and keys of my applications apart, so that one application's key can never send as another. | P0 |
| 014-US-02 | As an existing customer, everything keeps working after the upgrade without any change to my applications or mail programs. | P0 |
| 014-US-03 | As a customer administrator, I create, rename, archive and restore services, and work in one of them or see all. | P0 |
| 014-US-04 | As a customer administrator, I see how much each service sent. | P1 |
| 014-US-05 | As a customer with one service, I see almost nothing new. | P1 |

## What belongs to a service

| Belongs to one service | Stays with the whole organization |
|---|---|
| Domains (with their DKIM keys, DNS records and receiving settings) | Administrators, mail users and their app passwords |
| Senders and sender groups | Suppressed recipients and bounce holds |
| API keys | Delivery settings (relay, direct) and DNS provider connections |
| Templates | Mail settings, audit, the subscription |
| Mailboxes and aliases (the service of their address's domain) | |
| Messages and their events (the service of their sender) | |

## Acceptance criteria

**Upgrade**

- **014-AC-01** Every organization has a first service from the moment it exists, however it was created. The upgrade from schema 71 puts all existing data in it; keys, senders, domains, templates, mailboxes and queued messages keep working, and send API and SMTP callers change nothing.

**Isolation** (deny by default, enforced in the database as between organizations)

- **014-AC-02** A domain, sender, sender group, API key, template, mailbox, alias and message belongs to exactly one service, which never changes. A sender has its domain's service; a message has its sender's.
- **014-AC-03** An API key is granted senders and groups of one service only, and that is the key's service. It can send from no other service's sender.
- **014-AC-04** A sender group contains senders of its service only. A template is restricted to, and used by, senders and keys of its service only; "all senders" and "all keys" mean all of that service.
- **014-AC-05** Alias destinations, postmaster and catch-all mailboxes belong to the service of the address's domain.
- **014-AC-06** A request naming something of another service is answered like a request naming something that does not exist.

**Management**

- **014-AC-07** A customer administrator creates (at most 50), renames, archives and restores services. Names are unique among the services that are not archived, ignoring case. Each change is audited. Nothing is ever deleted.
- **014-AC-08** While a service is archived, no domain, sender, group, API key (rotation included), template, mailbox or alias can be added to it, and no new mail of its senders is accepted: public API `403 service_archived`, SMTP submission `550 5.7.1`, portal test sends `409 service_archived`. Accepted mail is still delivered, mail is still received and read, and existing items can still be changed, disabled or revoked (group members, alias destinations and receiving settings included: none of them sends anything). Restoring returns everything as it was.
- **014-AC-09** Domain, sender group and template creation take an optional `serviceId`, the first service when omitted. Lists of domains, senders, groups, keys, templates, messages, receiving domains, mailboxes and aliases accept `serviceId` to show one service. Every such item says its `serviceId`.

**Usage**

- **014-AC-10** Every usage record carries the service of the message it counts. Reporting to the Licensing Hub is unchanged: per subscription, with the same batches and idempotency keys.
- **014-AC-11** The subscription page shows, for each service, the units counted in the current period. It shows no PAU per service: the hub rates the subscription as a whole and its included quantities are shared.

**Portal**

- **014-AC-12** A service selector appears only when the organization has more than one service. With one service chosen, lists show only it and new items go to it; with "All services", items say their service and creating asks for one. All texts are in English and Italian.

## Out of scope

Per-service user roles; per-service sending limits and abuse suspension; moving a domain (and with it its senders, mailboxes and keys) to another service.

## Proposed defaults for the owner

Confirm or change; they are recorded as 014-PD in [questioni-aperte](../questioni-aperte.md).

| ID | Default |
|---|---|
| 014-PD-01 | Archiving stops new sending of the service at once and leaves receiving and accepted mail alone. Keys are not revoked, so restoring brings them back. The first service cannot be archived. |
| 014-PD-02 | Mail users are people of the organization, not of a service: an administrator may give one access to mailboxes of several services. |
| 014-PD-03 | A suppressed or bouncing recipient is refused for the whole organization, whichever service caused it. |
| 014-PD-04 | A domain cannot be moved to another service. To separate applications that share a domain today, use a subdomain for the new service. |
| 014-PD-05 | Usage per service is shown as a quantity only, and only where the marketplace is on. |
