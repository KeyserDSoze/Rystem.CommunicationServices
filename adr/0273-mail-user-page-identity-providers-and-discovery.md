# ADR 0273 — Page of mail users, identity provider sign-in and discovery

Status: accepted for specification 009 (schema 69).

## Context

Mail users could not manage their own app passwords, could not use their organization's sign-in and had to type every setting. They are not administrators, and on Azure the portal is closed to everyone but the operator's addresses.

## Decision

**A separate public surface.** The page, its API (`/api/user`) and the automatic settings are their own routes, their own NGINX edge and, where isolation matters, their own process (`HostRuntime__Profile=MailUser`). Its database login, `rystem_mail_user`, can only run functions that derive the organization and user from a session, a one-time code or a linked identity; it reads no table. The administration and public API edges forward none of its routes.

**No passwords for mail users.** They sign in with their organization's identity provider or with a one-time code (160 bits, 72 hours, single use) that an administrator creates and hands over. Nothing secret is emailed. A second factor is the identity provider's; a code has none. This avoids a second password store and a second enrolment and recovery process for people the platform never registered.

**OpenID Connect as a public client.** Authorization code with PKCE, state bound to the browser, nonce, RFC 9207 issuer check when sent. No client secret is stored. The issuer of a provider never changes, because links mean it.

**An identity opens only its owner's mailbox.** A link is (organization, provider, `sub`) to one user of that organization, and every use requires that the address belongs to that user. Linking by email happens only on web sign-in, when the organization turns it on and the provider says `email_verified`; mail-client tokens never create a link. Each new link is announced in the Inbox.

**An unlinked subject is not put in a URL.** It travels in a short-lived HttpOnly cookie, so a crafted link cannot make a user ask for somebody else's identifier to be linked.

**Provider addresses are hostile input.** HTTPS only, public addresses checked at connect time (the operator may name private hosts), no redirects or proxy, bounded sizes and times, cached keys with a limited refresh for unknown key IDs, asymmetric algorithms only. Tokens are validated with `Microsoft.IdentityModel.JsonWebTokens`.

**Tokens for mail programs** are JWT access tokens checked against the accepted audiences and the optional scope, up to 6144 bytes. A session ends at the token's expiry and is rechecked like a password session.

**Discovery names, it does not reveal.** Autoconfig and Autodiscover answer for any domain that has mailboxes, never for an account. SRV records name TLS ports only and are recommended, never required. SRV is a third record type that a DNS connection must be allowed to write.

## Differences from the plan

- No `ITenantTokenValidator` implementation library beyond the token handler; discovery and keys are read by the platform's own guarded client.
- Self-service is a separate page and API, not part of the REST API of 008 phase 6.
- No `autoconfig.` or `autodiscover.` host names per domain: they would need certificates for customer domains.

## Consequences

- The public process holds the content key, to write notices.
- A new runtime login must be provisioned even where the page stays off.
- Real identity providers and mail programs remain to be tried (009-P7).
