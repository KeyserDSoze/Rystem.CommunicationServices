# Mail programs: access and setup

People read and send their mailbox from Outlook, Thunderbird, Apple Mail or a phone, over [IMAP](imap.md) and [authenticated SMTP submission](mail-submission.md). Design: [specification 009](../specs/009-imap-submission-auth/spec.md), [ADR 0271](../adr/0271-mail-access-app-passwords-imap-and-submission.md).

**Tried with MailKit and the Python standard library only.** No step has been run with Outlook, Thunderbird, Apple Mail or a phone, with a public certificate, or on a real provider. Everything is off by default.

## For a person

1. An administrator opens **Mailbox users**, then **Mail programs and app passwords** for the person, and creates an app password for each device. It is shown once.
2. In the mail program, add an account by hand, choose IMAP and enter:

| Setting | Value |
|---|---|
| Email address and user name | The mailbox address |
| Password | The app password |
| Incoming server (IMAP) | The name shown in the portal, port 993, SSL/TLS |
| Outgoing server (SMTP) | The name shown in the portal, port 465 SSL/TLS, or 587 with STARTTLS |

People can also create their own app passwords on the [page of mail users](mail-user-page.md), sign in with their organization's identity provider, and let some mail programs find the settings by themselves. To **send**, the address also needs a sender identity (**Senders**) on a verified domain with DKIM signing on, and a delivery method (**Delivery**).

Revoking an app password, disabling the user, the mailbox, the domain or the organization stops it at once for new sign-ins, and within 60 seconds for open sessions.

## Sign-in protection

- A wrong password, an unknown address and a password without the needed permission get the same answer.
- In 15 minutes: 10 attempts for an account from one address, 100 from one address, 100 for one account. An address that signed in successfully in the last 30 days is not stopped by the last limit.
- A user has at most 20 active app passwords. Only a slow hash is kept.
- An organization administrator can create an app password for any of its users, and with it read and send as that user. The user is told: a message is put in the Inbox of their own mailbox when a password is created and when an administrator revokes it, with its name, permissions and dates, never the password. Every issue and revocation is audited. The notice is an ordinary message and can be deleted by whoever can change the mailbox.
- So that the user can be told, issuing a password needs a mailbox of the user's own and content storage on the `Applications` host (`ContentStorage__*`, the same store and keys as the mail hosts). Without them the portal refuses with `mail_user_without_mailbox` or `mail_notice_unavailable`; revoking always works.

## For the operator

The portal shows the server names set on the `Applications` host:

| Setting | Meaning |
|---|---|
| `Mail__Enabled` | Mail sections and `/api/admin/mail`, as for [mailboxes](mailboxes.md). |
| `MailPlatform__ImapHostName` | Name of the IMAP server, for example `imap.example.net`. |
| `MailPlatform__SubmissionHostName` | Name of the sending server, for example `smtp.example.net`. |

Each name needs a DNS record pointing to its host and a certificate that covers it.

`deploy/compose.mail.yml` runs both hosts with Docker. Its paths file gives the reviewed `MailHost` image, the two server names, one folder with `fullchain.pem` and `privkey.pem`, and a private environment file for each host:

```sh
docker compose --env-file <private paths file> -f deploy/compose.mail.yml up -d
```

| Private file | Contents |
|---|---|
| `RYSTEM_IMAP_ENV` | `ConnectionStrings__PostgresMailAuth`, `ConnectionStrings__PostgresMailAccess`, `ContentStorage__*`, `ContentScanner__*` |
| `RYSTEM_SUBMISSION_ENV` | `ConnectionStrings__PostgresMailAuth`, `ConnectionStrings__PostgresMailSubmit`, `ContentStorage__*`, `ContentScanner__*` |

`ContentStorage__*` and the [virus scanner](mailboxes.md#virus-scanner) are those of [mailboxes](mailboxes.md#content-storage). The delivery host and the application send what was submitted, so they need the same `ContentStorage__*` settings and keys, or accepted messages wait with `content_unavailable` until they expire. With `ContentStorage__Mode=Local`, set `RYSTEM_CONTENT_DIR` to one folder, writable by UID 1654, for every compose file, and add `-f deploy/compose.content.yml` to the application's command. A certificate is replaced by replacing the two files.

The database logins are `rystem_mail_auth`, `rystem_mail_submit` and `rystem_mail_access`, with a password or, with `DatabaseAuthentication__Mode=AzureManagedIdentity` and `DatabaseAuthentication__ManagedIdentityClientIds__<capability>`, an Azure managed identity and no password. The [Azure installation](azure-install.md#mail-server-optional) deploys these hosts that way on its optional mail server.

The health port (8081, `/health/live` and `/health/ready`) is private. Behind a proxy that hides client addresses, set `MailHost__ProxyProtocol__*`; without the real address, the limits above count the proxy.

## Upgrade from schema 63

1. Back up the database, content store and keys. Stop the application, workers and mail hosts.
2. Set `RYSTEM_MAIL_AUTH_PASSWORD` and `RYSTEM_MAIL_SUBMIT_PASSWORD` for `provision.sh`.
3. `provision.sh prepare`, migrate with the new `Applications` image, `provision.sh grant` (with the same optional variables as before).
4. Copy the new `admin-nginx.conf`.
5. Start the new images of **every** host that sends mail before the submission host: an older one cannot send a submitted message. Give delivery hosts the content storage settings and volume.
6. Set the two host names and start `deploy/compose.mail.yml` when the certificates are ready.

Nothing changes until the settings above are present. There is no schema downgrade; restore the backup to go back.

## Trying it locally

`python3 tools/e2e/stack.py up` also starts both hosts, on `127.0.0.1:9993` (IMAP), `9465` and `9587` (SMTP), with a certificate of that run only. See [getting started](getting-started.md).

## Sign-in without an app password

IMAP and submission also accept the access token of the organization's identity provider (`OAUTHBEARER`, `XOAUTH2`), for identities linked to the mailbox's owner: [identity providers](mail-user-page.md#identity-provider-openid-connect).
