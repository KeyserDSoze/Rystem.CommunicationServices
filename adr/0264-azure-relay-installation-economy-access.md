# ADR 0264 — Azure relay installation with economy access

Status: accepted for the access design (product owner, 2026-12-24); the remaining choices are proposed until reviewed. Issue #290. Amends the access defaults of specs 006 and 007.

## Decision

- The sending API and the administration portal use Azure Container Apps external ingress. The portal has an operator IP allow list and mandatory MFA. There is no Application Gateway, web application firewall or VPN.
- A custom API host name uses a free managed certificate. The portal keeps the platform host name, because managed certificates do not work behind IP restrictions.
- A separate Terraform root, `infra/azure/install`, leaves the acceptance root unchanged. A workstation installer uses only the management API; jobs inside the network handle secrets and the database.
- The prepare job creates the database as the Entra administrator, not Terraform: a database created through Azure may belong to another role, on which grants only warn.
- NGINX containers reuse `deploy/nginx` and reach the application over verified loopback TLS. DNS uses a validating Unbound container.

## Proposed, to review

- Basic container registry with a public endpoint that requires an Entra sign-in (relaxes 007-FR-004).
- Terraform state on the operator's computer instead of protected remote state (relaxes 007-FR-003).
- One replica per application and the smallest burstable database.
- Traffic from the Container Apps ingress to the NGINX container stays inside the environment without TLS.
- DNSSEC: invalid signatures are rejected and unsigned domains are accepted.

## Consequences

Fixed cost is much lower. There is no web application firewall or high availability, the portal has a public address, losing the local state requires manual import, and schema upgrades need a maintenance window. Nothing has run against a real Azure subscription.
