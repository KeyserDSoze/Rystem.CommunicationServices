# ADR 0277 — Services inside an organization

Status: implemented and verified locally; not deployed. Feature [014](../specs/014-organization-services/spec.md).

## Decision

**A service is a column, not a new tenant.** `organization_services` lists the areas of an organization. Domains, senders, sender groups and their members, API keys and their grants, templates and their restrictions, mailboxes, aliases, mail addresses, receiving domains, messages and usage records carry `service_id`. Row-level security stays by organization: every administrator of an organization manages all its services.

**The database enforces the boundary.** `service_id` cannot be changed after insert (trigger). Where one row points at another, a foreign key includes the service: sender → domain, group member → group and sender, key grant → key and sender or group, template restriction → template and sender or key, message → sender, key, group and template, address → domain, mailbox and alias, alias destination → alias and mailbox, postmaster and catch-all → mailbox. A forgotten check in code cannot cross services; it fails.

**Services are filled in by the database.** Senders, group members, key grants, template restrictions, addresses, alias destinations, receiving domains and messages take the service of what they belong to, whatever the writer says. The rest take the writer's choice or the first service. So every existing path, function and future writer records a service.

**An API key's service is that of what it is granted.** `rystem_api_key_issue` keeps its signature and refuses grants of more than one service; rotation repeats the grants and so the service. No caller chooses a key's service separately from its senders.

**Every organization has a first service**, created by a trigger on `tenants`, so no way of creating an organization can forget it. It is named after the organization and cannot be archived.

**Archive is a gate at acceptance.** A trigger on the insert into `email_outbox` raises `RY410` for a sender of an archived service, the same place the subscription gate works: every acceptance path passes there, under the organization lock that archiving takes too, so there is a clear before and after. Another trigger refuses new items. Delivery, receiving and reading are untouched.

**Usage is recorded per service and reported per subscription.** The usage row copies the message's service; batches, idempotency keys and calls to the hub do not change. Views add up counted units per service. PAU is not split: the hub rates the subscription's usage together, with shared included quantities, so any per-service cost would be our invention.

## Rejected

- One organization per service: separate administrators, sign-ins, suppression lists and subscriptions for what is one customer.
- A label checked only in the application: one missed filter or a new path would cross services.
- Reporting usage to the hub per service: more keys and calls for a figure the hub cannot price separately.
- Moving domains between services: senders, keys, mailboxes, templates and history would move or break with it. Not asked for.

## Consequences

- Schema 72. The upgrade needs the tenant grants applied again.
- Template and sender group names are unique within a service instead of the organization.
- Suppressions, bounce holds, sending limits and abuse measures remain shared by the services of an organization: one service's bad behaviour still affects the others.
- Mail users are organization-wide; an explicit grant can give one person mailboxes of several services.
