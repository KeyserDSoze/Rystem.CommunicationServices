# Rystem.CommunicationServices

Multi-tenant, self-hosted communication platform. First bounded context: outbound email.

## Current state

Every role can run as several copies: [running several replicas](docs/scaling.md). On Azure it [installs on Kubernetes](docs/azure-install.md) with one command ([ADR 0275](adr/0275-aks-chart-terraform-and-installer.md)).

Initial domain authorization policy, four backend layer projects, minimal ASP.NET Core HTTP host and xUnit unit/integration test suites. PostgreSQL administration persistence and bootstrap use cases are implemented and covered by real-database tests. Admin HTTP authentication, database startup, CSRF and persistent sessions are implemented. Organization provisioning, tenant-aware login and creation audit are implemented; [organization API](docs/organizations.md). Tenant administrator creation, listing, enable/disable, last-active protection and session revocation are implemented; [administrator membership API](docs/administrators.md). No live mail transport, full organization lifecycle, portal or production deployment yet.

```sh
docker run --rm -d --name rystem-test-db -p 127.0.0.1:5432:5432 -e POSTGRES_DB=rystem_test -e POSTGRES_USER=rystem -e POSTGRES_PASSWORD=rystem_test postgres:17
# Wait until docker exec rystem-test-db pg_isready -U rystem -d rystem_test reports ready.
dotnet restore Rystem.CommunicationServices.slnx
dotnet test Rystem.CommunicationServices.slnx -c Release
docker stop rystem-test-db
```

Try it locally with one command (`python3 tools/e2e/stack.py up`, not for production): [getting started](docs/getting-started.md#try-it-on-your-machine). New administrators: [getting started](docs/getting-started.md). See [administrator API and local startup](docs/admin-api.md). The host requires PostgreSQL by default; explicitly set Administration__Enabled=false for health-only mode. This is liveness only; readiness checks for dependencies will come with persistence. Requires .NET 11. See [administration persistence](docs/administration.md) for TEST_POSTGRES and test setup. See [development rules](AGENTS.md), [architecture](adr/0001-architecture.md), [security model](docs/security.md), [roadmap](docs/roadmap.md) and [GitHub epic #1](https://github.com/KeyserDSoze/Rystem.CommunicationServices/issues/1). Development on main; close work only after passing CI.

Database isolation: [scoped PostgreSQL role and RLS](docs/database-isolation.md) (#18). This is an incremental security boundary, not a production-ready role separation; #19 tracks privileged runtime paths.

Production database startup now uses [offline initialization and two restricted runtime roles](docs/database-runtime.md) (#20). The production HTTP host must not receive migration/owner credentials. Remaining administration hardening is tracked in #21.

Administration now includes [credential audit, recent tenant audit feed, organization rename and source throttling](docs/administration-audit.md) (#22). Tenant suspension/reactivation and deployment verification remain open.

Platform-only organization listing, suspension and reactivation are implemented; [lifecycle API](docs/organization-lifecycle.md) (#23). Audit retention and deployment verification remain #24.

Email domain registration and DNS TXT ownership verification are implemented (#25); see [email domains](docs/email-domains.md). Diagnostics, revalidation, senders and API keys remain #26–#28.

DNS records and guided domain setup in the portal (specification 005, manual mode, #284): see the [DNS guide](docs/dns-records.md).

Domain lifecycle (#29): enable/disable, irreversible identity retirement and fresh registration are documented in [email domains](docs/email-domains.md). DNS revalidation and signing diagnostics remain #30/#31.

Manual DNS verification now has persistent tenant budgets and controlled DNS protocol tests (#32, ADR 0013). Automatic refresh remains #33.

Opt-in durable periodic domain refresh with restricted worker credentials is implemented (#34, ADR 0014). Public-zone/resolver deployment policy remains #35.

Production DNS ownership checks require an explicit operator-selected resolver (#36, ADR 0015). Public-zone admission and deployment trust remain #37.

Public Suffix List admission is enforced for domain registration and proof refresh (#38, ADR 0016). Deployment resolver trust and ongoing list maintenance remain #39.

Manual and periodic DNS verification share a persistent distributed admission budget (#40, ADR 0017). PSL maintenance and deployed DNS trust remain #41/#42.

PSL snapshots are checked for integrity and freshness in CI and renewed through a reviewed candidate workflow (#41, [maintenance guide](docs/psl-maintenance.md)).

DNSSEC integration lab (#43): real BIND/Unbound signature validation in CI; see [lab guide](docs/dnssec-lab.md). Actual deployment acceptance remains #44.

Reusable DNS acceptance probe (#45): see [deployment acceptance](docs/dns-deployment-acceptance.md). Actual Docker/Azure release evidence remains #44.

Bounded exact-owner SPF/DMARC publication diagnostics are available (#46, ADR 0021). DKIM key lifecycle and effective authentication policy remain #47/#48.

DKIM RSA generation and authenticated private-key envelope primitives are implemented (#49, [DKIM keys](docs/dkim-keys.md)); persistent pending keys and signing remain #50/#51.

Pending DKIM key creation and listing with encrypted PostgreSQL persistence are implemented (#52, ADR 0023). Enable explicitly with externally supplied KEK; selector activation and signing remain #51.

Pending DKIM keys now support bounded DNS selector publication verification (#53, ADR 0024); activation and signing remain disabled.

DKIM keys now support atomic activation, rotation and irreversible revocation (#54, ADR 0025); actual MIME signing remains #55.

Internal MIME DKIM signing and independent wire-format verification are implemented (#56, [DKIM signing](docs/dkim-signing.md)); dispatch authorization and restricted key access remain #57.

Restricted DKIM signing snapshots and post-sign version fencing are implemented (#59, ADR 0027). No runtime dispatch registration or SMTP authorization yet.

Opt-in active DKIM selector refresh uses durable leases and the shared DNS worker budget (#61, ADR 0028). Dispatch authorization remains #62.

Managed sender identity address and current domain eligibility contract (#63, ADR 0029); PostgreSQL sender/group persistence and administration remain #27. No public send or SMTP handoff.

Internal PostgreSQL managed sender persistence, lifecycle and audit (#64, ADR 0030; schema 19). Add restricted grants per database-runtime.md. Groups, HTTP administration and dispatch remain open.

Internal sender group persistence and explicit membership with version fencing (#65, ADR 0031; schema 20). No group grants or public dispatch yet.

Sender and group administration REST API (#66, ADR 0032): [API guide](docs/sender-administration.md). No public send or API keys yet.

API-key credential and explicit grant primitives (#67, ADR 0033), including disabled-group denial; persistence and issuance/authentication endpoints remain #28.

Internal API key metadata, immutable digest/grants and atomic issuance (#68, ADR 0034; schema 21). No HTTP issuance/authentication, rotation/revocation or dispatch yet.

Internal API key rotation and irreversible revocation (#69, ADR 0035; schema 22). Dedicated authentication and HTTP remain open.

Internal dedicated API key authentication and shared attempt admission (#70, ADR 0036; schema 23). No public HTTP or dispatch yet.

Internal current API key send authorization and versioned fence (#71, ADR 0037; schema 24). No public send or transport handoff yet.

Internal distributed send admission per tenant and API key (#72, ADR 0038; schema 25). No public send or durable enqueue yet.

Administrative API key HTTP endpoints (#73, ADR 0039): [API guide](docs/api-key-administration.md). No public send endpoint.

Internal bounded API key ingress admission (#74, ADR 0040; schema 26). No public send registration.

Bounded plain-text submission domain contract and deterministic idempotency fingerprint (#75, ADR 0041): [submission contract](docs/email-submission.md). No durable outbox or public send yet.

Internal durable outbox enqueue with atomic quota/idempotency (#76, ADR 0042; schema 27). No worker, HTTP or transport yet.

Internal outbox worker lease lifecycle and bounded retries (#77, ADR 0043; schema 28). No hosted worker or SMTP yet.

Internal tenant recipient suppression enforced at enqueue and handoff (#78, ADR 0044; schema 29). No public suppression HTTP or bounce ingestion yet.

Internal scoped outbox status metadata (#79, ADR 0045; schema 30). SMTP acceptance is not final delivery; no public status route yet.

Internal trusted recipient bounce feedback and hard-bounce suppression (#80, ADR 0046; schema 31). No public feedback ingestion yet.

Internal bounded outbox retention and idempotency horizon (#81, ADR 0047; schema 32). No hosted maintenance schedule yet.

Tenant suppression administration HTTP (#82, ADR 0048): [API guide](docs/recipient-suppression-administration.md). No removal or hold release.

Audited manual suppression release (#83, ADR 0049; schema 33). Hard bounce/legacy exclusions and overflow holds remain protected.

Durable overflow bounce evidence and explicit hold reconciliation (#84, ADR 0050; schema 34). Incomplete holds remain blocked.

Opt-in hosted outbox retention (#85, ADR 0051): dedicated role validated at startup; bounded maintenance cycles. Disabled by default.

Bounded MimeKit composition and explicit transport port (#86, ADR 0052). No SMTP connection or public send yet.

Internal MailKit trusted TLS relay adapter (#87, ADR 0053). No hosted dispatch or public send yet.

Positive loopback SMTP TLS and independent captured-wire DKIM acceptance lab (#88, ADR 0054), executed in backend CI.

Isolated real Postfix TLS/Maildir acceptance lab (#89, ADR 0055): see docs/postfix-acceptance.md. Not a production relay.

Atomic DKIM revision fence at durable handoff (#90, ADR 0056; schema 35). No hosted dispatch yet.

Trusted single-message dispatch orchestration (#91, ADR 0057): claim, compose, sign, fenced begin, SMTP once and terminal completion. Not hosted yet.

Opt-in hosted SMTP dispatch (#92, ADR 0058), disabled by default; see database-runtime.md for role and relay configuration.

Hosted outbox-to-Postfix end-to-end acceptance (#93, ADR 0059) in isolated CI lab.

Bounded machine-readable DSN classification and trusted correlation contract (#94, ADR 0060); no live acquisition or public ingestion yet.

Durable opaque feedback correlation (#95, ADR 0061; schema 36). No live DSN acquisition yet.

Opt-in SMTP DSN negotiation and durable ENVID (#96, ADR 0062); live trusted collection remains pending.

Bounded MIME DSN extraction and independently attested outcome matching (#97, ADR 0063); collector not yet implemented.

Authenticated relay attestation frame and DSN intake (#98, ADR 0064); collector and acquisition channel not yet enabled.

Opt-in Linux private DSN intake socket (#99, ADR 0065); no public HTTP route or real Postfix collector yet.

Positive hosted DSN intake acceptance against PostgreSQL (#100, ADR 0066), using synthetic authenticated relay evidence.

Schema 37 enforces hard-bounce non-release metadata invariant (#101, ADR 0067), regression identified by hosted acceptance #100.

Collector-side attestation producer and private socket delivery client (#102, ADR 0068); actual Postfix evidence source remains pending.

Postfix queue/outcome snapshot evidence adapter (#103, ADR 0069); protected live capture and real-version acceptance pending.

Real Postfix deferred queue snapshot acceptance lab (#104, ADR 0070); synthetic matching DSN, production collector remains pending.

Bounded collector packet spool with restart recovery, retry and quarantine (#105, ADR 0071); no live collector registration yet.

Actual permanent DSN acceptance lab (#106, ADR 0076), production capture remains pending.

Collector pipeline composition (#107, ADR 0079): independently verified evidence, bounded packet spool and private local delivery; live capture and executable host remain pending.

Supervised bounded collector delivery pump (#108, ADR 0080); explicit scheduling only, no executable daemon or live capture.

Standalone delivery-only collector (#109, ADR 0081): build/run `src/backend/DsnCollector` with six positional arguments: collector ID, return path, absolute spool directory, absolute socket directory, absolute credential file, delay seconds (1–30). Provision three separate private directories (0700) and a raw 32-byte high-entropy key file (0600) matching the receiver. The operator must protect ownership, ancestors and file replacement. No input ingestion or deployment registration; do not run a competing spool owner.

Collector process lifecycle acceptance (#110, ADR 0082) is included in backend CI; synthetic private configuration only.

Real Postfix permanent DSN through standalone collector and authenticated socket (#111, ADR 0083); stub correlation/persistence, no production capture.

Hosted PostgreSQL intake with actual Postfix lab DSN and standalone collector (#112, ADR 0084); explicit isolated fixture token bridge, no production capture.

Native outbox ENVID to Postfix and hosted PostgreSQL acceptance (#113, ADR 0085); no feedback-token rewrite in native lab scenario.

Private Postfix original-generation consistency ledger (#114, ADR 0086); bounded immutable bindings, no production capture.

Atomic original envelope retention in private generation ledger (#115, ADR 0087), compatible with legacy digest-only bindings.

Original-generation-bound structured outcome retention (#116, ADR 0088); private immutable defer/bounce snapshots, no production capture.

Bounded append-only original-generation outcome history (#117, ADR 0089), legacy slot zero preserved.

Explicit offline quarantine of interrupted generation ledger publications (#118, ADR 0090), never automatically promoted or deleted.

Explicit bounded batch quarantine of interrupted ledger publications (#119, ADR 0091); no automatic promotion/deletion.

Offline read-only Postfix ledger inventory (#120, ADR 0092), private recovery selectors and aggregate counts/bytes.

Standalone offline Postfix ledger administration executable (#121, ADR 0093), aggregate inventory by default and explicit private hold selectors.

Conservative offline retention assessment (#122, ADR 0094); dry-run only, independently verified closure and minimum hold.

Protected deterministic archive copy of eligible Postfix generations (#123, ADR 0095), source unchanged.

Independent read-only archive verification (#124, ADR 0096), no source ledger or extraction.

Persistent verified archive receipts and generation seals (#125, ADR 0097); source retained, no new outcome slots.

Persistent pre-retirement identity reservation (#126, ADR 0098); retained source and receipt required, no deletion.

Explicit archived generation retirement with persistent identity tombstone (#127, ADR 0099); custody confirmation required, no automatic recovery.

Explicit verified recovery of interrupted Postfix generation retirement (#128, ADR 0100); committed marker and archive custody required.

Offline ledger capacity reporting and full identity-slot boundary acceptance (#129, ADR 0101).

Full-density ledger scan acceptance and diagnostics (#130, ADR 0102), no persistent evidence cache.

Isolated native permanent bounce spool capture acceptance (#131, ADR 0103), not production acquisition.

Actual mixed Postfix DSN correlated with retained native bounce through collector (#132, ADR 0104).

Native mixed Postfix fenced outbox to hosted PostgreSQL acceptance (#133, ADR 0105), no native token rewrite.

Explicit collector staging from exact retained Postfix outcome (#134, ADR 0106); no production capture or automatic re-attestation.

Outstanding retained DSN duplicate reservations (#135, ADR 0107); no dedup after acknowledged removal.

Compact applied receipts for retained DSN reservations (#136, ADR 0108); bounded, no automatic eviction.

Explicit offline recovery of committed DSN receipt overlap (#137, ADR 0109); no temporary promotion.

Offline collector spool capacity and interrupted receipt inventory (#138, ADR 0110).

Conservative offline receipt retention assessment (#139, ADR 0111); no deletion or capacity release.

Protected deterministic receipt archive copy (#140, ADR 0112); original dedup reservation retained.

Independent read-only receipt archive verification (#141, ADR 0113); no retirement or capacity release.

Atomic archived receipt retirement with persistent duplicate reservation (#142, ADR 0114).

Protected offline Postfix capture registration (#143, ADR 0115).

Offline retained DSN staging executable (#144, ADR 0116).

Opt-in public HTTPS email submission and status API (#145, ADR 0117); see docs/public-email-api.md.

.NET client SDK of that API, with safe retries, attachments and webhook verification (specification 010, ADR 0293, #293): see [docs/dotnet-sdk.md](docs/dotnet-sdk.md). Built and tested locally; not published to NuGet and not licensed yet.

Opt-in mail programs: IMAP and authenticated SMTP submission with app passwords (specification 009, ADR 0271); see [docs/mail-authentication.md](docs/mail-authentication.md). Tried with standard client libraries, not yet with Outlook, Thunderbird or Apple Mail.

Opt-in email templates: versioned, tenant-scoped, sent by ID and variables (specification 011, ADR 0266); see [docs/email-templates.md](docs/email-templates.md). Managed, previewed and test-sent in the portal; off until the operator switches them on.

Non-root application and collector container packaging (#147, ADR 0119): [container deployment preparation](docs/container-deployment.md).

Public HTTPS-to-hosted-Postfix acceptance (#148, ADR 0120) extends the isolated CI relay lab.

Supervised protected capture inbox (#149, ADR 0121).

Limited runtime database readiness (#150, ADR 0122): `/api/ready` distinct from liveness.

Private operator-provisioned Compose topology (#151, ADR 0123): see docs/container-deployment.md.

Protected inbox diagnostics (#152, ADR 0124).

Native mixed Postfix DSN supervised inbox acceptance (#153, ADR 0125).

Protected staged capture archive copy and verification (#154, ADR 0126).

Explicit release of archived capture inbox slots (#155, ADR 0127).

Offline private deployment preflight (#156, ADR 0128).

Isolated Mailpit compatibility acceptance (#157, ADR 0129).

Explicit trusted public proxy (#158, ADR 0130) and optional NGINX HTTPS edge (#159, ADR 0131).

Read-only TLS deployment acceptance probe (#160, ADR 0132).

Bounded public API concurrent work and cooperative deadlines (#161, ADR 0133).

Authenticated SMTP relay security acceptance without DATA (#162, ADR 0134).

Raw URI and aggregate NGINX ingress admission hardening (#163, ADR 0135).

Aggregate public API operational metrics and redacted failures (#165, ADR 0136).

Production relay authentication and dedicated Postfix reference policy (#166–#167, ADR 0137–0138).

Offline backup artifact manifests and disaster recovery preparation (#168, ADR 0139): [backup and recovery](docs/backup-recovery.md).

Offline restored database capability verification (#169, ADR 0140).

Conservative offline restored collector state verification (#170, ADR 0141).

Immutable local/Azure/S3 artifact storage (#172–#174), worker telemetry and opt-in OTLP metrics (#175, #177), and [Expo/Tamagui administrative portal](docs/frontend.md) (#176).
