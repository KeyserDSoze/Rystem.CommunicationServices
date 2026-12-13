# Delivery status notifications (internal)

The #94 parser accepts only a bounded, strict subset of the RFC 3464 message/delivery-status machine part, already extracted by a future trusted adapter. It does not accept arbitrary mail, infer recipient identity from human-readable text or trust an email header. The trusted adapter must independently verify provenance, original tenant/message/recipient correlation and the reported outcome before invoking TrustedDsnApplication. The current SMTP transport does not provide that acquisition or return-path mechanism.

Only failed 5.1.1 is eligible for hard recipient suppression; delayed 4.x is temporary. Other valid outcomes are ignored. Invalid or ambiguous report rejects the entire application before writes. A valid report can still have denied records if outbox state or retention does not permit correlation; do not treat that as a successful acknowledgement. Duplicate processing is monotonic. Do not log addresses or raw DSN content. Unsupported encodings/folding, forwarding/alias ambiguity and unverified evidence need quarantine or review, not automatic suppression. No public endpoint. See ADR 0060.

Update (#95): schema 36 persists opaque feedback token atomically at confirmed handoff. Restricted terminal envelope lookup expires at 30 days and retention erases token. Token alone never proves provenance; actual ENVID/return path and trusted relay adapter remain pending.

Update (#96): optional `EmailSmtp__DsnReturnPath` (canonical operator-controlled mailbox) enables mandatory negotiated DSN mode, ENVID=durable lowercase UUID N, RET=HDRS, NOTIFY=FAILURE,DELAY. Signed From/To unchanged. Missing token/capability denies transport; no fallback. Do not enable until return-path routing and independently verified feedback collection are provisioned; ENVID is not authentication.

Update (#97): bounded multipart/report extraction, exact ENVID and independently attested recipient/action/status matching before lookup, then original recipient verification and monotonic bounce application. Internal evidence contract only, not a provenance verifier. Missing correlation and denied writes are not acknowledged as success. Actual authenticated collector and quarantine/retry policy remain pending.

Update (#98): internal HMAC-SHA256 v1 attestation frame binds configured collector, short issuance freshness, exact ENVID/outcomes and raw MIME; verifier runs before parsing or database access. See ADR 0064 for byte format. Collector must independently attest relay-owned evidence; possession of token or DSN syntax is insufficient. No live collector or durable acknowledgement yet.

Update (#99): optional Linux Unix socket dsn.sock in operator-owned mode-0700 directory, socket mode 0600, same service UID, no HTTP/network listener. Send uint32 little-endian frame length, exact #98 bytes, half-close write; one response byte 0 rejected / 1 applied / 2 retry. EOF/timeout is not success. Collector must retain source evidence and implement bounded retry/quarantine; no live collector yet. See ADR 0065.

Update (#100): positive hosted Linux socket acceptance with real PostgreSQL fenced handoff/completion and synthetic authenticated collector frames. Tests early retry, bad/mismatching evidence, hard promotion, replay, tenant isolation, suppression of new/queued messages and expired correlation. Actual relay evidence derivation and durable collector queue remain pending.

Update (#102): reusable producer checks independent relay evidence against bounded DSN before creating v1 HMAC packet; private socket client sends one frame and accepts only exact acknowledgement plus EOF. No automatic retry or provenance inference. Caller retains evidence until confirmed; durable spool and actual Postfix source remain pending.

Update (#103): narrow Postfix postcat envelope and bounce/defer log snapshot parser requires independently verified instance/queue/generation binding, configured return path, unchanged exact recipients and structured status. No evidence from DSN headers or human diagnostics. Protected capture, version-specific lab validation and durable spool remain pending. See ADR 0069.

Update (#104): isolated real Postfix deferred snapshot acceptance uses local retry 4.2.0 and actual queue/defer records, plus synthetic matching DSN. No live production capture or real delay DSN delivery; permanent-bounce provenance remains pending.

Update (#105): private Linux spool retains authenticated frames, verifies freshness at enqueue/send, consumes attempt before delivery, at most three attempts, strict applied-only removal, quarantines rejected/expired/exhausted or partial publication. Capacity includes quarantine; no auto re-attestation. Local process-restart recovery only, not guaranteed power-loss durability. See ADR 0071.

Lab correction (#104, ADR 0073): local loopback SMTP failure sink replaces retry transport to defer only after accepted submission; structured modern log configuration, no production transport change.

Native Postfix log correction (#104): unspaced name=value, exact original_recipient or explicit matching DSN ORCPT with independently verified exact envelope pair. Conflicts and case differences rejected. See ADR 0075.

Update (#106): actual permanent DSN lab capture after deferred acceptance, with controlled loopback failure and independently observed original queue outcome. Production parser/attestation tested against actual Maildir DSN normalized to CRLF. No production capture or arbitrary remote hard-bounce trust.

Lab correction (#106): native Original-Recipient ORCPT serialization with or without one space after semicolon is verified without relaxing address identity or uniqueness; require exact notification queue delivery log. Production parser already supports both forms. See ADR 0077.

Update (#106, ADR 0078): allow an outer multipart/report 8bit identity declaration only when complete wire is still strictly ASCII/CRLF within existing bounds; machine part remains default/explicit 7bit. No transfer decoding or provenance change. Real lab MIME structural diagnostics added; actual extractor rejection cause remains to be confirmed by CI.

Update (#107): DsnCollectorPipeline composes independent evidence or protected snapshot input, matching HMAC producer/verifier, exclusive bounded spool and fixed local delivery. Stored is not applied; retain source records for recovery, no automatic re-attestation or deletion. Real socket restart/retry integration with stub stores; actual production source and scheduling remain pending. See ADR 0079.

Update (#108, ADR 0080): explicit cancellable collector delivery pump, fixed 1–30 second delay after each cycle, exclusive delivery ownership and fail-stop spool errors. No automatic re-attestation, daemon or production capture.

Update (#109, ADR 0081): standalone Linux delivery-only host, private raw 32-byte credential and explicit nonsecret arguments, exclusive spool ownership, signal cancellation and redacted failures. No source acquisition or production registration.

Update (#110, ADR 0082): backend CI runs actual built Linux collector apphost with disposable private configuration, checks process exclusion, SIGINT/SIGTERM, restart, quarantine retention and fail-closed redacted faults. No production source capture or deployment claim.

Update (#111, ADR 0083): actual independently verified lab permanent DSN traverses persistent spool and standalone collector to real authenticated socket; hold stub persistence before ack to assert retention, then verify scoped hard outcome and applied-only removal. No production capture or PostgreSQL end-to-end claim.

Update (#112, ADR 0084): separate actual lab DSN scenario uses standalone collector and hosted restricted PostgreSQL intake, scoped hard promotion, replay and suppression/tenant checks. Test-owner bridge binds the independent lab token to an isolated fenced outbox row; not original database-to-SMTP linkage or production capture.

Update (#113, ADR 0085): separate native fenced ENVID scenario uses actual MailKit DSN submission on a fresh isolated relay, exact independent token/queue snapshot binding, real hard DSN through standalone collector to PostgreSQL without rewriting feedback_token. Test-owned signature and exclusive lab queue, not production capture or current-key signer acceptance.

Update (#114, ADR 0086): private bounded original-generation consistency ledger retains independently supplied identity, expected ENVID and SHA-256 of exact validated envelope; immutable bindings, collision denial, restart verification and fail-stop incomplete publication. No automatic eviction, provenance inference or production capture.

Update (#115, ADR 0087): new version-2 immutable generation bindings retain exact validated original envelope bytes in the same private file as identity, ENVID and digest. Reopening validates canonical header, digest and strict envelope; explicit retrieval returns caller-owned bytes. Legacy v1 remains digest-only, no automatic upgrade. Sensitive envelope custody and retention remain operator responsibilities.

Update (#116, ADR 0088): immutable private structured outcome snapshots linked to retained original generation, ENVID and envelope digest, one per defer/bounce kind. Exact duplicates are idempotent; conflicts, orphans and incomplete records fail closed. Native lab retains actual defer evidence. Permanent structured bounce acquisition and production provenance remain separate.

Update (#117, ADR 0089): up to three explicit contiguous immutable capture slots per generation/outcome kind. Legacy slot zero API and version-1 outcome format remain unchanged. Version-2 additional slots bind slot identity, reject replay and replacement; missing prior slots or duplicate payload digests fail closed. No chronological/provenance inference, automatic selection or retention.

Update (#118, ADR 0090): explicit offline HoldIncomplete selects exactly one canonical generation/slot temporary file under exclusive ledger ownership, validates all other state, then retains uncertain bytes by same-directory no-replacement rename to .held. Normal startup does not recover automatically. Held targets cannot be republished, and held files never count as valid evidence. Unknown or corrupt committed state remains fail-stop; no automatic deletion or provenance inference.

Update (#119, ADR 0091): explicit offline HoldIncompleteBatch accepts up to 16 unique generation/slot selections, verifies all other committed state and selected source/destination state before moves. Already-held selections support retry; unknown, missing, conflicting or unselected partials fail closed. Each rename is independent, not a multi-file transaction. No promotion or deletion.

Update (#120, ADR 0092): explicit offline Inspect validates all committed state under exclusive ownership and reports binding/outcome counts, committed logical bytes and canonical uncertain generation/slot selectors, state and size. No token, queue ID, payload or digest in the inventory; generation selectors remain private. Canonical temporary/held conflicts are visible, ordinary startup still fails on temporary state. No evidence changes or automatic recovery/retention.

Update (#121, ADR 0093): separate Linux `PostfixLedgerAdmin` executable, offline under the existing exclusive ledger lock. `inspect <absolute-directory> <return-path>` returns aggregate JSON; append `--private-selectors` only on a private operator terminal. `hold <absolute-directory> <return-path> <selector>` and `hold-batch <absolute-directory> <return-path> <selector>...` accept canonical lowercase generation UUID without hyphens followed by `:binding` or `:bounce:0` / `:defer:0` (slots 0–2). Batch maximum 16. Output is a moved-file count, failures use a fixed diagnostic and exit 1. No deletion, automatic repair, promotion or privilege escalation. Stop other owners first; protect output and process arguments. CI exercises the built executable with synthetic private files.

Update (#122, ADR 0094): offline retention-plan dry-run takes up to 16 explicit independently verified whole-generation closure timestamps (`generationN@yyyy-MM-ddTHH:mm:ssZ`), applies a minimum 30-day hold after closure, and reports aggregate eligibility/reasons and candidate logical bytes. No file-time or DSN-derived age, no deletion/retirement/reuse. Unknown and legacy bindings are excluded; any uncertain temporary/held state conservatively blocks all current candidates. The operator must independently verify terminal status, absence of pending delivery/feedback and applicable legal holds. Eligible means candidate for further review, not permission to delete.

Update (#123, ADR 0095): explicit offline `archive-copy <absolute-ledger> <return-path> <absolute-archive> <generationN@UTC-closure>` copies one eligible generation into a distinct private non-nested directory. Canonical binary archive contains exact committed binding/outcome bytes, asserted closure time and SHA-256 trailer; flush and no-replacement rename, exact retry only, incomplete target refused. Source retained unchanged; no restore, deletion, retirement or capacity reclamation. Archive contains sensitive metadata: trusted custody, independent backup/verification and retention policy required.

Update (#124, ADR 0096): `archive-verify <absolute-archive> <return-path> <generationN>` validates a bounded canonical archive independently of its source ledger, including outer digest, original envelope/token/digest, outcome record headers and strict parser, canonical ordered contiguous slots and duplicate denial. Aggregate-only output. No extraction, mutation, restore, deletion or proof of provenance/closure.

Update (#125, ADR 0097): explicit offline `archive-seal <absolute-ledger> <return-path> <absolute-archive> <generationN@UTC-closure>` requires an eligible generation and an exact existing archive under the exclusive ledger lock. Immutable private receipt binds asserted closure and whole-archive SHA-256; reopening reconstructs the canonical archive from retained source and rejects discrepancies. Sealed generations deny new outcome slots, retain existing idempotent repeats and collision protection. Inspect reports aggregate sealed count. No source deletion, retirement, automatic sealing or archive availability guarantee; interrupted receipt publication requires explicit operator review.
