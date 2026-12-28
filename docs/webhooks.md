# Webhooks

The service tells your application what happens to each message: it sends a signed `POST` to an HTTPS address of yours. Specification: [003](../specs/003-events-webhooks/spec.md). Decisions: [ADR 0281](../adr/0281-signed-webhooks.md). The same information can be [read on request](public-email-api.md) if you prefer not to receive anything.

## Setting one up

In the portal, under **Webhooks** (an organization's administrator):

1. **New webhook**: the address, the events (all by default) and whether to include the recipient's email address (off by default). An organization has at most 5.
2. **Copy the signing secret.** It is shown once. Your application needs it to check that a notification comes from this service.
3. **Send test.** The webhook becomes active when your application answers the test with success. A test is tried once.

The address starts with `https://`, uses a name (not an IP address) and port 443 or 8443, and leads to a server reachable from the Internet with a valid certificate. Names of a cluster or a local network (`.svc`, `.local`, `.internal`, `.localhost`, `.home.arpa`) are refused, and so are the names and addresses of this installation. Redirects are not followed. A new address has to answer a test again.

While a webhook is not active, nothing is queued for it. Afterwards, **Send past events again** recovers what happened meanwhile.

## What arrives

```text
POST <your address>
content-type: application/json; charset=utf-8
user-agent: Rystem-Webhooks/1
webhook-id: evt_0192f0c47a3e4c1a9b0e5d2f4a6b8c10
webhook-timestamp: 1798113600
webhook-signature: v1,<base64> [v1,<base64>]
```

```json
{"specVersion":"1","id":"evt_…","type":"email.bounced","occurredAt":"2026-12-24T12:00:00Z","tenantId":"…",
 "data":{"messageId":"…","sequence":3,"recipientIndex":0,"transport":"direct","attempt":1,"smtpCode":550,
         "enhancedStatus":"5.1.1","reason":"mailbox_unknown","final":true}}
```

| Type | Meaning |
|---|---|
| `email.accepted` | The service accepted the message; nothing was sent yet. |
| `email.relayed` | A relay accepted it; delivery beyond the relay is unknown. |
| `email.delivered` | The recipient's mail server accepted it. It does not mean it reached the inbox. |
| `email.deferred` | A temporary failure; it is tried again. |
| `email.bounced` | The recipient's address permanently failed. |
| `email.failed` | Not delivered for another reason (expired, refused, suppressed, transport). |
| `email.uncertain` | The result of the handover is unknown; the service does not send again. |
| `email.complained` | The recipient reported the message as spam. |
| `webhook.test` | A test you asked for. |

`recipientIndex` is the zero-based position of the recipient: `recipients`, then `cc`, then `bcc`. `recipient` is present only when the webhook asks for it and the address is still kept (30 days). `final: false` means a later event may follow. No subject, body, attachment or reply text is ever sent. Ignore properties you do not know.

## Checking a notification

1. Read the raw body before parsing it.
2. Refuse the request if a header is missing or repeated, or if `webhook-timestamp` differs from your clock by more than 300 seconds.
3. Compute `HMAC-SHA256(key, webhook-id + "." + webhook-timestamp + "." + body)`. The key is the 32 bytes obtained by decoding the base64 that follows `whsec_`, not the text.
4. Accept it when one of the `v1,<base64>` values of `webhook-signature` equals your result, comparing in constant time.
5. Check that the `id` of the body equals `webhook-id`.
6. Remember the `webhook-id` you handled: the same event can arrive twice.

[`tools/webhooks/verify-signature.py`](../tools/webhooks/verify-signature.py) does exactly this with the Python standard library, and contains the published test vector:

```bash
python3 tools/webhooks/verify-signature.py --test-vector
RYSTEM_WEBHOOK_SECRET=whsec_… python3 tools/webhooks/verify-signature.py \
  --id evt_… --timestamp 1798113600 --signature 'v1,…' < body
```

The format is compatible with the symmetric `v1` scheme of [Standard Webhooks](https://www.standardwebhooks.com/). In .NET, `RystemWebhookVerifier` of the [client SDK](dotnet-sdk.md#webhooks) does steps 2 to 5.

## Answering, retries and order

- Answer with any `2xx` within 10 seconds. Do slow work afterwards.
- Anything else is a failure, also a redirect or a status that is not a number from 100. The same event is sent again after about 5 s, 5 min, 30 min, 2 h, 5 h, 10 h, 14 h, 20 h and 24 h (10 attempts over about three days), up to 10% later. `Retry-After` on `429` or `503` can lengthen a wait, up to 24 hours.
- Events can arrive out of order. Order them by `data.sequence` within a message and deduplicate by `id`.
- The webhook is turned off when your address answers `410`, or when deliveries have failed for 5 days without a success. What was waiting is cancelled and can be sent again after turning it on.

## Changing the secret

**Change secret** makes a new one. For 24 hours by default (0 to 168) both sign, so your application can be updated without losing anything: the header then carries two signatures. With 0 the old secret stops at once.

## Looking back and sending again

**Deliveries** lists what was sent in the last 30 days, with the time, status code, duration and kind of failure of each attempt. Answers of your application are not kept.

- **Send again** queues one finished notification once more, with the same `id` and body and a new timestamp and signature.
- **Send past events again** queues the events of a period (last 30 days at most) that the webhook asks for, oldest first, up to 10,000 at a time; one replay at a time for each webhook. New events go first. All webhooks of an organization together take at most 50,000 replayed notifications in 24 hours; a period that does not fit what is left is refused whole. What still waits of a replay is removed when the webhook is turned off.

Tests, resends and replays are limited to 10 a minute for each organization.

## Operating it

Webhooks are off until the deployment turns them on. The Azure installation turns them on with `webhooks.enabled` ([installation](azure-install.md)).

| Setting | Where | Meaning |
|---|---|---|
| `MailEvents__WebhooksEnabled` | Portal | Organizations manage webhooks. |
| `MailEvents__WebhookDispatchEnabled` | Dispatcher (`HostRuntime__Profile=Webhooks`, or a combined host) | Sends what is due. |
| `MailEvents__SecretKeyId`, `MailEvents__SecretKey` | Both | Identifier and base64 of 32 random bytes that encrypt signing secrets. A key of its own. |
| `MailEvents__RefusedDestinations` | Both | The installation's own public host names, IP addresses and ranges (CIDR), separated by commas. No webhook may lead there; a value that is none of these stops the process. |
| `ConnectionStrings__PostgresWebhookDispatch` | Dispatcher | The `rystem_webhook_dispatch` [database role](database-isolation.md). |
| `MailEvents__LabAllowPrivateDestinations` | Tests only | Private destinations and any port; refused outside `Development` and `Testing`. |

- **Network.** The dispatcher needs TCP 443 and 8443 to public addresses, and nothing private. It checks every address it connects to itself; restrict egress as well.
- **The installation itself.** Its public addresses are public, so list them in `MailEvents__RefusedDestinations`: a listed name is refused, as is a listed address and whatever a listed name leads to (looked up at most once a minute). On Azure the chart lists the names under `hostnames` and `webhooks.refusedDestinations`, and the installer puts there the public addresses, the name mail leaves from and the API server of the cluster.
- **Scaling.** Any number of dispatchers can run; each sends up to 32 requests at once, 4 at once to one webhook, taking turns between organizations. With `Metrics` scaling enabled it reports `rystem_webhook_backlog` ([scaling](scaling.md)).
- **Telemetry.** `rystem.webhooks.attempts` counts attempts by outcome alone. No address, URL, secret or message is logged; an automatic disable logs the organization's identifier.
- **The key.** Keep it with the other secrets and include it in backups. If it is replaced, stored secrets can no longer be read: deliveries wait without using attempts until each webhook gets a new secret with **Change secret** and 0 hours of overlap.
- **Turning dispatch off** stops requests at once; events keep being recorded, and deliveries of active webhooks wait.
- **Local trial.** The [local stack](getting-started.md) has a lab application at `https://hooks.rystem.test:8443/hook` that checks signatures with the script above.
