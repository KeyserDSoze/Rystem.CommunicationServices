# ADR 0259 — Send readiness is computed on the server from state and evidence

Status: accepted for 012-FR-018–020 (schema 46). Extends ADR 0254, ADR 0255 and ADR 0258.

## Context

An administrator could not tell whether the organization can send. The answer depends on proofs that expire, on the queue and on workers, partly in tables that no runtime role may read, and split processes do not expose their flags.

## Decision

**One read model.** `GET /api/admin/email/readiness` answers for the signed-in organization with stable check codes, each `ok`, `attention` or `blocked`, computed by `SendReadinessService`. The portal only presents them.

**Facts through one function.** `rystem_readiness` is `SECURITY DEFINER`, executable only by the tenant role, and returns flags, times, a queue count capped at the enqueue capacity and one sender address. It answers only for the current tenant scope and an enabled administrator of an active organization with a current session version. The tenant role gets no new table grant, and no recipient, subject or body is returned. Its conditions for a usable domain, DKIM key, sender and grant repeat those of the send fence and DKIM signing; a change to those has to change this function too.

**Evidence over flags.** Worker health is inferred from data: proofs about to lapse, old queued messages, content past retention, and a message the relay accepted recently. A disabled worker is reported only by a combined host, which would run it itself.

**No promise.** `ready` means the prerequisites are in place and the relay accepted a message in the last seven days. It says nothing about delivery or inbox placement.

**Public address.** The example request uses the optional `Portal:PublicApiBaseUrl`; a value that is not a plain HTTPS base stops startup. The example carries a key placeholder, never a key.

## Consequences

The offline upgrade needs one new grant to the tenant role, and startup refuses a tenant role without it. Specification 002 added the `transport` check ([ADR 0261](0261-relay-delivery-units.md)); its sender DNS checks join with its phase 7.
