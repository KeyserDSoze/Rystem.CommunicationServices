# Terraform state and deployment gates

Issue #205, ADR 0176. The current root is a planning scaffold, not an authorized cloud deployment. Keep every cloud environment in a separately reviewed subscription/resource group, state key and identity. The synthetic example is not a deployment input.

## State bootstrap (operator-managed, not created by this root)

Before any real plan/apply, independently provision a dedicated Azure Storage account/container for Terraform state, with private network access, Microsoft Entra authentication, shared-key access disabled, versioning, soft delete, appropriate backup and independent recovery verification. Do not use the application Blob account as state storage. Restrict its data-plane permissions to an approved deployment principal at container scope; do not grant the serving or image-pull identities any state access. Review private endpoint and DNS reachability from the deployment runner. Azure Blob leases provide state locking; never bypass locking or force-unlock unless ownership and recovery have been independently established.

Review and add a backend block for AzureRM and explicit nonsecret backend configuration (resource group, account, container and environment-specific key). Use Entra/OIDC authentication as appropriate for the runner; do not place secrets, SAS tokens, credentials or sensitive connection values in backend configuration, CLI flags or files committed to Git. Review the backend schema against the pinned Terraform version. This repository does not yet configure that backend or bootstrap the state store. Existing CI uses mock providers and a local ephemeral backend only, with no Azure login.

State and plan files are sensitive even when Terraform outputs are not: provider-computed account keys, connection strings or instrumentation details may be retained. No state/plan artifacts, raw state output or debug logs in CI. Protect backups, lock access, review recovery, and never rely on .gitignore alone. Use separate deployment and read-only review roles, short-lived credentials, and an independently reviewed provider lock and action versions.

## Staged acceptance

1. Confirm naming, subscription, tenant, provider registration, region availability, network CIDR conflicts, quotas, estimated costs and recovery requirements.
2. Run formatting, validation and mocked tests; review the provider lock. The combined fixture checks resource composition and rejects conflicting Entra tenant inputs, but does not validate real Azure API behavior.
3. Establish private state and runner access, review the actual plan (including replacements and role assignments) in a protected environment, then obtain explicit approval before applying. The resource group and selected data resources have prevent_destroy; it is not an Azure resource lock or backup. Removing the resource block can remove the guard.
4. Verify private DNS/endpoint routing, no unintended public reachability, distinct pull/runtime identities and authorized operator groups. Validate PostgreSQL Entra token rotation and least-privilege SQL roles, secrets custody, registry pull from a private runner, storage access, and real backup restore.
5. Define private application runtime, data protection persistence, separate email/public and admin ingress, SMTP/DNS egress, TLS, authenticated redacted monitoring and rollback. No workloads or cloud resources have been created by the development session.

Never deploy an incomplete foundation or weaken network/authentication controls to get a plan or pull working. See [Azure deployment foundation](azure-deployment.md).
