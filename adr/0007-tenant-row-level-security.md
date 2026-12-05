# ADR 0007 — Scoped PostgreSQL role and row-level isolation

Status: accepted as an incremental security boundary (#18, parent #17). Not a production release.

Migration 005 enables RLS on tenants, administrators, admin_sessions, administrator_audit and organization_audit. Every policy uses a transaction-local rystem.tenant_id UUID; missing or empty scope denies visibility and writes, and a mismatched scope denies foreign rows. A restrictive insert policy additionally denies creating bootstrap administrators through non-owner roles. Existing owner/superuser paths bypass RLS intentionally during the transition; FORCE ROW LEVEL SECURITY is not enabled.

TenantDatabase creates a separate pooled data source when ConnectionStrings:PostgresTenant is set. Every scoped operation starts a transaction, sets tenant context with set_config(..., true) from the server-validated identity, and disposes the transaction/connection on success or error. This prevents a pooled connection from retaining another tenant's context. Membership reads/writes and current-organization reads use this adapter. Membership retains tenant predicates and actor/version revalidation inside the write transaction.

The configured scoped role must be non-owner, non-superuser, without BYPASSRLS, CREATEROLE, CREATEDB, ownership membership or CREATE privilege on the schema. Startup validates these attributes and the presence of the five RLS-enabled tables. Operators grant only the needed table/column privileges, not schema migration or audit update/delete. See docs/database-isolation.md. The role and its credentials are provisioned outside application code.

RLS with a custom setting is a defense against missing tenant predicates, not a sandbox for arbitrary SQL or compromised database credentials; the service is trusted to set the authenticated scope. Separate role grants still require deployment verification. Startup migrations, bootstrap, authentication, session lookup/creation/revocation, password replacement and cross-tenant provisioning still use the existing privileged connection. Without PostgresTenant the adapter falls back to the existing data source for compatibility, so table-owner access is not isolated by RLS. #19 must eliminate privileged runtime access and enforce safe configuration before production.

Tests use an actual PostgreSQL login with a random non-owner role and schema. Verify missing context, own-tenant rows, denied foreign writes, pooled transaction context reset, role selection during HTTP membership creation, and rejection of owner configuration.

Update (#20): ADR 0008 supersedes the transitional production configuration. The HTTP host uses an EXECUTE-only auth role and separate tenant role; offline initialization holds the owner credentials. Development/Testing retain the compatibility path. See docs/database-runtime.md.
