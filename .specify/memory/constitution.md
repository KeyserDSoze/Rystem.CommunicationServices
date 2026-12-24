# Rystem Communication Services Constitution

## Principles

### I. Traceable scope and evidence
Specs in `specs/` define expected behavior, actors, acceptance criteria, open decisions and verification. Distinguish existing implementation from target behavior. A requirement is verified only by identifiable test or operational evidence tied to a revision and environment; documentation or a lab alone does not establish production readiness.

### II. Domain boundaries and portability
Keep the modular-monolith dependency direction: Domains depend on no application or infrastructure; Business orchestrates domain rules; Infrastructures implements ports; Applications hosts REST and composition. PostgreSQL remains the source of truth for transactional state. Keep storage, SMTP, DNS, identity, certificate and telemetry providers behind explicit boundaries. Preserve Docker/on-premises and Azure support while adding Kubernetes, AWS and Google Cloud in reviewed phases.

### III. Test first
For every new behavior or correction, write or extend the relevant xUnit or Playwright test first, observe the expected failure, then implement the smallest change and refactor. Use integration tests for persistence, MIME, transport and security boundaries where unit tests cannot establish the contract. Do not describe pre-existing tests as a Red phase.

### IV. Tenant isolation and secure defaults
Derive tenant identity from authenticated context; never trust a caller-supplied tenant ID as authorization. Deny by default for sender, domain, mailbox, transport, DNS and operator permissions. Preserve verified sender identity and current authorization at the durable handoff fence. Treat inbound mail and attachments as untrusted. Do not expose production default credentials.

### V. Privacy and secret handling
Do not log message payloads, attachment content, credentials, DKIM private keys, raw SMTP diagnostics or sensitive identifiers. Minimize status and webhook payloads. Define encryption, retention, deletion, backup and recovery controls for message content and secrets before enabling new storage paths.

### VI. Honest delivery and operational guarantees
Distinguish API acceptance, durable enqueue, transport acceptance and recipient delivery. Represent uncertain SMTP handoff explicitly and do not retry or switch transports in a way that can silently duplicate a message. Document limits, failure modes, ownership and evidence for each deployment target.

### VII. Synchronized specifications, ADRs and code
Work on `main`; consult `adr/`, `docs/` and `specs/` before significant changes. Update the relevant spec, plan, tasks, ADR and operational documentation with implementation. Feature tasks remain open until applicable tests pass and evidence is recorded. Do not close issues before green CI.

## Governance

Changes to these principles require a documented rationale and corresponding updates to `AGENTS.md` and affected plans. Exceptions require an explicit scope, reason and owner.

**Version** 1.0.0 · **Adopted** 2026-12-23
