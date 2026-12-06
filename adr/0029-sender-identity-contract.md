# ADR 0029 — Managed sender identity contract

Status: accepted for the domain contract (#63, parent #27).

A managed sender address is one bare mailbox: ASCII dot-atom local part (1–64 octets), normalized DNS domain (IDNA ASCII, lowercase), maximum 254 octets in canonical form. Preserve local-part case; do not strip plus tags or dots, accept display names, quoted strings, comments, domain literals, whitespace, address lists or SMTPUTF8 local parts. This is a conservative MVP subset, not a general RFC mailbox parser. Bind the exact domain, not a parent or sibling domain.

A sender carries immutable tenant, sender and domain identifiers. Creation and current eligibility require active tenant, enabled sender, matching tenant/domain UUIDs, claimed/enabled/currently verified domain, unexpired proof and current DomainAdmissionPolicy; legacy policy-blocked claims fail closed. Use trusted server-side state and database time. The existing domain read model represents only non-retired registrations; persistence must explicitly exclude retired rows.

This pure domain contract is not authentication, a persistence boundary or permission to send. Future #27 persistence must read/lock the tenant and actor and current domain within the same transaction, enforce composite foreign keys, uniqueness and bounds, audit mutations, and prevent rebinding to a replacement domain. Groups, API-key grants (#28), current signing and durable SMTP handoff (#62/#5) remain separate. No runtime registration or public endpoint in this change. Local-part case is intentionally preserved; uniqueness must use ordinal/case-sensitive semantics, not provider-specific alias rules.

Unit coverage: normalization, wire-size limits, invalid inputs, exact binding, tenant/domain mismatch, proof expiry boundary, disabled/claimed/policy state and replacement domain ID. CI evidence is tracked in #63.
