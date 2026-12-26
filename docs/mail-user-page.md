# Page of mail users, identity provider sign-in and automatic settings

For the people who own a mailbox, not for administrators. Design: [specification 009](../specs/009-imap-submission-auth/spec.md), [ADR 0273](../adr/0273-mail-user-page-identity-providers-and-discovery.md).

**Tested with a stand-in identity provider only.** No real provider (Entra ID, Google, Keycloak), no desktop or phone mail program and no public deployment has been tried.

## For a mail user

Open the address your administrator gives you, ending in `/user`, and enter your email address. Then either:

- **Sign in with your organization**, if it has set this up. Your organization's own rules apply, second factor included.
- **Enter the one-time code** your administrator gave you. It works once, within 72 hours.

On the page you see the settings for your mail program (server names, ports, encryption), create an app password for each device (shown once; at most 20 in use and 20 new ones a day) and revoke the ones you no longer use. Every new password and every new way into your mailbox is told by a message in your Inbox. The page signs you out after 15 minutes without use and after one hour at the latest. It is in English and Italian.

## For an organization administrator

### One-time codes

In **Mailbox users**, open **Sign-in** for a person and choose **Create one-time code**. Hand the code to that person over a channel you trust: whoever has it can sign in as them and read their mail. A new code ends the earlier one and the sessions it opened; app passwords already created with it stay until revoked. Codes are never sent by email. A code sign-in has no second factor.

### Identity provider (OpenID Connect)

In **Mailbox users**, open **Sign-in with your organization**. At your provider, register one application as a **public client** (authorization code with PKCE, no client secret) with the redirect address shown there. Then enter:

| Field | Meaning |
|---|---|
| Issuer | The provider's `https` issuer address. It cannot be changed afterwards. |
| Client ID | The application of the page. Without it nobody signs in on the page with this provider. |
| Accepted audiences | The `aud` values of access tokens that mail programs may present. Empty refuses token sign-in. |
| Required scope | The access token must contain it. Required when the client ID is also an accepted audience, so that the page's own ID token cannot sign a mail program in; otherwise optional. |
| Signature algorithms | RS, PS and ES families; `RS256` by default. |
| Link by verified email | See below. Off by default. |

An organization has at most three providers. **Check** reads the provider's published configuration.

Endpoints must be `https` on public addresses. Redirects are refused and answers are limited. A provider on a private address is reached only if the operator names its host.

### Which mailbox an identity opens

An identity is the pair of provider and `sub` (subject). It opens a mailbox only if it is **linked** to the user who owns that address, in your organization:

- an administrator links it (**Sign-in** of the user, then the subject; a user who is not linked yet sees their identifier on the page), or
- with **Link by verified email**, the first sign-in **on the page** links it to the user with the same address when the provider says `email_verified`. Turn this on only if you control which addresses your provider marks as verified.

Mail programs sign in only with identities that are already linked. An identity an administrator unlinked is not linked again by its address: only an administrator can link it back.

**Do not turn on linking by email for a provider of personal accounts.** Such a provider may still call an address verified after it has changed hands.

With Microsoft Entra ID the `sub` differs per application, so use one application registration for both the page and the tokens of mail programs.

### Mail programs with tokens

IMAP and submission accept `OAUTHBEARER` and `XOAUTH2` with an access token of your provider, as a JWT of at most 6144 bytes. The session ends when the token expires. Unlinking, disabling the provider, the user or the mailbox stops it within 60 seconds. Many mail programs offer this only for providers built into them; with other providers use app passwords.

## Automatic settings of mail programs

Once a domain has mailboxes, its DNS setup lists optional **SRV** records ([RFC 6186](https://www.rfc-editor.org/rfc/rfc6186), [RFC 8314](https://www.rfc-editor.org/rfc/rfc8314)); only TLS ports are named:

| Name | Value |
|---|---|
| `_imaps._tcp.<domain>` | `0 1 993 <IMAP server>` |
| `_submissions._tcp.<domain>` | `0 1 465 <sending server>` |
| `_submission._tcp.<domain>` | `0 1 587 <sending server>` |
| `_autodiscover._tcp.<domain>` | `0 0 443 <page host>`, when the page is on port 443 |

The platform can write them through a [DNS provider connection](dns-providers.md) that allows SRV records. Connections made before this version allow TXT and MX only: connect the zone again to add SRV.

The page host also answers, without sign-in, only for domains with mailboxes:

| Request | For |
|---|---|
| `GET /mail/config-v1.1.xml?emailaddress=…` and `/.well-known/autoconfig/mail/config-v1.1.xml` | Thunderbird's format |
| `POST /autodiscover/autodiscover.xml` | Outlook's format |

The platform does not create `autoconfig.<domain>` or `autodiscover.<domain>`, and it has no certificate for your domains. Thunderbird looks on those names or on the domain's own web site, so it finds the settings only if you forward one of them to the page host with your own certificate. Whether a given program uses SRV records is its own choice. Typing the settings by hand always works.

**Certificates:** the IMAP and sending server names and the page host each need a trusted certificate that covers them. Customer domains need none unless they forward the automatic settings.

## For the operator

The page is off unless configured. It is meant to be public while the administration portal is not.

| Setting | Meaning |
|---|---|
| `MailUser__Enabled` | Serves `/api/user` and the automatic settings. |
| `MailUser__PublicUrl` | The page's `https` origin. The portal needs it too, for one-time codes and the redirect address. |
| `MailUser__TrustedProxyAddress` | The page's edge, whose `X-Forwarded-For` is believed. Required when the page runs separately. |
| `ConnectionStrings__PostgresMailUser` | Login `rystem_mail_user`: functions of the page only, no table. |
| `ContentStorage__*` | As the mail hosts: the Inbox notices are written here. |
| `MailPlatform__ImapHostName`, `MailPlatform__SubmissionHostName` | Names shown and published. |
| `MailIdentity__AllowedPrivateHosts__0` … | Identity provider hosts on private addresses (portal, page and mail hosts). |

Run it in one of two ways:

- **Separately** (recommended): `HostRuntime__Profile=MailUser` with `Administration__Enabled=false` and backend TLS. The process has no administration routes and no other database capability. The [Azure installation](azure-install.md#page-of-mail-users) does this.
- **In the application** beside the portal, with `MailUser__Enabled=true`.

In both cases publish it through its own edge, `deploy/nginx/user-nginx.conf` with `user-proxy.conf`, which admits only the routes of mail users. The administration edge and the public API edge forward none of them. `tools/containers/run-user-edge-smoke.sh` checks this separation.

`python3 tools/e2e/stack.py up` starts the page on its own port with a synthetic identity provider.

## Limits

- No passwords and no platform second factor for mail users: the second factor is the identity provider's. One-time codes have none.
- The provider application is a public client; the code is protected by PKCE, not by a client secret.
- The page holds the content key, because it writes notices into mailboxes.
- Attempts are throttled per client address (10 in 15 minutes for one account, 100 in all), apart from mail sign-ins. There is no limit for one account across addresses: nothing can be guessed here, and it would let strangers keep its owner out.
- The public edge holds 64 connections at once, 8 per address: it is a guard against floods, not protection against a distributed attack.
