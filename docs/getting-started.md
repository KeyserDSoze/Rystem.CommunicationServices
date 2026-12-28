# Getting started: from sign-in to the first message

For an organization administrator, including the platform administrator for its own organization. The **Overview** of the portal shows the same steps and which one comes next.

## Try it on your machine

One command starts the real backend, the portal behind its NGINX edge, the public API edge, PostgreSQL, a DNS stub, a simulated Azure DNS and a mail capture. Nothing leaves the machine: the stack has no route out and every port listens on `127.0.0.1` only. It is for trying the product and for tests, **not for production**.

Needs Linux (or macOS) with Docker and Compose, Python 3, Node 22 and `openssl`. From the repository root:

```sh
python3 tools/e2e/stack.py up
```

It builds what it needs, keeps running and prints the addresses, a **temporary administrator password** (shown once) and the password of the mail inbox. The first start takes a few minutes while images and packages download; with the base images already present it took about 70 seconds, and later starts less.

1. Open `https://rystem.localhost:9443` and sign in as `admin`, leaving the organization ID empty. The certificate is made for this run and installed nowhere, so the browser warns: continue anyway. If `rystem.localhost` does not resolve in your browser, add `127.0.0.1 rystem.localhost` to the hosts file.
2. Follow the [steps](#steps) below. Use a domain name under a real suffix that you make up, such as `my-rystem-demo.org`; reserved ones such as `.test` are refused.
3. When the portal shows a TXT record (domain ownership, then DKIM), publish it in the stub with the name and value you copied:
   ```sh
   python3 tools/e2e/stack.py dns '<TXT name>' '<TXT value>'
   ```
   Instead of step 3 you can try [one-click apply](dns-providers.md) against the **simulated** Azure DNS: register the domain, assign the zone `/subscriptions/00000000-0000-4000-8000-000000000001/resourceGroups/local/providers/Microsoft.Network/dnsZones/<your domain>` to your organization in *Platform DNS zones*, connect it in *DNS connections* with the platform identity, then preview and apply on the domain's setup screen. Nothing reaches Azure.
4. Run the example request from the Overview after `export CURL_CA_BUNDLE=<certificate path printed at start>`. Read the captured message at `http://127.0.0.1:9445` (user `rystem`).
5. Remove everything, data and secrets included:
   ```sh
   python3 tools/e2e/stack.py down
   ```

The stack also runs a [delivery host](direct-mx-operations.md), the [bounce listener](bounce-listener.md) and a second mail capture that stands for recipients' servers (`http://127.0.0.1:9446`). The listener runs in `Full` mode, so you can also [create a mailbox](mailboxes.md) on your verified domain; `tools/e2e/send_mail.py` (the `sender` service of the stack) plays the server that writes to it. No virus scanner runs there, so turn the virus check off in *Settings* first. Direct delivery is off, as everywhere; `src/frontend/e2e/direct.spec.ts` shows the settings and records that turn it on against the DNS stub (`stack.py dns --type MX|A|PTR NAME VALUE`).

The stack also plays a [marketplace](marketplace.md) purchase: `tools/e2e/licensing_hub.py` stands in for Licensing Hub and the synthetic identity provider answers as Microsoft Entra ID does. `src/frontend/e2e/marketplace.spec.ts` shows the whole journey. To try it by hand, buy with `curl --cacert <certificate> -d '{"subscriptionId":"demo-1","tenantId":"<any GUID>","objectId":"<any GUID>","organization":"Contoso"}' https://127.0.0.1:<marketplace port>/test/purchase`, start a browser with `--host-resolver-rules="MAP id.rystem-e2e-bounce.org:8443 127.0.0.1:<identity port>"`, and use **Sign in with Microsoft** with those two identifiers (`stack.json` in the state folder has `hubPort` and `idpPort`). `/test/event` with `{"subscriptionId":"demo-1","action":"suspend"}` suspends it.

[Webhooks](webhooks.md) are on: the `webhooks` service sends them, and `hooks.rystem.test` is a lab application that checks each signature (`tools/e2e/webhook_receiver.py`). Under *Webhooks* add `https://hooks.rystem.test:8443/hook`, give the application the secret with `curl --cacert <certificate> -X PUT -d '{"secrets":["whsec_…"]}' https://127.0.0.1:<hooks port>/test/application`, press *Send test*, and read what arrived at `/test/requests` (`stack.json` has `hooksPort`).

The stack runs the [IMAP](imap.md) and [submission](mail-submission.md) hosts too. Create an app password for a mailbox user (*Mailbox users*, then *Mail programs and app passwords*) and connect a mail program to `127.0.0.1` with the ports printed at start and the certificate of the run.

The [page of mail users](mail-user-page.md) is served on its own port (`Mail users` in the printed list). Sign in there with a one-time code from *Mailbox users*, then *Sign-in*. The stack also runs a synthetic identity provider (`tools/e2e/oidc_provider.py`) for the automated tests; it accepts anybody and must never be used elsewhere.

`stack.py status` prints the addresses again; a lost temporary password means `down` and `up`. If a port is taken, another one is chosen and printed. On a remote machine, forward the three ports first, for example `ssh -L 9443:127.0.0.1:9443 -L 9444:127.0.0.1:9444 -L 9445:127.0.0.1:9445 user@host`.

Secrets and certificates are generated for each run and kept in `~/.local/state/rystem-e2e/` (readable by you only) until `down`.

`tools/e2e/run-portal-e2e.sh` starts a second, separate stack, drives the whole journey in Chromium (sign-in with a second factor, organization, domain, DKIM, sender, key, send, captured and verified message, the guided DNS setup of a second organization, one-click apply for a third, direct delivery to the local receiving server with a returned message coming back as a bounce, and a mailbox that receives a message, is read over IMAP and answered over SMTP) and removes it. Install the browser once with `npx playwright install chromium` in `src/frontend`.

## Before you begin (platform operator)

- Initialize the database and grant the runtime roles ([database runtime](database-runtime.md)).
- Enable DKIM and supply its wrapping key: `EmailDkim__Enabled`, `EmailDkim__WrappingKeyId`, `EmailDkim__WrappingKeyBase64` ([DKIM keys](dkim-keys.md)).
- Enable the public API, its restricted connections, the workers and the mail relay ([public API](public-email-api.md), [submission](email-submission.md)). Without them the steps up to the API key work, but nothing is sent.
- To save relay passwords in the portal, set `EmailDelivery__CredentialKeyId` and `EmailDelivery__CredentialKey` (a 256-bit key in base64, different from the DKIM key) on the administration and dispatch hosts, and keep the key with your backups.
- To show organizations on the platform relay the SPF record to publish, set `MailPlatform__SpfInclude` on the administration host to the host name whose SPF record lists your relay's senders, for example `spf.example.net`. You publish that record yourself.
- Optionally set `Portal__PublicApiBaseUrl`, for example `https://mail.example.com`, so that the portal shows the real address in its example request.

## Steps

1. **Sign in.** Replace the initial password, sign in again and set up the authenticator app. Store the recovery codes, then sign in with the next code. Nothing else is available until then. Leave the organization ID empty only for the platform administrator.
2. **Domain.** In *Domains*, register a domain you own and choose *Set up domain*. The screen leads through the next steps and shows every DNS record with its status; see the [DNS guide](dns-records.md).
3. **DNS ownership.** Publish the ownership TXT record and press *Check again*. Keep the record: the proof lasts 24 hours and is renewed by the server.
4. **DKIM.** Create the DKIM key, publish its TXT record, press *Check again* and turn on signing. Keep this record too. Publish SPF and DMARC as the screen shows.
5. **Sender.** In *Senders*, create an address at that domain.
6. **API key.** In *API keys*, issue a key that may use the sender, directly or through a sender group. The secret is shown only once; store it where your application keeps its secrets.
7. **Delivery method.** In *Delivery*, choose the platform relay, your own SMTP relay or, where the operator allows it, [direct delivery](tenant-delivery.md), and save. Messages are refused until you do. The platform administrator can save the platform relay and decide what each organization may use in *Platform delivery*.
8. **Test message.** In *Messages*, choose the sender, enter an address you can read and press *Send test email*; the screen follows it until the mail relay accepts or refuses it. To check your API key too, use the example `curl` request of the Overview: replace `YOUR_API_KEY` and the recipient; `202` means the message is queued. The step is done once the mail relay has accepted either message.

The platform administrator does all of this for the platform's own organization without creating another one. *Organizations* is only for giving other organizations their own administrators; nobody can see another organization's domains, senders or keys.

## Following messages

*Messages* lists what the organization sent through the API and as tests, newest first, with the state of every recipient, attempts, mail server replies, the next retry and the delivery option used. Message texts are never shown.

| Shown as | What to do |
|---|---|
| Waiting to be sent | Usually a few seconds. If nothing is attempted, check the queue item of the Overview: the delivery worker may not be running |
| Waiting to try again | Read the reason, repair it where the screen points; the same message is retried by itself |
| Accepted by the mail relay | Check the inbox and spam folder: acceptance by the relay does not prove arrival |
| Not sent | Read the reason, repair it, then send a new message |
| Unknown: it may have been sent | Check the inbox before sending again; it is not retried, to avoid duplicates |

Ten test messages can be sent in an hour.

## Reading the send state

| State | Meaning |
|---|---|
| Blocked | Messages cannot be sent until the named items are solved |
| Needs attention | Sending is at risk, or no message was accepted in the last 7 days |
| Ready | Everything needed is in place and the relay accepted a message recently |

Each item says what to do and links to the section where it can be done; items without a link need the platform operator. *Check again* reads the state anew. Nothing is stored in the browser.

`Ready` does not promise delivery or inbox placement: it says nothing about the recipient's server, spam filtering, SPF, DMARC or the reputation of the sending address. Check SPF and DMARC publication from the domain's section.
