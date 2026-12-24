# Setting up the DNS of your domain

For organization administrators. The portal shows which records to create; you create them where your domain's DNS is managed (your registrar or DNS provider). The platform changes your zone only if you connect it and confirm each change: with Azure DNS, Cloudflare, Amazon Route 53 or Google Cloud DNS it can [add the records for you](dns-providers.md).

## Before you start

- Choose how email is sent, in *Delivery*. The SPF record depends on it.
- Have access to the DNS settings of the domain.

## Steps

In *Domains*, register the domain and choose *Set up domain*. Progress is read from the server, so you can leave and come back. The top of the page says what is still missing and what to do next.

1. **Prove you own the domain.** Create the ownership record shown below the steps and press *Check again*. Keep the record: the proof is renewed by the server.
2. **Create the email signature key (DKIM).** The portal creates the key and adds its record to the list.
3. **Publish the DNS records.** Create the DKIM record, then SPF and DMARC. While SPF or DMARC is missing the step says *To complete*, but the following steps stay open.
4. **Turn on the email signature.** Available once the DKIM record is found.
5. **Add a sender address** of this domain, in *Senders*.
6. **Ready to send.** Ownership and DKIM are published, a sender exists and a delivery method is selected. To replace a key already in use, use *DKIM keys* in the domain list.

*Ready to send* reports what DNS publishes. It does not promise delivery or inbox placement. To send from an application you also need an API key: see [getting started](getting-started.md).

## Records

| Record | Name | Needed |
|---|---|---|
| Ownership (TXT) | `_rystem-verification.<domain>` | Required |
| DKIM (TXT) | `s<key id>._domainkey.<domain>` | Required. After a replacement, keep the old one while messages signed with it may still arrive |
| SPF (TXT) | the domain itself | Needed to be trusted by receivers; sending is not blocked without it |
| DMARC (TXT) | `_dmarc.<domain>` | Needed to be trusted by receivers; sending is not blocked without it |

Records that need work are listed first; a published record is collapsed (*Show record*). Each record has a copy button beside its type, name, value, full name and TTL. Most DNS services add your domain by themselves: type only the **Name (host)**. `@` means the domain itself. Paste values whole, without quotation marks.

## Statuses

| Status | Meaning and what to do |
|---|---|
| Published | The record is correct. Keep it |
| Not found | Create it. A new record can take from a few minutes to a few hours to be visible |
| Wrong value | Replace the value with the one shown |
| Conflict | Several records at one name, an alias (CNAME) in the way, or an SPF record that only its owner can change. The card says which |
| Could not check | DNS gave no reliable answer. Do not change anything; check again later |
| Value not available yet | Choose a delivery method, or enter the SPF include of your relay |

## SPF

**A domain can have only one SPF record.** Never add a second one. If you already send through another service, the portal proposes one value that keeps your services and adds the missing include: edit the existing record and replace its value. When no safe proposal exists (the record uses `redirect=`, contains an error or needs more than 10 lookups) the card shows the `include:` text to add by hand.

With your own relay, enter the include your provider documents (for example `include:spf.provider.com`) on the SPF card and save. It applies to this domain and this relay; after changing the relay host, enter it again. With the platform relay the platform operator provides it (`MailPlatform__SpfInclude`).

## DMARC

`v=DMARC1; p=none` only observes and blocks nothing. A DMARC record you already publish is kept as it is.

## Let the platform add the records

If the domain's zone is at one of those providers and the platform operator switched it on, connect it under *DNS connections* and use *Preview changes in …* on the setup screen. See [one-click apply](dns-providers.md).

## Limits

*Check again* and opening the screen ask DNS. An organization has ten DNS attempts a minute, and a check uses two (recording a new proof uses one more). When they are used up the portal says to try again in 60 seconds and keeps the last results. Results are not stored: after reloading the page they are checked again.
