# ADR 0264 — Azure relay installation with economy access

Status: accepted for the access design (product owner, 2026-12-24); the remaining choices are proposed until reviewed. Issue #290. Amends the access defaults of specs 006 and 007.

The product owner decided on 2026-12-26 that AKS replaces this installation ([ADR 0274](0274-azure-kubernetes-installation-and-scaling.md)); it stays the only installer until the Kubernetes one exists.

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

## Amendment, 2026-12-25: optional mail server

Status: the VM, its size and the unchanged web access are product-owner decisions of 2026-12-25; the rest is proposed until reviewed.

### Decision

- Web portal, API and their workers stay on Container Apps as above. The mail roles (`mx`, `imap`, `submission`, optionally `delivery`) and ClamAV run as containers on one Linux VM (8 GB) with a static public IPv4 address. Off by default: without it the relay installation gets no VM and no new cost.
- Containers with Docker Compose, started by one systemd unit, instead of an orchestrator or a load balancer: client addresses are preserved and there is one machine to replace.
- The installer deploys through the management API (run command). No SSH from the Internet and no runner in the network. Settings written on the server hold no secret.
- The hosts use managed identities for the database (Entra token, one identity per capability), Blob and the registry. Keys are read from the vault at every start into files in memory.
- Certificates: one Let's Encrypt certificate for the server's names, HTTP-01 with certbot on port 80.
- Stored mail goes to a container of the existing storage account, encrypted by the applications; container and key outlive the server.
- Outbound port 25 is blocked on most subscriptions, so direct delivery is a separate switch and the relay stays the way out by default. This replaces, for this installation, the external delivery host of 007-PD-03.
- The bounce host is the full `mx` role; a bounce-only deployment (007-FR-017) is not offered.

### Consequences

A single VM is a single point of failure for receiving and mailbox access. All identities of the VM are within reach of every mail container that may reach the metadata service (all but the scanner and the resolver), so the hosts are not isolated from each other. About EUR 65 a month in West Europe. Not run against a real subscription.
