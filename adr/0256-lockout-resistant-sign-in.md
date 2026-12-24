# ADR 0256 — Lockout-resistant sign-in: known browsers and one trusted admin proxy

Status: accepted for 012-FR-001–004 (schema 43). Changes ADR 0004, ADR 0005 and ADR 0164.

## Context

Every bootstrap sign-in shared one bucket of five attempts a minute, reserved before the password was checked, so anyone who could reach the portal could keep the platform administrator out. The admin edge blanked the forwarding header, so all portal users also shared one source bucket.

## Decision

- A successful sign-in makes the browser *known* for that account: a random 32-byte token in the cookie `__Host-rystem-device` (`Secure`, `HttpOnly`, `SameSite=Strict`, 90 days). `admin_devices` stores only SHA-256 digests, at most 10 per account, and only two `SECURITY DEFINER` functions read or write it. The token rotates at every sign-in.
- A browser used for several accounts holds one token for each (at most five, newest first, in the one cookie). Each token is bound to one account.
- A request with a valid token for the named account is limited only by that token: five a minute. Other requests reserve, in this order and stopping at the first refusal:

| Named account | Buckets (limit per minute) |
|---|---|
| Exists | client (20), account and client (5), account (20) |
| Unknown or disabled | client (20), name and client (5), name (20) |

- Unknown names have their own per-name buckets instead of one per client. A single shared bucket would answer 429 for unknown names while an existing account still answered 401, which reveals which names exist. Unknown names never use an account's budget.
- The client is the SHA-256 of the address, with IPv6 reduced to its /64.
- A database trigger forgets every known browser when an account's password changes or the account is disabled, whichever path made the change. After a password change from the portal, the browser that made it is remembered again.
- The client address is the direct peer. `Administration:TrustedProxyAddress` names one proxy address (the rule of `EmailPublicApi:TrustedProxyAddress`): only an HTTPS request from it may supply one canonical `X-Forwarded-For`, and a request from it without that is refused with 400. The admin NGINX overwrites the header with its own peer.

## Consequences

- The account limit can still be exhausted by several client addresses, which delays sign-in from a new browser for up to a minute at a time. Known browsers and offline recovery (ADR 0257) remain.
- Without the proxy setting all portal users share the proxy's client bucket; known browsers are unaffected.
- A second NAT or load balancer in front of the admin NGINX makes its address the client address. Set the chain up so that NGINX sees real clients, or accept the shared bucket.
- A stolen known-browser cookie gives only its own budget of five guesses a minute, and no access.
