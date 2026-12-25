# ADR 0265 — Messages in the portal and portal test messages

Status: accepted for specification 002 phase 5 (schema 56). Extends ADR 0261 and ADR 0255. ADR 0045 (status scoped to the API key) is unchanged.

## Context

An operator could not see what happened to a message without an API key and its ID, and could send one only with `curl`.

## Decision

**A test is an outbox message without a key.** `email_outbox.origin` is `api_key` or `portal_test`; only a test has no key. Claim, retry, signing, suppression, handoff and retention are those of API mail. The send fence checks the key and its grant for API mail, and the organization, sender and domain with their versions for a test. Rejected: a hidden API key per organization, which would be a credential nobody manages, visible in key lists and limits.

**The server writes the test.** Subject and text are fixed, so the portal cannot be used to send chosen content. At most ten in any hour for an organization, counted from stored tests, and each also uses the organization's 200 messages a minute. A refusal stores nothing. The audit records who sent which message, never the address.

**Read through three functions.** The tenant role reads the list, checks a sender and enqueues a test only through `SECURITY DEFINER` functions that check the current administrator; it gains no table privilege. Bodies are never selected.

**The portal follows its test without flooding.** It reads the message every 2 seconds for 30 seconds, then every 10, and stops after 5 minutes or at a final state. Accepted by the relay is never worded as delivered.

## Consequences

Tests are part of the organization's messages and retention. They are in English. The event timeline of 002-AC-27 is not shown: it waits for the event outbox of specification 003. A test proves neither an API key nor the public API address.
