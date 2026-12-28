# Tasks: .NET client SDK

[Specification](spec.md) · [Plan](plan.md)

Not part of the MVP. Phases 1–6 were implemented on 2026-12-28 as 0.1.0 (#293), each test first, with evidence in `specs/evidenze.md`. The retry loop of T011 lives in `ServiceTransport.cs`, the wire types of T007 in `RequestJson.cs` and `ResponseJson.cs`, and the fault tests of T010 in `HostFaultTests.cs`. The CI step of T014 has not run yet.

## Phase 1 — Skeleton

- [ ] T001 Record the solution test baseline in `specs/evidenze.md` (not a Red phase). Only the build baseline was recorded: the existing tests were not run.
- [x] T002 Create `tests/sdk/Client.Tests/Client.Tests.csproj` with a failing public API snapshot test and a test that the library references no server project (010-FR-013).
- [x] T003 Create `src/sdk/Rystem.CommunicationServices.Client/Rystem.CommunicationServices.Client.csproj` (`net10.0`) and add both projects to `Rystem.CommunicationServices.slnx`; check `deploy/Dockerfile` publishing is unaffected.

## Phase 2 — Send and status [US1]

### Tests first

- [x] T004 [US1] Add `tests/sdk/Client.Tests/RequestTests.cs`: route, headers, JSON for all MVP fields including the template form and the inline/template exclusivity (010-FR-014), HTTPS only, no redirects, redaction (010-FR-001, 010-FR-002).
- [x] T005 [US1] Add `ResponseTests.cs`: receipts, states, failures, every error status and code including the template codes and `variable`, unknown values, empty and non-JSON bodies, size bound (010-FR-006).
- [x] T006 [US1] Add `HostContractTests.cs` against the real host with PostgreSQL, including a comparison of wire types with `email-v1.json` (001-FR-024).

### Implementation

- [x] T007 [US1] Add `RystemClientOptions.cs`, `Messages.cs`, `Json.cs` and `Errors.cs`.
- [x] T008 [US1] Add `RystemEmailClient.cs` and `ServiceCollectionExtensions.cs` (010-FR-011).

## Phase 3 — Safe retries [US2]

- [x] T009 [US2] Add failing `tests/sdk/Client.Tests/RetryTests.cs` with a fake clock: retryable and final statuses, `Retry-After`, attempts, deadline, cancellation, identical key and body, `MayHaveBeenAccepted` (010-FR-003–007).
- [x] T010 [US2] Add failing fault-injection tests in `HostContractTests.cs`: response lost after commit yields one message.
- [x] T011 [US2] Add `IdempotencyKey.cs` and `RetryPolicy.cs` and use them in `RystemEmailClient.cs`.

## Phase 4 — Package and first release [US5]

- [x] T012 [US5] Add failing `tools/sdk/check-package.sh`: pack, inspect contents, install from a local feed, compile and run the README sample (010-SC-006).
- [x] T013 [US5] Add package metadata, SourceLink, symbols, XML documentation and `src/sdk/Rystem.CommunicationServices.Client/README.md`; write `docs/dotnet-sdk.md` including `uncertain`, key reuse horizon and key rotation.
- [x] T014 [US5] Run the package check in `.github/workflows/ci.yml` (tag-only triggers unchanged); record evidence.

## Phase 5 — Uploads and attachments [US3]

Requires the feature 001 staged upload and attachment send (001 phases 8–13).

- [x] T015 [US3] Add failing `tests/sdk/Client.Tests/UploadTests.cs`: headers, file name encoding, digest, streaming, single-use stream refused, changed file detected, derived keys, concurrency, cancellation (010-FR-008, 010-FR-009).
- [x] T016 [US3] Add failing `AttachmentHostTests.cs`: send with files, restart mid-operation gives one message, scanner and limit errors with position, one re-upload on `upload_unavailable`, memory bound (010-SC-004).
- [x] T017 [US3] Add `Uploads.cs` and `Attachments.cs` and integrate them in `RystemEmailClient.cs`.
- [x] T018 [US3] Update the README, `docs/dotnet-sdk.md` and the public API snapshot; record evidence.

## Phase 6 — Webhook verification [US4]

Format, envelope and test vector: feature 003 [webhook request format](../003-events-webhooks/spec.md#webhook-request-format). If it changes before feature 003 ships, update these tests first.

- [x] T019 [US4] Add failing `tests/sdk/Client.Tests/WebhookTests.cs` using the feature 003 vector plus tamper, staleness, repeated headers, `id` mismatch, rotation and unknown type (010-FR-010).
- [x] T020 [US4] Add `Webhooks.cs`; update the public API snapshot.
- [x] T021 [US4] Document raw-body capture in ASP.NET Core and event ID deduplication in `docs/dotnet-sdk.md`; record evidence.

## Phase 7 — Independent review (2026-12-28)

Each finding test first; evidence in `specs/evidenze.md`.

- [x] T022 [US2] `PipelineTests.cs`: resilience handlers removed from the client, pipeline exceptions wrapped with key and doubt, resent bodies read again and kept in doubt.
- [x] T023 [US1] Write the message to bytes before the first wait; rename the upload reads and deletes; number the error codes; correct what `MayHaveBeenAccepted` says.
- [x] T024 [US3] Share at most four upload places per client, wait longer after the edge's 429, send international domains in ASCII form.
- [x] T025 [US1] Follow no redirect with any reachable handler (`RedirectTests.cs`); refuse a second registration.
- [x] T026 [US5] Pack without build paths; compile and run the webhook sample with a bounded body.
- [x] T027 [US3] Follow the server's new upload limits: codes `upload_concurrency_limit` and `upload_too_slow`, two uploads and two sends with files at once, longer waits for a place, one more try when slow or full (`UploadTests.cs`, `UploadLimitHostTests.cs` against the real service).

## Deferred

The mailbox API client gets its own stories and tasks after feature 008 publishes its API.

## External acceptance (needs real infrastructure; do not close from local labs)

- [ ] T030 Send through a deployed service behind its real edge with the packaged SDK, including throttling and, after phase 5, a maximum-size attachment set.
- [ ] T031 Receive and verify real webhooks from a deployed service (after phase 6).
- [ ] T032 With product owner authorization, reserve the package ID, decide license and signing, and publish to NuGet; record the published version.
