# ADR 0268 — Direct-MX delivery

Status: accepted for specification 002 phases 6, 9 and 10 and the parts of phase 7 that direct delivery needs (schema 61). Follows ADR 0252 and ADR 0267.

## Context

The product owner asked for the mail server now (ADR 0267). Relay delivery already worked through delivery units (ADR 0261). Direct delivery adds DNS-derived destinations, sessions with servers nobody configured, and a sending reputation to protect.

## Decision

**A separate process for port 25.** `MailHost` in the `delivery` role claims direct units; the web application keeps dispatching relays and never claims direct ones, so existing installations work unchanged without it. A host may also be given the relay kinds, and then uses the same relay transport as the web application.

**Its own database login.** `rystem_delivery` has the delivery functions plus reservation, heartbeat and preflight; DKIM signing uses the existing signing login. The web dispatcher cannot reserve sending addresses or record checks.

**The database decides whether a direct unit may leave.** Enabled platform, allowed and unpaused organization, ready sender domain, checked address, limits, warm-up and cool-down are evaluated by the reservation and again at the handoff fence. A unit that must wait gives its attempt back and keeps a reason the portal explains. Submission is refused with `sender_domain_not_ready` when the domain is not ready.

**One unit per recipient, one attempt per reservation.** MX records in preference order with implicit and null MX, bounded hosts and addresses, only public addresses that are not the platform's own. Once the handoff fence passed, no other host is tried; a transfer without a final reply is `uncertain`.

**Opportunistic TLS, recorded.** Any certificate is accepted and the level stored (`none`, `unverified`, `verified`). A failed `STARTTLS` is followed by one session in clear text; data injected before TLS is refused. No revocation check.

**Readiness is observed, not assumed.** The DNS refresh worker of the web application checks each sender domain of organizations allowed to send directly. The delivery host checks its addresses. Both expire after 24 hours; anything inconclusive does not pass.

**Lab settings cannot reach production.** Private destinations and another port are refused at startup outside `Testing` and `Development`.

**Differences from the plan.** No `RelayDeliveryTransport`: relays reuse `MailKitEmailTransport`, which refuses direct requests. No pool entities: every enabled address is the shared pool, and dedicated pools stay later work. Limits, preflights and addresses are in one migration and one platform store instead of separate pool, preflight and limiter classes.

## Consequences

Schema 61; upgrades are offline and leave direct delivery off. Deployments must provision `rystem_delivery` even without a delivery host, because `provision.sh` covers every role file.

Open: the bounce host check needs a listener the platform does not have until specification 004, so direct delivery cannot be enabled in production with this platform alone. Delivery events wait for the mail event outbox of specification 003. Aligned return paths for relays, bounce processing, unsubscribe, MTA-STS, DANE, delivery-host metrics, Azure packaging and Azure database authentication of the host are not built.
