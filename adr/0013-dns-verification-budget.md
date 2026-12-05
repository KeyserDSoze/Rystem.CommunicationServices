# ADR 0013 — Manual DNS verification budgets and resolver boundary

Status: accepted (#32, parent #30).

Manual verification is limited to ten reservations per tenant per fixed one-minute window, using the PostgreSQL clock and one persistent RLS-protected row per tenant. Reservation occurs only after the active tenant, current administrator/version, and enabled non-retired identity are checked. The tenant lock serializes reservations and lifecycle writes; the reservation and verification-version increment commit together before DNS I/O. Failed DNS queries and missing proof consume budget, as does a canceled request after reservation. No request-body tenant, client IP or resolver controls this budget. Requests with unknown or disabled domain IDs do not consume DNS budget. No background cleanup is necessary for the one-row-per-tenant window.

A process-wide non-queuing semaphore admits at most eight manual verification operations, including their database work and DNS I/O. Excess requests or exhausted tenant budget return 429 with Retry-After: 60. The semaphore releases on success, failure and cancellation. The tenant limit is shared across replicas and restarts; the semaphore is local to each process, not a global distributed concurrency cap. Fixed windows permit bursts around the boundary. The DNS adapter still imposes bounded timeout and no client cache.

DnsDomainResolver uses the system resolver by default. An explicit endpoint constructor supports trusted composition and controlled integration tests; it is not exposed as HTTP configuration. Loopback UDP tests exercise actual DNS message parsing by DnsClient.NET 1.8.0, exact-owner matching, concatenation of TXT segments, unrelated records, CNAME with target TXT, NODATA, NXDOMAIN and SERVFAIL. The server is a deterministic test fixture, not a live recursive resolver. DNS errors do not extend freshness, while confirmed missing proof clears it. Deployment DNSSEC, public/private zone policy, TCP fallback and real recursive resolver behavior still require verification.

Schema 11 introduces email_domain_query_windows and updates runtime privilege checks. Grant only SELECT, INSERT, UPDATE(started_at, attempts) to the tenant role. No auth-role table grants. The periodic refresh worker, durable schedule/leases, dedicated role, system audit and public-zone policy remain #33. SPF/DKIM/DMARC and signing remain #31. No production release or actual sending.

Update (#34): ADR 0014 implements opt-in periodic refresh with durable leases, dedicated worker role and system audit. #35 remains for public-zone policy and deployment DNS verification.

Update (#40): ADR 0017 adds a shared distributed logical-attempt budget in schema 13. Manual per-tenant and per-process limits remain.
