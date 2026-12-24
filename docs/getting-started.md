# Getting started: from sign-in to the first message

For an organization administrator, including the platform administrator for its own organization. The **Overview** of the portal shows the same steps and which one comes next.

## Before you begin (platform operator)

- Initialize the database and grant the runtime roles ([database runtime](database-runtime.md)).
- Enable DKIM and supply its wrapping key: `EmailDkim__Enabled`, `EmailDkim__WrappingKeyId`, `EmailDkim__WrappingKeyBase64` ([DKIM keys](dkim-keys.md)).
- Enable the public API, its restricted connections, the workers and the mail relay ([public API](public-email-api.md), [submission](email-submission.md)). Without them the steps up to the API key work, but nothing is sent.
- Optionally set `Portal__PublicApiBaseUrl`, for example `https://mail.example.com`, so that the portal shows the real address in its example request.

## Steps

1. **Sign in.** Replace the initial password, sign in again and set up the authenticator app. Store the recovery codes, then sign in with the next code. Nothing else is available until then. Leave the organization ID empty only for the platform administrator.
2. **Domain.** In *Domains*, register a domain you own.
3. **DNS ownership.** Publish the TXT record shown for the domain and choose *Verify DNS*. Keep the record: the proof lasts 24 hours and is renewed by the server.
4. **DKIM.** For the verified domain, load the DKIM keys, generate one, publish its TXT record, verify the publication and activate the key. Keep this record too.
5. **Sender.** In *Senders*, create an address at that domain.
6. **API key.** In *API keys*, issue a key that may use the sender, directly or through a sender group. The secret is shown only once; store it where your application keeps its secrets.
7. **Test message.** The Overview offers an example `curl` request with your sender. Replace `YOUR_API_KEY` and the recipient. `202` means the message is queued. The step is done once the mail relay has accepted a message.

The platform administrator does all of this for the platform's own organization without creating another one. *Organizations* is only for giving other organizations their own administrators; nobody can see another organization's domains, senders or keys.

## Reading the send state

| State | Meaning |
|---|---|
| Blocked | Messages cannot be sent until the named items are solved |
| Needs attention | Sending is at risk, or no message was accepted in the last 7 days |
| Ready | Everything needed is in place and the relay accepted a message recently |

Each item says what to do and links to the section where it can be done; items without a link need the platform operator. *Check again* reads the state anew. Nothing is stored in the browser.

`Ready` does not promise delivery or inbox placement: it says nothing about the recipient's server, spam filtering, SPF, DMARC or the reputation of the sending address. Check SPF and DMARC publication from the domain's section.
