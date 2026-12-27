# Spam complaints (feedback loops)

When a recipient marks a message as spam, some mailbox providers send the sender a report (ARF, [RFC 5965](https://www.rfc-editor.org/rfc/rfc5965)). The platform receives these reports and stops writing to that address. Design: [ADR 0279](../adr/0279-spam-complaints.md).

No step here has been run against a real provider: every report used in the tests was written by the tests.

## What a report does

| Report | Effect |
|---|---|
| Signed by a listed provider, written to the platform, about a message it sent | The address is suppressed for that organization (reason *spam complaint*, which the organization cannot release), an `email.complained` event is recorded and the complaint counts toward the [automatic pause](#the-pause). |
| The same, but it does not say which of several recipients complained | Event and count; no address is suppressed. |
| The same complaint again | Nothing. |
| Not signed by a listed provider | Nothing. |
| [Written to](#who-a-report-is-written-to) an address other than `fbl@<bounce host>` or a listed one | Nothing. |
| The reported message shows an author that cannot be told (two addresses, two `From` headers, a group) | Nothing. A hidden author is accepted. |
| It names a recipient of the message who has not received it | Nothing. No other recipient is taken for that one. |
| About mail the platform did not send, or sent more than 30 days ago | Nothing. |
| Another kind of report (for example `not-spam`) | Nothing. |

The sender is answered `250`, so that it does not send the report again, or `451` when the report cannot be handled yet: the listener has no DNS resolver or cannot read the listed provider's key, the database is unavailable or the reported message is still being handed over.

What a report does follows from what its signature covers, not from the address it is delivered to. The same report sent twice, to any address, counts once.

## Who a report is written to

A provider signs the `To` of its report. The platform requires that signed `To` to be exactly one address: `fbl@<bounce host>`, or one the operator lists in **Platform delivery** under *Other addresses reports may be written to*. A signature alone is not enough: anybody with a feedback loop at a listed provider can get a signed report about a message they wrote themselves, with somebody else's `Message-ID`, and send it on. Such a report is addressed to them, not to the platform.

This relies on providers sending reports only to an address that was confirmed. Where a provider lets the owner of a loop name any destination without confirming it there, somebody could aim their own loop at `fbl@`. [Yahoo](#yahoo-also-aol-and-the-domains-yahoo-hosts) says it confirms the address with a code; not checked for the others.

## Set it up

1. Run the [bounce listener](bounce-listener.md) and set the **bounce host** under **Platform delivery**. This is needed also when mail leaves through a relay. On the [Azure installation](azure-install.md#mail-server-optional) the listener comes with `mail.enabled`: the bounce host is the `mx` name, whose `A` record the installer creates or prints, and nothing in the installer or the chart has to change.
2. Publish `MX 10 <bounce host>.` on the bounce host. Without an `MX` record the `A` record is used, so this only makes it explicit.
3. Give the listener a DNS resolver you trust, `EmailDns__ResolverAddress` (and `__ResolverPort`), to check signatures. The Kubernetes chart already does; with `deploy/compose.mx.yml` add it to the private environment file. Without it every signed report of a listed provider is answered `451` and has no effect, and the listener warns at start when providers are already listed.
4. Register with the providers below, giving `fbl@<bounce host>` as the address for reports. **Platform delivery → Spam complaint reports from providers** shows it.
5. In the same place list the providers whose reports count, and the mailbox you enrolled with when it redirects to `fbl@`. Both lists are empty at first.

### Confirmation messages

Providers confirm the report address with a code or a link sent to it. The listener keeps no mail, so a confirmation sent to `fbl@` is lost. Enroll with a mailbox you read, on a domain you control, and then have that mailbox **redirect** the reports to `fbl@<bounce host>`: unchanged, not forwarded as an attachment, with no footer and no rewritten links, or the signature breaks. Use the same mailbox to change the enrollment later.

The reports stay addressed to that mailbox, so **list its address** under *Other addresses reports may be written to*, or they have no effect. Use a mailbox only for this, with an address you do not publish.

### The list of providers

Each entry is the domain in the `d=` of the report's DKIM signature, exactly (a subdomain is another entry). If the provider signs the mail of its users with that domain too, add the address the reports come from, so that its users cannot write reports:

```text
arf.mail.yahoo.com
example-provider.com reports@example-provider.com
```

Don't know what signs a provider's reports? Leave it unlisted, wait for the first report and look at the listener's log:

```text
Complaint report: not_signed. Signing domains: <domains the report names>.
```

Those names are claims, not proof: list one only if it really belongs to the provider.

## Providers

Checked on the providers' own pages on 27 December 2026. Conditions change: read them again before enrolling.

**Where mail leaves from matters.** A loop based on IP addresses is about your sending addresses, so it applies to [direct delivery](direct-mx-operations.md); with a relay the addresses are the relay's, and it usually handles those loops itself. A loop based on DKIM domains applies to both, but the platform signs each message with the sender's own domain, so **each sending domain has to be enrolled**.

### Yahoo (also AOL and the domains Yahoo hosts)

- [Complaint Feedback Loop](https://senders.yahooinc.com/complaint-feedback-loop/) in Sender Hub: create a profile, add and verify the domain, enroll it. By DKIM domain only; there is no IP-based loop.
- The report address can be any address you control; you confirm it once with a code ([FAQ](https://senders.yahooinc.com/faqs/)).
- Reports are ARF with the full headers, sent from `feedback@arf.mail.yahoo.com` and signed with `arf.mail.yahoo.com`.
- List: `arf.mail.yahoo.com`.
- Verifying a domain proves control of it, so whoever manages the sending domain has to take part.
- Not verified: whether the reports name the recipient (`Original-Rcpt-To`).

### Microsoft (Outlook.com, Hotmail, Live, MSN)

- [Junk Email Reporting Program](https://substrate.office.com/ip-domain-management-snds/Postmaster/Services) (JMRP), enrolled inside Smart Network Data Services (SNDS). It returns "select message headers".
- By IP address. SNDS confirms that the addresses are yours by writing to `postmaster@` or `abuse@` of their reverse DNS domain, or to the contacts in their RDAP record ([FAQ](https://substrate.office.com/ip-domain-management-snds/SNDS/FAQ)). You must be able to receive there. Access has to be confirmed again every 10 months.
- **Not verified, from reports of other operators (mailop list, 2026):** since June 2026 the reports are ARF with anything that looks like an address replaced, so they name no recipient and no return path, while the `Message-ID` survives; they come from `staff@hotmail.com`; some of their signatures fail to verify. The signing domain is not known to us.
- List: what the log shows for the first report. If it is a domain that Outlook.com users send from, add the address, for example `hotmail.com staff@hotmail.com`.
- With reports like these, only messages sent through the public API or the portal are recognized, not those sent with a mail program, and an address is suppressed only when the message had one recipient.

### Gmail

Gmail sends no report about a single message. It shows aggregate complaint rates in Postmaster Tools for mail with a `Feedback-ID` header ([Google](https://support.google.com/mail/answer/6254652)), which the platform does not add. There is nothing to list.

### Other providers through Validity

- [Universal Feedback Loop](https://fbl.validity.com/): one subscription for many providers, among them Comcast, Fastmail, Italiaonline (Libero, Virgilio), Telecom Italia, La Poste, SFR and Gandi.
- Individual ARF reports are only in the [paid version](https://www.validity.com/blog/universal-feedback-loop-changes).
- By IP address for all of them; by DKIM domain and selector for Comcast, Gandi, La Poste and SFR, according to [Validity's help](https://mycommunity.validity.com/s/articles/Validity-Universal-Feedback-Loop-uFBL-Creating-a-Subscription) (read through a search engine: the page did not load when opened directly).
- Not verified: the price, what signs the reports of each provider and what they contain.

## The pause

Besides failed addresses, sending pauses when, over 168 hours, there are at least 5 complaints and they are 0.3 % or more of the answered recipients. The operator changes the three figures under **Platform sending**; switching the automatic pause off covers complaints too. The pause holds queued mail and only the operator releases it, as for [failures](public-email-api.md#sending-limits-and-pause).

- The share is over all recipients, also those at providers that send no reports, so it is lower than a provider's own figure. Gmail [asks senders](https://support.google.com/mail/answer/81126) to stay below 0.1 % and never reach 0.3 %.
- A complaint about mail answered more than 168 hours earlier, or before the upgrade that started counting complaints, suppresses the address but does not count.
- Nothing counts through a relay the organization runs itself, or for mail to its own domains. The address is suppressed all the same.

Organizations see the figures and the reason on **Sending limits**, and why an address is suppressed on **Suppressions**.

## Watching it

The listener writes one information line per report, `Complaint report: <result>. Signing domains: <domains>.`, with result `recorded`, `repeated`, `no_match`, `not_signed`, `not_addressed` (signed by a listed provider and written to another address: is the enrollment mailbox listed?), `deferred` (the signature cannot be checked now) or `not_report`, and counts them in `rystem.feedback.reports` (tag `result`; no exporter is built for this meter yet). No address, content or token is logged or kept.
