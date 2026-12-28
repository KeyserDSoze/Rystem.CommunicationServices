# Running direct delivery

Direct delivery hands each message to the recipient's own mail server, without a relay. It is off by default and is turned on in the portal only after the delivery host passed its checks. Design: [specification 002](../specs/002-tenant-delivery/spec.md), [ADR 0268](../adr/0268-direct-mx-delivery.md). What organizations see is in [tenant delivery](tenant-delivery.md).

One of the checks needs a mail server that accepts delivery reports at the bounce host: that is the platform's [bounce listener](bounce-listener.md). Set it up first.

No step here has been run against a real provider or a real recipient.

## What you need

- A server with a **fixed public IP address**. An address that changes loses its reputation.
- **Outbound port 25** open. Many providers block it; Azure does for most subscription types, and home connections usually do. The portal's check says so.
- **Reverse DNS (PTR)** of that address set to the name the server announces (EHLO), and that name resolving back to the address. Only whoever gives you the address can set the PTR.
- An **SPF record** that lists your sending addresses, at a name of yours that sender domains include.
- A **bounce host** running the [bounce listener](bounce-listener.md): a name that accepts, on port 25, mail from the empty sender. Reports are addressed to `b+<token>@<label>.<sender domain>`, whose MX points there; the check probes it with `b+<zeros>@<label>.<bounce host>`.
- Private, encrypted connectivity from the server to PostgreSQL.
- A DNS resolver you trust, preferably one that does not forward to a public resolver: blocklists refuse queries from large public ones, and a refused query does not pass.
- An HTTPS service that answers with the address it sees (plain text), to confirm the public address mail leaves from. Run your own or choose one you accept.
- At least one verified sender domain with an active DKIM key, which the signing check uses.

## The delivery host

The delivery host is the `MailHost` service with `MailHost__Role=delivery`. It opens no mail listener; its only listener answers `/api/health` on the loopback address. `deploy/compose.delivery.yml` runs it with the host network, so that mail leaves from the server's own addresses.

Build the image (`--target mailhost` of `deploy/Dockerfile`) and give it a database login of its own: `deploy/database/provision.sh` creates `rystem_delivery` and needs `RYSTEM_DELIVERY_PASSWORD`. Grants are in `deploy/database/roles/rystem_delivery.sql`.

Paths file for Docker Compose:

```text
RYSTEM_MAILHOST_IMAGE=<reviewed image>
RYSTEM_DELIVERY_ENV=<private environment file>
RYSTEM_EGRESS_CHECK_URL=https://<address echo service>
```

Private environment file (mode 0600):

```text
EmailDelivery__NodeName=mail-1
EmailDelivery__LocalAddresses=<local address mail leaves from>[,<more>]
EmailDns__ResolverAddress=<resolver>
EmailDkim__WrappingKeyId=<same as the application>
EmailDkim__WrappingKeyBase64=<same as the application>
ConnectionStrings__PostgresDelivery=Host=...;Database=...;Search Path=rystem;Username=rystem_delivery;Password=...;SSL Mode=VerifyFull
ConnectionStrings__PostgresDkimSigning=Host=...;Database=...;Search Path=rystem;Username=rystem_signing;Password=...;SSL Mode=VerifyFull
```

```sh
docker compose --env-file <paths file> -f deploy/compose.delivery.yml up -d delivery
```

| Setting | Meaning |
|---|---|
| `EmailDelivery__Enabled` | Off by default; a disabled host touches nothing. |
| `EmailDelivery__Kinds` | `direct` (default), `platform_relay`, `tenant_relay`. A host with relay kinds also needs the relay settings and credential key of the application. |
| `EmailDelivery__LocalAddresses` | The addresses of this host. A sending address is used only by the host that has its local address. |
| `EmailDelivery__TranslatedEgress` | Instead of local addresses, for hosts behind a NAT gateway with one public address: [running several replicas](scaling.md#delivery-behind-a-nat-gateway). |
| `EmailDelivery__DrainSeconds` | Time attempts in flight get on shutdown, 1–600, default 120. |
| `EmailDelivery__MaxConcurrency` | Attempts in flight on this host, 1–32, default 4. |
| `EmailDelivery__PerOrganizationConcurrency` | Of those, how many may be of one organization: 1 to `MaxConcurrency`, default `MaxConcurrency` − 1 (at least 1). |
| `EmailOutbox__SpoolSizeMiB` | What the spool folder of messages with files may hold, 144–1048576, default 1024, no more than its file system. A message with files waits for room there before it is read. |

Instead of passwords the host can use an Azure managed identity: set `DatabaseAuthentication__Mode=AzureManagedIdentity` and `DatabaseAuthentication__ManagedIdentityClientIds__PostgresDelivery` and `__PostgresDkimSigning`, and leave the passwords out. On Kubernetes add `AzureIdentity__Mode=WorkloadIdentity` ([running several replicas](scaling.md#azure-identities-on-aks)); the [Azure installation](azure-install.md#outbound-port-25-and-direct-delivery) does this when `direct_delivery` is on.

Stopping the host lets attempts in flight finish within the drain time, two minutes by default; keep `stop_grace_period` above that. A message whose transfer was cut off is recorded as *uncertain* and is never sent again. Several hosts share the queue; `/health/live` and `/health/ready` answer on the health address.

## Setting it up in the portal

In **Platform delivery**:

1. Save the bounce host, the SPF record name and one to five recipient domains used to test port 25 (the check connects and greets; it sends no mail).
2. Add a sending address: public address, local address on the host, EHLO name, and confirm that the public address is fixed. New addresses follow the warm-up schedule.
3. Publish the SPF record the portal shows at your SPF name.
4. **Run checks now**, then refresh. An address is used only while all checks pass:

| Check | Passes when |
|---|---|
| Outbound port 25 | A server of a test domain greets on port 25. |
| Public address | The address service sees the address you entered. |
| Reverse DNS | The PTR is the EHLO name and that name resolves to the address. |
| Blocklists | The address is not listed. A refused or failed query does not pass. |
| Bounce host | It accepts the empty sender and a return-path recipient. |
| SPF | The record allows the address. |
| Signing keys | The host signs a sample message with a domain key. |

Checks run again every 12 hours while they pass, every hour while they do not, and at once after a change. A result older than 24 hours does not count.

5. **Enable direct delivery**, then allow it for each organization.

## Limits, warm-up and pausing

| Limit | Default |
|---|---|
| Sessions per destination domain, for each sending address | 2 |
| Attempts per minute to one destination, for each sending address | 30 |
| Sessions per sending address | 20 |
| Attempts at once per organization | 10 |
| Attempts per minute per organization | 100 |

A message that meets a limit waits without using an attempt. A destination that answers `421` or `4.7.x` is left alone for five minutes, doubling up to an hour.

A warming address sends at most 50, 100, 200, 400, 600, 1,000 and 1,500 messages on its first seven days, then 3,000, 10,000, 25,000 and 50,000 per day in the following weeks, then has no limit. Days are UTC.

To stop sending: pause one organization or one address (queued mail waits), or disable direct delivery. Nothing is ever moved to a relay.

## Encryption

TLS is used when the recipient's server offers it, even with an untrusted certificate, and the portal shows whether it was verified, unverified or absent. When `STARTTLS` fails, one session without encryption follows. MTA-STS and DANE are not implemented, so a downgrade by someone on the path cannot be detected. Certificate revocation is not checked; the .NET chain builder may fetch intermediate certificates named by the peer's certificate.

## Watching it

The host logs aggregate outcomes only, never addresses or replies. It exports no metrics yet. The portal shows each address's checks, warm-up day, messages sent today and the last time each host reported. Bounces that come back to the [bounce listener](bounce-listener.md) mark the recipient and suppress unknown addresses. Register the [feedback loops](spam-complaints.md) of mailbox providers, so that complaints suppress addresses and pause senders. Watch blocklists and your provider's abuse notices.

## Turning it off or rolling back

Disable direct delivery in the portal and stop the host. Queued direct messages wait until the retry window ends and then expire. The schema cannot be downgraded: restore a backup to return to an earlier application version. Keep the bounce listener running for a while, so that reports about mail already sent are still received.

## Trying it locally

`tools/e2e` runs a delivery host that delivers through the stack's DNS stub to a second local mail capture, and a bounce listener that receives the report of a returned message; nothing leaves the machine. See [getting started](getting-started.md#try-it-on-your-machine). The lab settings it uses are refused outside `Testing` and `Development`.
