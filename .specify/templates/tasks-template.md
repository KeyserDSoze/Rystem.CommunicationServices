# Tasks: [FEATURE NAME]

**Input**: `specs/[###-feature-name]/spec.md` and `plan.md`
**Prerequisites**: Accepted behavior and decisions needed by the task are recorded.
**Tests**: TDD is mandatory for code changes. Verify existing tests for baseline behavior and record actual evidence for operational tasks.

## Format

`[ ] T### [P?] [US#] Description`

- `[P]` means independent work in separate files.
- Include exact paths and acceptance IDs.
- Keep tasks open until their verification evidence is recorded.

## Baseline and decisions

- [ ] T001 Record the existing test baseline without describing existing tests as a Red phase.
- [ ] T002 Resolve blocking product, security and operational decisions in `specs/questioni-aperte.md`.

## User Story 1 — [Title]

### Tests first

- [ ] T003 [P] [US1] Add a failing domain contract test in `tests/backend/...`.
- [ ] T004 [P] [US1] Add a failing API or integration test in `tests/backend/...`.

### Implementation

- [ ] T005 [US1] Implement the minimum domain behavior in `src/backend/Domains/...`.
- [ ] T006 [US1] Implement orchestration and persistence in `src/backend/Business/...` and `src/backend/Infrastructures/...`.
- [ ] T007 [US1] Implement the application boundary in `src/backend/Applications/...`.
- [ ] T008 [US1] Run relevant tests, refactor and record evidence in `specs/evidenze.md`.

## Cross-cutting verification

- [ ] T009 Verify tenant isolation, denied access and payload/secret redaction.
- [ ] T010 Update ADRs and user/operations documentation.
