# Selling on the Azure Marketplace through Licensing Hub

One installation can be sold as a multi-tenant SaaS offer on the Azure Marketplace through the company Licensing Hub. The platform never calls Microsoft's marketplace: it talks only to the hub, with an API key and signed webhooks. It counts recipients; the hub decides how the subscription works, prices them and bills. The platform has no rule of sale of its own: it checks that the subscription is active, reports what was used and shows the cost the hub returns, in PAU. No amount in a currency is computed or shown here.

Off by default. A self-run installation behaves as before until it is switched on. Decision: [ADR 0276](../adr/0276-marketplace-saas-through-licensing-hub.md); requirements: [specification 013](../specs/013-marketplace-saas/spec.md).

## How a purchase works

1. The customer buys the offer. Microsoft sends them to the hub's landing page, where they sign in with Microsoft and submit the form.
2. The hub sends `landing.submitted` to `https://api.<domain>/api/marketplace/webhook`. The platform checks the key and the signature, creates one organization for that subscription, with the buyer (Microsoft object ID and tenant ID) as its first administrator, and answers `200`.
3. A moment later the platform asks the hub to confirm the purchase, and retries until it succeeds. The subscription becomes active and the organization may send.
4. The buyer opens the portal and uses **Sign in with Microsoft**. They set up their domain, senders and API keys as any organization does. The operator's relay or delivery settings apply.
5. Every recipient accepted for sending, by the public API or by SMTP submission, is one email. It is recorded in the same database transaction as the acceptance and reported to the hub within a few seconds, with a key that never changes, so a retry is not counted twice.
6. The customer sees plan, state, included, used and remaining quantity, the [cost and monthly fee](#cost-in-pau) and, with more than one [service](#services-of-a-customer), the emails of each under **Subscription and usage**. The operator sees every subscription, its quantities and cost, what waits to be reported and errors under **Marketplace**.

Each purchase is its own organization, even when the same Microsoft tenant buys twice.

## What each state allows

| State | When | Sending | Receiving, reading, sign-in |
|---|---|---|---|
| Being activated | Bought, not yet confirmed | Refused | Yes |
| Active | Confirmed, or reinstated | Yes | Yes |
| Suspended | Payment problem at Microsoft | Refused | Yes; accepted mail is still delivered |
| Cancelled | Unsubscribed (final) | Refused | Sign-in and reading; no new mail is received |

A refusal is `403 subscription_inactive` on the public API, `550 5.7.1` on SMTP submission and a plain message in the portal. Nothing is deleted automatically: keep a cancelled customer's data at least 30 days and remove it by hand when you decide to. These rules are proposed defaults ([open questions](../specs/questioni-aperte.md), 013-PD).

The platform reads the status at the hub at least every five minutes, so a lost webhook cannot leave a cancelled customer sending. While the hub cannot be reached, the last known state stays.

## What counts

Counted: each address of `recipients`, `cc` and `bcc` of a message the public API or SMTP submission accepts, including templated messages.

Not counted: refused requests, a repeated request with the same idempotency key, test messages sent from the portal, and mail received.

Usage that the hub refuses, or that could not reach it, is kept and sent again; unreported usage is never deleted. The hub refuses usage of a subscription that is no longer active (`409`), also for mail accepted just before. The platform reports every two seconds and once more when it stops, but what was accepted in that window can be reported only after a reinstatement, never after a cancellation.

## Cost in PAU

PAU is the hub's unit of cost. The portal shows the hub's figures exactly as received: nothing is added up, rounded or converted, so there is no total for a period.

| Shown | From | How fresh |
|---|---|---|
| Included, used, remaining, beyond the plan | the hub's status | five minutes |
| Cost of each of the latest reports | the hub's answer to the report | at once |
| Cost by day and tag, what the hub sent to Microsoft for the day (monthly fee included) and the day's share of the fee, for the last 31 days | the hub's reconciliation | hourly, about five minutes after a report, daily once cancelled |
| Monthly fee, what was charged of it in the current fee period, that period and how it is charged | the hub's status (`fee`) | five minutes; the charged amount moves after the hub closes a day (UTC), so it starts at 0; not shown once cancelled, as the status is no longer read |

**Not yet rated** means the hub has given no figure: usage still waiting to be reported, or days not read yet.

A hub that does not give a fee shows none. A test or trial subscription the hub does not bill says that the fee is not charged.

Sent e-mail is the only billed item. It is reported under the tag `email_sent`; if the hub names it otherwise, set the installer's `marketplace.email_tag` (chart `marketplace.emailTag`, or `Marketplace__Tags__Email` on the `Dispatch` and `Administration` processes, with the same value). Reports already formed keep their tag.

## Services of a customer

A customer can keep separate [services](../specs/014-organization-services/spec.md), for example one for each application. The subscription is one: the included emails are shared and the cost is of the whole subscription. Usage is reported to the hub for the subscription, without the service. With more than one service the page shows how many emails each sent in the current period, as a quantity only.

## Set it up

### 1. In Licensing Hub (done by AGIC)

The hub's own guide is *Selling a SaaS product through the Licensing Hub APIs*. For this platform:

| What | Value |
|---|---|
| IP and API key | scopes `license.status.read`, `usage.consumption.write`, `license.confirm.write`; `allowedTags: ["email_sent"]` |
| Consumption tag | `email_sent`, unit `recipient`, billable, enabled for API. Set no `maxPauPerDay`. Set no `maxPauPerEvent`, or one of at least 1000 × the price of one recipient: the platform reports up to 1000 recipients in one call |
| Bundles, offer and plans | one bundle for **every** plan (without one the hub bills nothing for it and does not refuse a stopped subscription), with `offerId` equal to the offer; the offer keeps **requires customer login** on. Prices, included quantities and any monthly fee are set there, never here; the hub's guide recommends `wholePauOnly` bundles |
| Partner Center | the same plan IDs, pricing model *flat rate* at price 0, and in each plan the metered dimension `agic-pau` at EUR 0.01 (the hub's guide, section 2.2) |
| Webhook | URL `https://api.<domain>/api/marketplace/webhook`, API key header (default `X-API-Key`), a key and a signing secret you generate (at least 32 characters each, no spaces) |
| Events | `landing.submitted`, `subscription.activated`, `subscription.plan_changed`, `subscription.quantity_changed`, `subscription.renewed`, `subscription.suspended`, `subscription.reinstated`, `subscription.unsubscribed` |
| Billing to Microsoft | the hub's `Marketplace__BackgroundJobsEnabled` is off by default; without it usage is recorded and never sent to Microsoft |

Generate a key, for example, with `openssl rand -base64 32`.

### 2. App registration in Microsoft Entra ID (your own tenant)

Customer administrators sign in through it.

1. **App registrations → New registration**. Supported account types: **Accounts in any organizational directory**.
2. Add a platform **Web** with redirect URI `https://portal.<domain>/api/admin/auth/entra/callback`. Do not enable implicit or hybrid flows.
3. Create a **client secret** and note when it expires.
4. In the **Manifest**, add `amr` to the optional claims of the ID token, then save:

   ```json
   "optionalClaims": { "idToken": [ { "name": "amr", "essential": false } ] }
   ```

   Entra does not put `amr` in a version 2.0 ID token otherwise. With it, a sign-in that Microsoft verified with a second factor needs nothing more here. Without it, or when Microsoft did not ask for a second factor, the platform asks each administrator to enrol its own authenticator app.
5. No API permission beyond `openid` and `profile`. A customer's directory may require its administrator to consent to the application.

### 3. On the platform

**Azure (AKS installation).** Add to the installer's settings and run it ([Azure installation](azure-install.md#sell-on-the-azure-marketplace)):

```json
"marketplace": { "enabled": true, "hub_url": "https://api.licensing.agic.it", "entra_client_id": "<application ID>" }
```

The installer asks once for the hub API key, the webhook key, the signing secret and the client secret, or reads `RYSTEM_MARKETPLACE_HUB_API_KEY`, `RYSTEM_MARKETPLACE_WEBHOOK_KEY`, `RYSTEM_MARKETPLACE_SIGNING_SECRET` and `RYSTEM_MARKETPLACE_ENTRA_CLIENT_SECRET`. It stores them in the key vault; none is written in the settings file.

**Docker.** Each process needs only the settings of the part it serves. A single container (runtime profile `Combined`) needs all of them.

| Setting | Process (`HostRuntime:Profile`) | Value |
|---|---|---|
| `Marketplace__Enabled` | `EmailApi`, `Dispatch`, `Administration` | `true` |
| `Marketplace__WebhookKey`, `Marketplace__SigningSecret` | `EmailApi` | as registered in the hub |
| `Marketplace__WebhookKeyHeader` | `EmailApi` | only if not `X-API-Key` |
| `Marketplace__HubUrl`, `Marketplace__HubApiKey` | `Dispatch` | the hub's base address and the IP key |
| `Marketplace__Tags__Email` | `Dispatch`, `Administration` | only if the tag is not `email_sent` |
| `Marketplace__PortalUrl` | `Administration` | the portal's address, for example `https://portal.example.com` |
| `Marketplace__Entra__ClientId`, `Marketplace__Entra__ClientSecret` | `Administration` | the app registration |
| `ConnectionStrings__PostgresMarketplace` | `EmailApi`, `Dispatch` | the login `rystem_marketplace` |

Database: `provision.sh prepare` now also needs `RYSTEM_MARKETPLACE_PASSWORD`; see [schema 71](database-runtime.md#schema-71-marketplace-adr-0276). The public edge (`deploy/nginx/nginx.conf`) accepts `POST /api/marketplace/webhook` up to 256 KB; the portal edge serves the sign-in routes.

Optional, for a provider other than Microsoft's public cloud: `Marketplace__Entra__Issuer` (must contain `{tenantid}`), `__AuthorizationEndpoint`, `__TokenEndpoint` and `__AllowedPrivateHosts__0`.

## Customer administrators

- The buyer is the first administrator. They add colleagues of the same Microsoft directory under **Administrators**, by the colleague's object ID. A colleague who tries to sign in first is shown the two identifiers to send.
- A Microsoft account has no password here: password sign-in, change and reset do not apply.
- Resetting another administrator's second factor needs your own authenticator app here: add one under **Account**.
- The platform's own administrator stays a local account with a password and a mandatory second factor.

## Watch and troubleshoot

**Marketplace** in the portal (platform administrator) shows, per subscription: state, plan, emails waiting to be reported and since when, the last status read and errors.

| Shown | Meaning and remedy |
|---|---|
| The purchase did not say who bought it | The hub sent no `activatedBy`: the offer must require customer login. Nothing is created or confirmed. |
| Could not be confirmed (`http_401`, `http_403`) | The hub API key or its scopes. |
| `awaiting_hub` | The hub has not yet recorded the webhook answer; it is retried. |
| Usage not accepted (`forbidden`) | `email_sent` is not in the key's `allowedTags`. |
| Usage not accepted (`bad_request`) | Usually `maxPauPerEvent` on the tag is too low. |
| Usage not accepted (`subscription_not_active`) | Suspended or cancelled at the hub. |

Webhooks refused with `401` in the hub's delivery log: the key or the signing secret differ, or a clock is more than five minutes wrong.

**Replace a key.** Write the new value to the key vault through the management API (the vault has no public access), then restart the workloads, and change it in the hub at the same moment:

```bash
az rest --method put --body @secret.json \
  --url "https://management.azure.com<vault resource ID>/secrets/marketplace-webhook-key?api-version=2023-07-01"
kubectl -n rystem rollout restart deployment/api
```

`secret.json` is `{"properties": {"value": "..."}}`; delete it afterwards. The hub retries refused webhooks a limited number of times, and the five-minute status read catches up.

**Switch off.** Turning the mode off stops the webhook, the reports and Microsoft sign-in. Sending rules of existing subscriptions stay as they were last known and nothing updates them; do this only when no customer remains.

## Try it on your machine

The [local stack](getting-started.md#try-it-on-your-machine) includes a stand-in for the hub and an identity provider that answers like Entra ID. The browser journey `src/frontend/e2e/marketplace.spec.ts` buys, signs in, sends, checks the usage and suspends.

## Limits of this release

- Sending limits per customer or per service, and automatic abuse suspension, are not there yet.
- Do not offer a free trial yet. The hub starts billing from the renewal Microsoft sends when a trial ends; a change to a paid plan before that may leave the first paid month unbilled, and none of this has been tried with Microsoft.
- Each purchase is its own organization. A person who administers two with the same company name sees two identical names in the organization chooser.
- The portal shows the plan's period as the hub gives it. For a plan with no included emails, when the hub has no subscription term, it shows the emails reported so far instead of those of a period.
- The hub allows 300 requests a minute for the key. All replicas share at most 270: when busy, usage is sent less often in larger reports, never lost. Status reads take about 22 a minute per 100 subscriptions, so beyond about 1,000 subscriptions they no longer keep to five minutes. Reading the cost by day takes about 2 a minute per 100 idle subscriptions, at most 20 per 100 that are sending, and waits when the calls are needed for usage.
- No export or deletion tool for a cancelled customer.
- Deployed by the AKS installation or by configuration. The older [App Service deployment](azure-app-service.md) is not wired for it.
- Not yet run against Microsoft Entra ID, the production hub or the Azure Marketplace; see [evidence](../specs/evidenze.md).
