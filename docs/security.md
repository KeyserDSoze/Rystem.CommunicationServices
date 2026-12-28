# Email security requirements

Implemented: pure authorization rules for explicit sender/group grants, tenant boundaries, active verified domain/sender, key expiry/revocation. Initial administration persistence and hashed bootstrap/password replacement are also implemented (ADR 0003). Bootstrap administrator authentication with persistent session digests, credential-version invalidation, CSRF and throttling is implemented (ADR 0004). Platform-only organization provisioning with a transactional creation audit and tenant-aware login is implemented (ADR 0005). Tenant membership management, session revocation on enable/disable, transactional membership audit and last-enabled-administrator protection are implemented (ADR 0006). Migration 005 adds RLS and an optional restricted data source for membership/current-organization operations (ADR 0007, #18). Migration 006 adds offline initialization and separate restricted runtime roles, mandatory outside Development/Testing (#20, ADR 0008). Schema 7 adds transactional bootstrap/password audit, bounded tenant audit retrieval, organization rename and direct-source login throttling (#22, ADR 0009). Schema 8 adds platform-only tenant suspension/reactivation, session revocation and active-state checks (#23, ADR 0010). Audit retention and deployment/ingress verification remain #24; no production deployment yet. Schema 9 adds tenant-scoped domain registration, TXT ownership proof and 24-hour freshness (#25, ADR 0011). No actual key issuance or send endpoint yet.

Before real delivery:
- DNS ownership challenge is implemented; #26 must verify resolver trust, periodic refresh, release/transfer and abuse controls; validate SPF, DKIM selector and DMARC alignment; verify again periodically. Use unique domain ownership policy; prevent domain takeover. DKIM signing and rotation; protect private keys at rest. PTR/EHLO alignment and reputation checks for direct delivery.
- ACME via Let's Encrypt for HTTPS or SMTP TLS certificates, HTTP-01/DNS-01 with staging, renewal and secure deployment. TLS certificates are distinct from DKIM keys and do not establish sender authorization.
- API keys: cryptographic random secret, display once, store only digest with public ID; constant-time verification, expiration, rotation, revocation and rate limits. Authenticated tenant context, no client-supplied authorization state; require current active tenant status. Audit grant/membership changes.
- Admin bootstrap: requested admin/admin only for explicit loopback development mode. First access restricted to password replacement; block all other admin actions until completed. Production requires unique secret at initialization; use password hashing, secure cookies, CSRF, lockout, audit and MFA roadmap.
- No open SMTP relay; limits per tenant/key/domain, suppression of bounced/complaint addresses, message and attachment size caps, header injection protection, safe MIME library, malware scanning policy, outbound TLS and explicit failure policy.
- Durable outbox, retries for transient errors, idempotency, terminal failure, tenant suspension/dispatch coordination and delivery semantics (relay accepted != delivered). Do not record bodies, recipients or secrets in telemetry. Retention and deletion policy before production.

References:
- https://support.google.com/mail/answer/81126
- https://letsencrypt.org/docs/challenge-types/
- https://learn.microsoft.com/en-us/troubleshoot/azure/virtual-network/troubleshoot-outbound-smtp-connectivity

Domain lifecycle (#29, ADR 0012): disable clears proof freshness while retaining claim; release irreversibly retires the ID. Future sender/key/outbox relations must use immutable IDs and current active/claimed/enabled/non-retired/fresh state. Never follow a replacement domain by name. #30/#31 remain required for production DNS revalidation and signing.

Manual DNS verification (#32, ADR 0013): persistent tenant limit 10/minute and process-local cap 8 concurrent operations, actual loopback UDP resolver tests. Public-zone policy, periodic refresh and deployment DNS trust remain #33; no production release.

Periodic DNS proof refresh (#34, ADR 0014): schema 12, persisted leases and dedicated EXECUTE-only role, system audit and lifecycle invalidation. Worker opt-in; public-zone policy and resolver deployment trust remain #35. No production release.

Trusted DNS configuration (#36, ADR 0015): explicit numeric resolver required for production administration; optional strict AD policy, bounded UDP/TCP fallback. No client resolver selection. DNSSEC chain validation relies on trusted recursive infrastructure; private/public domain policy and deployment tests remain #37.

Domain admission (#38, ADR 0016): shared ICANN/PRIVATE PSL matching, fail-closed unknown/reserved roots, no production test zones. Policy-blocked legacy proof is masked immediately and cleared on next manual or worker verification without DNS. Future send authorization must independently apply current policy; a cached database freshness flag is insufficient. Real split-horizon DNS trust, global query limits and maintained PSL update gate remain #39.

Distributed DNS admission (#40, ADR 0017): one owner-private PostgreSQL singleton; total 120 logical attempts/minute, maximum 90 per manual/worker lane. Manual quota rollback and worker lease/version preservation on denial. No global packet or concurrency guarantee; deployment egress and tuning remain #42. PSL freshness remains #41.

PSL maintenance (#41, ADR 0018): offline integrity/structure/freshness CI gate, reviewed weekly official HTTPS candidate, no automatic writes or runtime downloads. Git blob hash is not a signature. Packaging must require green CI. Deployed DNS trust remains #42.

DNSSEC validation lab (#43, ADR 0019) signs a local zone and tests tampered TXT rejection through the actual adapter. The local trust anchor is not production root-chain validation. Real Docker/Azure resolver/egress/load evidence remains #44.

DNS acceptance probe (#45, ADR 0020): bounded separate UDP/TCP checks, no raw TXT values in evidence, fail on reachable alternate or command errors. Lab positive/negative controls do not certify egress; actual Docker/Azure evidence remains #44.

Publication diagnostics (#46, ADR 0021) share the manual DNS budget and concurrency; only current verified tenant domains, CSRF, version/actor recheck, no DNS TXT contents or proof mutation. Presence is not an authentication verdict; never authorize sending from these observations. DKIM custody and effective policy remain #47/#48.

DKIM key protection (#49, ADR 0022): RSA 2048, AES-256-GCM with per-envelope nonce and context-bound AAD, private material excluded from JSON, transient buffer clearing. Operator KEK custody, persistence, lifecycle and actual MIME signing remain #50/#51/#10. No production authorization.

Pending DKIM issuance (#52, ADR 0023): schema 14, RLS immutable domain FK, column-level public reads and insert-only encrypted material, persistent tenant creation quota, version recheck and atomic audit. No KEK in DB/API; external secret config required for opt-in. Runtime possession of KEK is trusted, no actual signing until #51. Deployment secret custody and recovery remain #10/#51.

DKIM selector verification (#53, ADR 0024): exact generated TXT only, shared DNS budget, DB-authoritative expiry and domain/key version fencing, public-only metadata and atomic audit. No activation or signing; actual DNS trust remains #44.

DKIM lifecycle (#54, ADR 0025): compare-and-swap activation, atomic rotation, partial unique active-key index, irreversible revocation and publication-version fencing. No private reads or signing permissions added. Administrative active status does not authorize dispatch; current domain and selector proof must be checked at signing (#55). No external DNS revocation or key deletion.

DKIM MIME signing (#56, ADR 0026): internal bounded signer with exact expected From/domain/context, no pre-existing DKIM/ARC, Bcc, Sender, Resent or transport trace headers. The final serialized message is signed with RSA-SHA256 and independently verified in CI. No public signing endpoint or private-key database grants. #57 must authorize current state and transport handoff, #58 handles key ring/rewrap/recovery. The signer is not an authorization boundary and must not process arbitrary untrusted raw MIME.

Restricted DKIM signing (#59, ADR 0027): two scoped security-definer functions, separate no-table-grant capability, current active tenant/domain/key proof and post-sign version fencing. The capability is trusted across tenants; sender/API-key authorization and final transport handoff are still required (#60/#5). No public endpoint or runtime registration.

DKIM selector refresh (#61, ADR 0028): durable 60-second leases, version/lifecycle fencing, shared global worker quota, exact public TXT and system audit. No private reads, no authorization or transport handoff. Deployment capacity and resolver trust remain unverified.

API key domain primitives (#67, ADR 0033): versioned 256-bit random bearer secret with public UUID, canonical whole-token SHA-256 digest and fixed-time comparison, one-time in-memory disclosure and explicit bounded grants. Group authorization requires current enabled state. No issuance, lookup or send endpoint yet; persistence, throttling and current-state handoff remain #28/#62.

API-key persistence (#68, ADR 0034): scoped metadata-only reads, atomic restricted issuance of digest/grants/audit, immutable target IDs, DB-time expiry and bounds. No direct writes or administrative digest reads, no HTTP or dispatch yet. Dedicated authentication, lifecycle and throttling remain #28/#62.

API-key lifecycle (#69, ADR 0035): atomic rotation with immutable copied grants, revoked source, replacement lineage and audit; idempotent revocation, no resurrection. Dedicated authentication and handoff must enforce current revocation/expiry.

API-key authentication (#70, ADR 0036): separate EXECUTE-only role, bounded shared lookup quota, fixed-time digest comparison and DB-current lifecycle check. Authentication does not grant send permission; ingress limits and dispatch fencing remain open.

Current send authorization (#71, ADR 0037): execute-only snapshot/recheck, exact mailbox and current domain policy, tenant/sender/domain/group version fence. Authentication is not authorization; no public send or atomic transport handoff yet.

Send admission (#72, ADR 0038): owner-private quota windows, atomic current fence reservation, dedicated execute-only role, 200/minute per tenant and 60/minute per key. Durable idempotency and ingress limits remain required.

API-key administration HTTP (#73, ADR 0039): authenticated tenant administration, CSRF and no-store, strict grant DTOs, secret disclosure only after committed issuance/rotation. No public send or credential authentication endpoint.

API-key ingress (#74, ADR 0040): bounded shared peer buckets, HTTPS, strict bearer header, source admission before global credential lookup. Trusted proxy/ingress configuration and load testing remain deployment requirements.

Submission contract (#75, ADR 0041): bounded plain-text payload, conservative explicit mailboxes, no arbitrary headers, deterministic versioned fingerprint, default payload redaction. No send permission or durable idempotency until #5 integration.

Outbox enqueue (#76, ADR 0042): owner-private payload, execute-only atomic current-fence/idempotency/quota transaction. Plaintext storage requires protected database/backups and retention; no public send or worker yet.

Outbox worker lifecycle (#77, ADR 0043): exclusive token leases, current fence at handoff, bounded pre-handoff retry and terminal uncertain on ambiguous handoff. Never auto-resend ambiguous messages.

Relay delivery (specification 002, ADR 0261): a failure that certainly happened before the message data was sent is retried until the retry window ends; only a loss after the data started, or an unrecorded result of a fenced attempt, is `uncertain` and never resent. Relay passwords are encrypted at rest under `EmailDelivery:CredentialKey`, never returned or logged. An organization's own relay must resolve to public addresses on port 465, 587 or 2525, and the connection goes to the checked address.

Recipient suppression (#78, ADR 0044): tenant-local immutable audited adds, case-insensitive exact mailbox match, atomic enqueue and handoff rejection, no quota charge for blocked new messages. No automatic release or SMTP guarantee.

Outbox status (#79, ADR 0045): dedicated metadata-only role, current exact tenant/key/message scope, no payload or lease data. SMTP acceptance is not delivery.

Trusted bounce feedback (#80, ADR 0046): exact message/recipient correlation, monotonic outcomes, automatic hard-bounce suppression, fail-closed tenant hold at capacity. No untrusted DSN ingestion or auto-resend.

Outbox retention (#81, ADR 0047): terminal recipient/subject/body erasure after 30 days, row/metadata deletion after 90 days when maintenance executes; physical storage and backup lifecycle remain separate.

Suppression HTTP (#82, ADR 0048): ready tenant administrator, CSRF, no-store, private POST pagination, explicit provenance DTO. No address cursors in URLs, no body logging or release capability.

Suppression release (#83, ADR 0049): exact revision and verified administrator reason, tenant-first atomic audit/removal, no hard-bounce or legacy release, no hold bypass.

Overflow reconciliation (#84, ADR 0050): preserve bounded evidence independently of outbox retention; clear complete empty holds only under tenant lock with audit. Incomplete holds fail closed.

Hosted retention (#85, ADR 0051): explicit opt-in, dedicated role validation, bounded cancellable batches and aggregate-only logs; backup and maintenance-lag monitoring remain required.

MIME preparation (#86, ADR 0052): immutable exact envelope, bounded seven-bit plain-text wire and redacted defaults; composition/signature alone is not permission to send. Transport outcomes are accepted or uncertain after durable handoff.

SMTP adapter (#87, ADR 0053): fixed deployment relay, mandatory TLS and platform certificate validation, exact signed MIME/envelope validation, bounded deadline, no protocol logs; ambiguous outcomes never auto-retry.

SMTP TLS lab (#88, ADR 0054) uses only an ephemeral trusted loopback certificate in an isolated CI runner; production certificate validation unchanged. Captured synthetic wire is independently DKIM-verified; real relay deployment acceptance remains required.

Postfix lab (#89, ADR 0055) uses an internal Docker network, no published SMTP port, mandatory TLS, exact synthetic virtual mailboxes and error transports for external delivery. Production relay acceptance remains separate.

DKIM handoff (#90, ADR 0056): exact signing revision checked atomically with current authorization, suppression and lease; old unsigned begin removed. Post-commit revocation race remains explicit.

Dispatch orchestration (#91, ADR 0057): transport only on confirmed fenced begin; ambiguous begin leaves durable recovery, post-begin failures never retry, completion is token-fenced. Cooperative budgets and redacted operational results.

Hosted dispatch (#92, ADR 0058): explicit opt-in, independent least-privilege worker/signing roles, strict TLS relay configuration, existing DKIM key protector and enum-only cycle logs. Production deployment trust and monitoring remain required.

Hosted E2E lab (#93, ADR 0059) uses synthetic owner-seeded proof and separate restricted dispatch capabilities; no external mail or production runtime/real DNS acceptance implied.

DSN (#94, ADR 0060): syntax and message headers never establish provenance; future adapter must independently attest exact correlation and outcome. Strict classification, no arbitrary email ingestion or diagnostic logging.

Feedback correlation (#95, ADR 0061): independent opaque token, exact dedicated resolver, bounded retention, no public exposure or provenance inference.

SMTP DSN mode (#96): deployment-controlled return path only, mandatory DSN negotiation and durable correlation, no MIME mutation or token logging. ENVID never proves provenance.

DSN MIME intake (#97, ADR 0063) requires independently supplied exact outcome evidence; MIME syntax, headers and ENVID alone never establish provenance. No live collector or public endpoint.

Relay attestations (#98, ADR 0064): dedicated 256-bit key, fixed-time HMAC verification over bounded exact frame before parsing, five-minute freshness plus 30-second future tolerance; no secret reuse or public route. Collector compromise remains a trust-boundary risk.

DSN local intake (#99, ADR 0065): opt-in same-UID private Unix socket, restricted roles, independent HMAC authentication, bounded sequential request handling, no raw logging and no public route. Trusted directory/ancestors and collector isolation required.

Hosted DSN acceptance (#100, ADR 0066): synthetic attestation test exercises independent roles, tenant-scoped monotonic bounce application and suppression; no production provenance claim.

Hard-bounce metadata invariant (#101, ADR 0067): schema 37 repairs historical contradictory flags and adds a CHECK. Existing scoped release independently denied hard evidence; no new release capability.

Collector primitives (#102, ADR 0068): evidence must be independently verified before attestation; strict report matching and bounded single-attempt local transport, unknown acknowledgement never success. No new public capability.

Postfix snapshot evidence (#103): independent protected capture and generation binding are mandatory; parser consistency checks are not provenance verification. No arbitrary mail or queue-ID-only attestation. Live capture is not enabled.

Collector spool (#105, ADR 0071): private bounded sensitive-frame storage, exclusive local owner, no auto re-attestation/eviction, strict ack and quarantine. Protected filesystem, retention/encryption and source evidence custody remain deployment requirements.

Collector pipeline (#107): explicit trusted-source boundary, no public signer, shared producer/verifier configuration, fixed local client, bounded persistent attempts. Snapshot consistency is not provenance; source custody and deployment acceptance remain mandatory. See ADR 0079.

Update (#108, ADR 0080): explicit cancellable collector delivery pump, fixed 1–30 second delay after each cycle, exclusive delivery ownership and fail-stop spool errors. No automatic re-attestation, daemon or production capture.

Update (#109, ADR 0081): standalone Linux delivery-only host, private raw 32-byte credential and explicit nonsecret arguments, exclusive spool ownership, signal cancellation and redacted failures. No source acquisition or production registration.

Update (#110, ADR 0082): backend CI runs actual built Linux collector apphost with disposable private configuration, checks process exclusion, SIGINT/SIGTERM, restart, quarantine retention and fail-closed redacted faults. No production source capture or deployment claim.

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

Update (#126, ADR 0098): explicit offline `archive-reserve <absolute-ledger> <return-path> <absolute-archive> <generationN@UTC-closure>` requires an eligible sealed generation and exact existing archive/receipt under exclusive ownership. A private canonical reservation retains instance, queue, generation, token and original digest plus exact receipt. Every scan validates against retained source and receipt; partial, orphan or changed reservation fails closed. Inspect reports aggregate reserved count. No source removal, capacity reclamation or independent retirement yet; missing source/receipt remains invalid.

Update (#127, ADR 0099): `archive-retire <absolute-ledger> <return-path> <absolute-archive> <generationN@UTC-closure> --confirm-archive-custody` explicitly retires one eligible sealed/reserved generation only after exact archive comparison under exclusive ownership. A private checksummed retirement marker precedes removal of the selected live files; final rename retains compact `.retired` identity and archive digest. Separate limit of 4096 retired identities, no token/generation/instance+queue reuse, no live reads or attestation. Operator must independently verify durable backup custody, closure and legal holds. Interrupted marker blocks normal and administrative scans; recovery remains separate. No automatic retirement, archive removal or power-loss durability claim.

Update (#128, ADR 0100): explicit offline `archive-recover-retirement <absolute-ledger> <return-path> <absolute-archive> <generationN@UTC-closure> --confirm-archive-custody` finishes a selected committed retirement marker only after strict archive verification, exact comparison of marker and all surviving selected files, validation of all unrelated ledger state and retired/live collision guards under exclusive ownership. No promotion of marker .tmp, no automatic recovery, no deletion of archive. Verify durable backup custody, closure and legal holds independently. Use archive-retire for exact repeat after completion; recovery requires marker.

Update (#129, ADR 0101): `capacity <absolute-ledger> <return-path>` returns aggregate hard limits, used/remaining live and retired identity slots and uncertain-state flag after the same validated exclusive offline scan. Slot counts are structural headroom, not disk availability or authorization to register/retire. Synthetic acceptance exercises 256 live and 4096 retired records, overflow refusal, all collision keys, exact-boundary retirement/recovery and reclaimed live capacity. No expiry or removal of real retired identities.

Update (#130, ADR 0102): full scans validate every outcome filename/slot before grouping by generation, rereading the validated original once per generation with outcomes instead of once per outcome; no persistent evidence cache or weakened parser/identity/history checks. Synthetic dense acceptance exercises 256 current envelopes, 1536 outcomes and 4096 retired identities simultaneously, including gap, duplicate and corruption refusal. `scan-diagnostics <absolute-ledger> <return-path>` returns aggregate counts, logical bytes, uncertainty and observed elapsedMilliseconds for that exclusive validated scan. No latency SLA or production benchmark.

Update (#131, ADR 0103): separate isolated mixed-recipient lab captures native permanent bounce spool record before original queue completion. Both recipients initially defer; after retry first gets controlled 550, second separate loopback transport remains in-flight behind bounded gate. Capture exact original pre-retry envelope and stable bounce with DATA queue identity, ENVID and independent local SMTP outcome. Strict parser, ledger reopen and synthetic matching report acceptance. Existing actual DSN labs unchanged. No production spool capture, privilege helper or source provenance guarantee.

Update (#132, ADR 0104): complete the isolated mixed queue after native bounce acquisition, using only the listed local second virtual mailbox. Verify the actual notification from the distinct locally generated DSN queue and exact successful second delivery, correlate actual MIME with evidence derived from reopened native ledger, then run authenticated standalone collector process against both original recipients and assert only first receives hard-bounce state. No production capture, privilege helper or trust inference.

Update (#133, ADR 0105): separate native mixed-recipient fenced outbox scenario obtains the PostgreSQL ENVID before actual MailKit SMTP acceptance; capture the sole fresh queue using that independently supplied token, persist original and native bounce before completing second recipient locally, reopen ledger and derive evidence for the actual DSN and collector. No DB token rewrite for native case. Hosted PostgreSQL acceptance checks exact failed recipient row, monotonic counts, suppression and tenant isolation, unaffected second lab recipient. Existing labs unchanged. No production capture or signer deployment claim.

Update (#134, ADR 0106): the Linux collector exposes `StageRetainedOutcomeAsync` for an already-owned private generation ledger, independently selected identity/token/kind/slot and report bytes. A single validated scan under the ledger gate refuses uncertain state, revalidates exact retained original and outcome, derives evidence using the collector return path and clears raw buffers before staging. Retired, legacy, missing and mismatched selections cannot attest. No raw Postfix acquisition, public signing API, automatic replay or source deletion; the caller must establish provenance independently and retain custody. Stored means spool publication, not acknowledgement.

Update (#135, ADR 0107): retained-outcome staging reserves a private canonical full SHA-256 identity of the authenticated token and exact report bytes, independent of issuance time. `Duplicate` means a matching pending, temporary or quarantined reservation exists; it is not an acknowledgement or a freshness guarantee. Attempts and original bytes are preserved across restarts; delivery checks the reserved identity against the authenticated frame. Legacy random-ID enqueue remains unchanged. Successful acknowledgement removes the reservation as before; no deduplication after acknowledgement, no automatic re-attestation/eviction. Applied receipts remain separate.

Update (#136, ADR 0108): on Applied acknowledgement of a retained packet, the spool publishes a compact 198-byte private checksummed receipt before removing that packet. Up to 4096 applied receipts independently of 256 outstanding slots; exact duplicates remain blocked after acknowledgement/restart. At receipt capacity new retained staging and retained delivery attempts stop, legacy packets remain eligible. Partial receipt or packet/receipt overlap fails closed, no automatic recovery or eviction. A crash before receipt publication may still replay an acknowledged packet; downstream monotonic idempotence remains required. Receipts rely on trusted custody, not independent acknowledgement proof or power-loss durability.

Update (#137, ADR 0109): with the collector stopped, `DsnCollector recover-applied <absolute-spool> <r+64 uppercase hex> --confirm-applied` completes an interrupted committed receipt/attempted pending packet overlap. Independently confirm acknowledgement and private custody first. The same exclusive lock and full spool scan allow only the selected overlap, require canonical committed checksummed receipt and exact bounded residual packet SHA-256; remove only that packet and preserve receipt. Output `{removed:true}` or `{removed:false}` for completed repeat. Other overlap, any receipt temporary, unrelated packet temporary, mismatch or corruption fails closed. No key, socket, delivery, re-attestation, temporary promotion or inference of acknowledgement from checksum alone.

Update (#138, ADR 0110): `DsnCollector inspect-spool <absolute-spool>` is an offline read-only structural inventory under the ordinary exclusive lock (which may be created). Reports aggregate outstanding/remaining capacity, pending/attempted/quarantine/temporary packet counts, legacy/retained counts and logical bytes, committed receipt count/remaining capacity/bytes, bounded canonical temporary receipts and overlap counts. No private selectors, payload, token, digest, key or socket access. Inspection tolerates explicit interrupted receipt states for diagnosis only; ordinary delivery and recovery checks are unchanged. Invalid committed receipts, unknown/unsafe files and over-limit state still fail closed. Counts do not authenticate packets or prove acknowledgement; remaining slots are structural maximums, not available disk space or a guarantee of effective delivery capacity.

Update (#139, ADR 0111): `DsnCollector receipt-retention-plan <absolute-spool> --confirm-closed <retained-id@yyyy-MM-ddTHH:mm:ssZ>...` assesses 1–16 distinct committed receipts, using independently established UTC closure/no-hold information (minimum 30 days, inclusive, not filesystem times). Full structural scan under exclusive ownership; any outstanding packet or temporary receipt globally blocks known receipts. Unknown, uncertain, too-recent and eligible counts are disjoint; malformed committed data fails closed. Aggregate output only. No deletion, archive, capacity release, receipt expiry, reuse or acknowledgement inference. Operator must independently establish closure and no remaining feedback/legal holds; assessment alone is not authorization.

Update (#140, ADR 0112): `DsnCollector receipt-archive-copy <absolute-spool> <absolute-archive> --confirm-closed <retained-id@yyyy-MM-ddTHH:mm:ssZ>` copies one eligible committed receipt under exclusive spool ownership to an existing separate nonnested private archive. Canonical 246-byte format (magic, little-endian UTC closure ticks, exact 198-byte receipt, outer SHA-256); create-new temporary, flush and no-overwrite rename. Exact repeat only; partial, unsafe or conflicting archive refuses. Original receipt and dedup reservation remain unchanged. Trusted custody and independently established closure/no holds required; no standalone archive verification, capacity release, deletion, directory-wide quota or power-loss guarantee.

Update (#141, ADR 0113): `DsnCollector receipt-archive-verify <absolute-archive> <retained-id>` independently validates the selected private archive without source spool, key or socket. Exact 246-byte format, magic, bounded UTC ticks, outer SHA-256 and embedded canonical receipt identity/checksum using the shared live receipt parser. Refuses selected temporary, unsafe paths and malformed/rehashed records. Aggregate counts and byte lengths only; no mutation, closure/acknowledgement proof, retirement or capacity release.

Update (#142, ADR 0114): `DsnCollector receipt-archive-retire <absolute-spool> <absolute-archive> --confirm-archive-custody <retained-id@yyyy-MM-ddTHH:mm:ssZ>` requires independently confirmed closure/no holds and archive custody, minimum 30 days, no outstanding/uncertain state, exact verified existing archive and matching committed receipt. Same-directory no-overwrite rename of .applied to .retired preserves exact 198 bytes and identity, releases one active receipt slot, reserves identity in a separate 16384-entry bound. Every scan validates retired receipts and rejects overlap with active receipts or packets; exact retained duplicates remain blocked after restart. Exact retry compares current archive and retired receipt/selected closure. Closure is retained in archive only. No automatic expiry, removal, identity reuse, disk-space reclamation, independent acknowledgement proof or power-loss guarantee.

Update (#143, ADR 0115): offline `PostfixLedgerAdmin register-original <ledger> <return-path> <instance> <queue-id> <generationN> <tokenN> <absolute-envelope> --confirm-provenance` and `register-outcome <ledger> <return-path> <instance> <queue-id> <generationN> <tokenN> <bounce|defer> <slot> <absolute-outcome> --confirm-provenance` register independently captured protected snapshots. Separate nonnested 0700 directories, 0600 non-symlink input, 1–65536 bytes, canonical selections, exact retry, no source deletion. Operator confirmation is not automatic capture or proof of provenance. Never pass untrusted mail or report-derived identities.

Update (#144, ADR 0116): offline `DsnCollector stage-retained <collector-id> <return-path> <spool> <socket-dir> <key-file> <ledger> <instance> <queue-id> <generationN> <tokenN> <bounce|defer> <slot> <report-file> --confirm-provenance` stages one independently acquired report while delivery is stopped. Requires separate nonnested private directories, bounded private input and exact retained ledger evidence; no socket connection or re-attestation of an outstanding duplicate. Stored and Duplicate are local states, not acknowledgement. No source deletion or automatic capture.

Update (#145, ADR 0117): explicit opt-in public HTTPS submission/status API uses Bearer admission before body read, five validated restricted capability roles, current sender fence and existing atomic outbox; no cookie authorization, direct SMTP or forwarded header trust. Strict bounded JSON and single idempotency header; aggregate metadata only. See docs/public-email-api.md. Disabled by default; deployment and hosted acceptance pending.

Acceptance (#146, ADR 0118): hosted HTTPS API exercises real five-role PostgreSQL deployment, strict malformed/duplicate JSON and body bounds, invalid/foreign/revoked key, current sender authorization, suppression, exact idempotency, scoped metadata-only status, rate limit and disabled/misconfigured startup. Tests use synthetic data and do not send SMTP. UTF-8 and deferred JSON string decoding failures return 400.

Update (#147, ADR 0119): multi-stage non-root .NET application and collector/admin images with explicit build targets and isolated container smoke. No credentials in context or layers, no production service automatically enabled. See docs/container-deployment.md. Public TLS, trusted peer, private mounts, database roles, data protection and relay provisioning remain deployment gates.

Update (#149, ADR 0121): explicit private protected producer inbox. `DsnCollector publish-capture <inbox> <capture-idN> <instance> <queue-id> <generationN> <tokenN> <bounce|defer> <slot> <report> --immutable-report --confirm-provenance` publishes a bounded canonical package with exact wire digest; `run-inbox <collector-id> <return-path> <spool> <socket> <key-file> <ledger> <inbox> <seconds> --trust-protected-producer` stages at most one ready package then performs one existing delivery cycle. Same producer/consumer lock, exclusive spool, ledger opened only for staging. 64 packages total, exact retry, no automatic deletion, ready->staged preserves bytes and means local staging/dedup only. Full spool leaves ready for retry; malformed/partial fails closed. Trusted producer must independently establish provenance and register evidence before publication. No raw Postfix acquisition, public mailbox input or power-loss/exactly-once guarantee.

Update (#151, ADR 0123): private Compose reference uses explicit preprovisioned external dependencies, direct Kestrel HTTPS loopback binding, separate private mounts, opt-in network-none collector, non-root images and no automatic restart or migration. Real secrets must remain outside source and CI; Compose configuration/environment is visible to privileged Docker operators. No production relay, TLS proxy or deployment provisioned.

Production dispatch (#166, ADR 0137) requires both `EmailSmtp__Username` and `EmailSmtp__Password` in addition to the explicit host, port and mandatory TLS mode. Only Development and Testing hosts may use the existing unauthenticated isolated relay fixtures. No configuration flag bypasses this production check. Dispatch remains opt-in; credential validity and server policy must be checked independently with the relay probe. The SMTP adapter never falls back to anonymous delivery after authentication failure.

Worker telemetry (#175, ADR 0146): .NET Meter `Rystem.CommunicationServices.Workers` emits `rystem.email.worker.cycles` and `rystem.email.worker.duration` (seconds) for dispatch, retention, DNS refresh and local DSN intake, and `rystem.sending.automatic_pauses` for organizations paused automatically ([sending limits](../specs/015-sending-limits/spec.md)), without labels; the webhook dispatcher also counts `rystem.webhooks.attempts` by outcome alone ([webhooks](webhooks.md)). Fixed worker/outcome labels only. The DSN completed cycle includes time waiting for a connection and does not mean a report was applied; dispatch worked does not mean delivery. No identifiers, payloads, exception details, tracing, exporter or public endpoint. Idle polling delay excluded. Configure private collection independently.

Opt-in aggregate metrics exporter (#177, ADR 0148). See [telemetry](telemetry.md); no traces, logs or automatic instrumentation.

## Administrator sign-in (specification 012)

Attempts from other browsers cannot block a browser that has signed in before: it holds a random token, stored only as a digest, and has its own limit (ADR 0256, [limits](admin-api.md#sign-in-limits)). The token is not a session and grants no access. Answers and limits have the same shape for existing and unknown names.

Set `Administration__TrustedProxyAddress` on the administration host to the one address of the admin NGINX. It overwrites `X-Forwarded-For` with its own peer; no other forwarded header is read. Without the setting all portal users share one client limit. Keep the backend reachable only through that proxy, and do not put another address-hiding hop in front of it unless a shared client limit is acceptable.

Passwords (ADR 0257): an administrator can reset another of the same organization with a temporary password, never their own account or the platform administrator over HTTP. Recovery of any account is an offline command that needs the schema owner connection; runtime roles cannot execute it. Both end sessions, forget known browsers, remove the second factor and are audited without the password.

Second factor (ADR 0258): every administrator signs in with a TOTP or single-use recovery code. A session without one reaches only its own state, password change, enrolment and sign-out. Secrets are encrypted with the Data Protection key ring kept outside the database and bound to the account; recovery codes are stored as digests; secrets and codes are shown once and are never logged or audited. **Keep the key ring persistent and backed up**: without it every factor is unreadable and accounts need offline recovery. Multiple replicas must share the ring. TOTP does not protect against a phishing site that relays the code; restrict the administrative origin to the operator network.

## Marketplace and Sign in with Microsoft (specification 013)

Off by default ([marketplace](marketplace.md), ADR 0276). The webhook is the only new anonymous write: it requires the API key and an HMAC over the timestamp and the exact body, both compared in constant time, refuses a timestamp more than five minutes off, bounds the body to 256 KB and records each event once. A status learned later than an event is not undone by an older one. Keys and the signing secret come from the key vault or the process settings and are never logged; payloads are not stored or logged.

Customer administrators sign in with their own Microsoft account: authorization code with PKCE, state and nonce bound to the browser, and a token accepted only from the expected issuer of the directory it names, for this application. The account is found by the pair directory ID and object ID, never by email or name, and can only be the buyer named by a signed webhook or a colleague of the same directory added by an administrator; it cannot take over a local account. The platform administrator cannot sign in this way. A second factor is required: Microsoft's own, when the token says so, otherwise this platform's.

Known limits of this release, from the security review: the public API process and the dispatch worker use the same restricted database login, so a compromised API process could also record usage as reported or a purchase as confirmed; the webhook's edge limits are shared, so two addresses holding connections open could delay the hub's deliveries (lifecycle events are recovered by the status read, a purchase must be delivered again from the hub); and a cancellation is final, so a wrong one from the hub needs a repair in the database.

## Tenant DNS records (specification 005)

Record names and values are computed on the server from the organization's own domain, keys and settings; a caller never chooses a name to query. Lookups go only to the operator's resolver, follow at most 8 aliases and are bounded to ten per check, which spends the organization's DNS budget. The answer returns only values of the record's own kind, bounded and shown as text; they are not stored or logged. A check records no proof and renews none (ADR 0262).

Writing to a zone is off by default ([one-click apply](dns-providers.md)). It needs a consent naming the zone and record types, a preview and a confirmation. The adapter reaches only the fixed Azure public-cloud endpoints, follows no redirect, bounds answers and never retries a write; a caller supplies a zone resource ID, strictly parsed, never a URL. Writes are limited to TXT and MX sets at the domain's own mail names and are conditional on what was read. Client secrets are write-only, encrypted with their own key bound to organization, connection and zone, erased on revocation and never returned or logged. The platform identity is used only for a zone a platform administrator assigned to exactly that organization, checked again at preview and apply; grant it DNS Zone Contributor on single zones, never wider. The worker's database login can only claim and report operations. Plans keep the current values relevant to each record; unrelated values of a zone are not stored.

## Edge response headers (specification 012)

The private administration edge (`deploy/nginx/admin-nginx.conf`) sends each of these exactly once on documents, assets, API answers and errors, and hides any copy sent by the backend:

| Header | Value |
| --- | --- |
| `Strict-Transport-Security` | `max-age=31536000` (no `includeSubDomains`, no preload) |
| `Content-Security-Policy` | `default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; manifest-src 'self'; worker-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; object-src 'none'` |
| `Permissions-Policy` | `camera=(), microphone=(), geolocation=(), payment=(), usb=()` |
| `Cross-Origin-Opener-Policy`, `Cross-Origin-Resource-Policy` | `same-origin` |
| `Cache-Control`, `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy` | `no-store`, `nosniff`, `DENY`, `no-referrer` |

Inline styles are allowed because the UI libraries inject them; inline and evaluated scripts are not. A `location` that adds its own `add_header` would drop all inherited headers, so none may. The public email edge sends `Strict-Transport-Security`, `X-Content-Type-Options: nosniff` and `Cache-Control: no-store`.

The portal tests serve the built portal with the headers read from `admin-nginx.conf` and fail on any policy violation. Browsers ignore HSTS on a certificate they do not trust, so it takes effect only with a trusted edge certificate. After HSTS has been received, a browser refuses plain HTTP and untrusted certificates for that host for one year.

## Bounce listener (specification 004, ADR 0269)

The `mx` role of MailHost is the first part of the platform that accepts connections from anyone. It is off by default.

- **No relay.** A recipient is accepted only when it is a return-path address of a hosted name, or `fbl@<bounce host>` for spam complaints. No mail is forwarded, stored or delivered.
- **Strict protocol.** Only CR LF ends a line; a bare CR or LF or a NUL closes the connection, so a message cannot be split differently by two servers (SMTP smuggling). Bytes sent before the greeting, before `354` or after `STARTTLS` are never interpreted: the connection is closed. `BDAT` closes the connection so that a chunk is never read as commands.
- **Bounded.** Connections per node and per source network, line, header, message, error, transaction and recipient limits, a deadline on every wait and a lifetime per session. Buffered overflow is encrypted with a per-process key and unlinked at once.
- **Durable before success.** `250` follows the commit of what the report changed; any failure is `4xx`.
- **Untrusted content.** Only the first 128 KiB of a report are parsed, with bounded depth; only the status fields are read, and only the return-path token decides what it may change: the recipients of one direct delivery, within 30 days, and suppression only for `5.1.1` of the address written to. Anyone who saw the envelope of a message can report it as bounced; that is the limit of Internet bounce reports. The private report channel of relays is unchanged and separate.
- **Complaints only by signature** ([ADR 0279](../adr/0279-spam-complaints.md)). A complaint report changes something only with a valid DKIM signature of a provider the operator listed, a signed `To` naming `fbl@` the bounce host or a report address the operator listed, and a message the platform sent in the last 30 days, identified by signed content only. Anything else changes nothing, since whoever received a message could write a report about it, or have a provider sign one they wrote. SMTP submission replaces a client's `Message-ID` of the platform's form, so one organization cannot make complaints about its mail point to another's message. A listed signer that also signs its users' mail has to be limited to its reports address, or its users can write reports about mail they received.
- **Least privilege.** Its database login runs four functions and reads no table.
- **No content in logs.** Session IDs, reply classes and fixed reason words only.

Open: no independent human security review (an AI review was done, before complaint processing), no external open-relay or smuggling scan, no Postfix peer lab, no DMARC or SPF check of delivery reports, no complaint report of a real provider seen.

## Mailboxes and Full inbound mail (specifications 004 and 008, ADR 0270)

Both are off by default. Details: [mailboxes](mailboxes.md), [inbound mail](inbound-smtp.md).

- **No open relay, no backscatter.** Accepted recipients are report addresses and addresses of active receiving domains. Nothing is forwarded; no bounce or automatic reply is generated; every refusal happens in the session.
- **Success only after commit.** `250` follows the encrypted write and one transaction that files the message in every mailbox.
- **Encrypted before storage.** A data key per object, authenticated chunks bound to organization, object and position, wrapped by an operator key held outside database and storage.
- **Malware policy.** Required by default; an unavailable scanner or an exceeded limit is a temporary refusal, an infected message a permanent one, and nothing of it is stored.
- **Tenant and mailbox isolation.** Row security by organization on every mail table and by mailbox on content tables; the store checks rights in every transaction; one organization per SMTP message.
- **Administrators do not read mail.** The administration role has no grant on folders, messages, search text or content.
- **Bounded.** MIME structure is checked before parsing; size, rate, concurrency, connection and lookup limits apply to unauthenticated senders.
- **Least privilege.** The listener reads no table. Store and maintenance have their own roles with exact grants.
- **No content in logs.** No address, subject, body or signature name is logged; covered by a test on successful and failed deliveries.

The search text in PostgreSQL is message content in clear for the database: protect the database and its backups accordingly. Open: no independent security review, no open-relay or smuggling scan of `Full` mode, no load test of it, no greylisting, quarantine or ARC, and listener readiness does not check the scanner.

## Services inside an organization (specification 014)

[Services](../specs/014-organization-services/spec.md) (ADR 0277) separate the applications of one customer, not their administrators: row security stays by organization, and every administrator of an organization manages all of its services. The boundary between services is enforced by the database: every domain, sender, group, key, grant, template, mailbox, alias and message names its service, it cannot change, and each reference between them includes it in the foreign key, so an API key can be granted and can use only the senders of its own service. An archived service takes no new item and no new mail. Suppressions, sending limits and abuse measures are shared by the services of an organization.

## Webhooks (specification 003)

[Webhooks](webhooks.md) (ADR 0281) make the platform send requests to addresses customers choose.

- **Public destinations only.** `https` with a DNS name on 443 or 8443, checked when saved and at every attempt: any address that is not public, or belongs to the installation itself, refuses the request and the connection goes to a checked address, with certificate and name validation. No redirect, proxy, cookie or reuse; 10 seconds; the answer is bounded and discarded. Restrict egress too: the chart lets the dispatcher reach public addresses on those two ports.
- **Signing secrets** are random, shown once and stored encrypted with a key of their own. The portal encrypts and never gets them back; only the dispatcher reads them.
- **Least privilege.** The dispatcher's role executes four functions and reads no table. Administration checks the current administrator of the organization. The sender pod is not limited to that role: it also holds the `rystem_auth` and `rystem_tenant` logins the application starts with, and can act as them.
- **Little is sent and kept.** No content; the recipient's address only when asked for. Of an answer only time, status, duration and a fixed failure category, for 30 days. Logs and metrics hold no URL, address or secret.

Open: no independent security review, no deployed egress check, a sender pod that holds more database logins than it needs, one secret key without rotation in place.
