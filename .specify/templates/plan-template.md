# Implementation Plan: [FEATURE]

**Branch**: `main` | **Feature Directory**: `specs/[###-feature-name]` | **Date**: [YYYY-MM-DD] | **Spec**: `specs/[###-feature-name]/spec.md`

## Summary

[Requirement summary and intended technical approach.]

## Technical Context

**Language/Version**: [.NET SDK and language version]
**Primary Dependencies**: [Relevant packages and external providers]
**Storage**: [PostgreSQL, object storage, other]
**Testing**: [xUnit, integration tests, Playwright as applicable]
**Target Platform**: [Linux/container/cloud targets]
**Project Type**: [Modular monolith, web API, workers, frontend]
**Performance/Scale**: [Measured target or NEEDS CLARIFICATION]
**Constraints**: [Security, compatibility, size, retention, operational constraints]

## Constitution Check

- [ ] Domain boundaries are preserved.
- [ ] TDD and appropriate integration coverage are planned.
- [ ] Tenant isolation and deny-by-default behavior are covered.
- [ ] Payload/secret privacy and retention are addressed.
- [ ] Uncertain outcomes, retries and deployment evidence are explicit.
- [ ] Relevant specs, ADRs and docs are synchronized.

## Design and Research

[Record decisions, rejected alternatives, schema changes, migration compatibility and unresolved questions. Do not invent infrastructure guarantees.]

## Project Structure

```text
src/backend/Domains/...
src/backend/Business/...
src/backend/Infrastructures/...
src/backend/Applications/...
tests/backend/Domains.Tests/...
tests/backend/Business.Tests/...
tests/backend/Infrastructures.Tests/...
tests/backend/Applications.Tests/...
```

**Structure Decision**: [List exact paths for this feature.]

## Risks and Rollback

[Data migration, external side effects, compatibility, rollback and recovery.]

## Complexity Tracking

| Exception | Reason | Simpler alternative rejected because |
|---|---|---|
