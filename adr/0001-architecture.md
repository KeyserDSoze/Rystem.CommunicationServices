# ADR 0001 — Portable modular monolith

Status: accepted; incremental implementation. Issue #2. Superseded in part by ADR 0250 (inbound mail) and ADR 0252 (in-house SMTP and IMAP servers).

Use .NET 11, one Communication bounded context with Domains, Business, Infrastructures, Applications. Dependencies point inward; API and adapters are composition roots. React Native Web with Expo/Tamagui and i18next EN/IT, responsive PWA and light/dark. NGINX serves static export at / and forwards /api unchanged to loopback ASP.NET Core in the same application container. Supervise processes; expose one HTTP port; production TLS at trusted ingress.

PostgreSQL is the source of truth. Tenant IDs from authenticated identity, composite tenant-aware keys and foreign keys, tenant-scoped queries and database isolation defense in depth. Outbox and idempotency in PostgreSQL. Separate workers may scale later.

Storage port: S3-compatible open-source implementation on-premises (candidate: SeaweedFS, validate release/license), Azure Blob on Azure. Telemetry via OpenTelemetry, local collector/Grafana or Application Insights. No required Azure dependency. Docker Compose for local services, Terraform for Azure App Service or Container Apps. Deployment images only after CI passes.

Use transport adapter: MailKit with authenticated relay (TLS required), optional Postfix for direct MX delivery on networks with permitted TCP/25. Development uses Mailpit sink only. Azure port 25 constraints: https://learn.microsoft.com/en-us/troubleshoot/azure/virtual-network/troubleshoot-outbound-smtp-connectivity . No custom SMTP protocol implementation.

Tradeoff: single app container simplifies deployment but couples UI/API releases. Keep storage, SMTP, telemetry and certificate providers behind ports. No inbound mailbox/IMAP in first release.

The initial implementation contains the domain authorization policy, four backend projects, an ASP.NET Core host exposing liveness and bootstrap administrator authentication, and CI. Business and Infrastructures now contain administration bootstrap/password replacement use cases and PostgreSQL persistence; see ADR 0003. Startup and HTTP authentication are wired; see ADR 0004. Organization provisioning and tenant-aware authentication are implemented (ADR 0005); production ingress, membership lifecycle and database isolation defense in depth remain open. Remaining components tracked in #3–#10.

Update (#16): tenant administrator membership and transactional status-change audit are implemented (ADR 0006); database roles/isolation and broader lifecycle remain #17.
