# ADR 0054 — Positive loopback SMTP TLS and captured-wire verification

Status: accepted (#88, parent #5; coordinates #62).

The backend CI job runs an isolated Linux TLS lab after the ordinary backend tests. Generate a short-lived self-signed synthetic loopback certificate with IP SAN 127.0.0.1, install only its public certificate in the ephemeral runner trust store, export a temporary PKCS#12 for the server and remove the trust entry and files on exit. Never run this script on production or shared hosts. No trust bypass or changes to MailKit certificate validation.

The real transport sends a synthetic signed plain-text message over both mandatory STARTTLS and implicit TLS to an in-process deterministic loopback SMTP peer. The peer validates EHLO, TLS, exact envelope sender, both recipients, DATA and QUIT; captures DATA after reversing SMTP dot transparency. Assert Accepted and byte-for-byte equality to original signed MIME. Export only synthetic captured bytes and public DKIM DNS fixture, no private keys in artifacts. Independently validate the received bytes using python3-dkim and a local DNS callback; require both fixtures and reject modified subject/body and absent DNS key. Outside the lab the positive tests do not contact any relay. CI cannot pass the lab if either fixture is missing.

This is deterministic protocol/cryptographic interoperability evidence, not acceptance of an actual Postfix or Mailpit deployment. No real recipient traffic, host wiring, DNS provisioning or external transport guarantee. No schema change. Further acceptance must test relay configuration and trust, unauthorized relay denial, sender/lease/signing handoff, DSN and actual deployment. CI tracked in #88.
