# ADR 0260 — One disposable local stack for trying the portal and for the end-to-end test

Status: accepted for 012-FR-025 and 012-US-08 (specification 012 Phases 2 and 10).

## Context

The portal had only been tested against intercepted responses, and trying it needed a hand-built deployment. The plan first described a `Testing` application with the owner connection, extended later for sending.

## Decision

`deploy/compose.e2e.yml`, driven by `tools/e2e/stack.py`, is the single local stack, used both by people and by the end-to-end test.

- The application runs in **`Production`**: offline initialization, one restricted database role per capability, mandatory second factor and public-suffix admission. A missing grant or setting fails here instead of in a deployment.
- The portal and the public API go through the reviewed NGINX configurations. Only the host name is rewritten, to `rystem.localhost`, so that HSTS does not stick to `localhost`.
- Every secret and certificate is generated per run, kept in a private folder and deleted with the stack. Nothing enters a trust store: clients get the run's CA, the test browser only the edge key.
- Ports listen on loopback; the network has no masquerading, so no mail can leave. DNS answers come from `tools/e2e/dns_stub.py`, mail goes to Mailpit with STARTTLS and authentication.
- Role grants are files in `deploy/database/roles/`, applied by `provision.sh` (007 T006–T007, password authentication only). A test keeps them sufficient for the capability guards.

## Consequences

- Grants are now written in two places, the files and `docs/database-runtime.md`; a change must update both.
- It is not a deployment: one host, one combined process, synthetic DNS and relay. The 007 development stack and Entra token provisioning remain to be done.
- The browser run is Chromium only and takes its second-factor codes from the key shown by the portal.
