# ADR 0275 — One Helm chart, AKS Terraform and one installer

Status: implemented and rehearsed on a disposable cluster with stand-ins for Azure; nothing has run on a real subscription. Implements [ADR 0274](0274-azure-kubernetes-installation-and-scaling.md). Supersedes the installation of [ADR 0264](0264-azure-relay-installation-economy-access.md) (Container Apps plus one mail VM): `infra/azure/install` and its mail VM script are removed. No real installation of it is known, so there is no migration path.

## Decision

`tools/azure/install.py` is the only install and upgrade command. It applies `infra/azure/aks` (Terraform), builds the images, and releases `deploy/helm/rystem-mail`, the one chart of 007-PD-13. Settings are a preset (`economy` or `high-availability`, `tools/azure/presets`) overridden field by field; unknown and inconsistent settings are refused before anything is created, and the chart refuses replica limits whose database pools exceed `max_connections`.

**Certificates.** cert-manager with ACME DNS-01 in one Azure DNS zone (`dns_zone_id`), signed in with workload identity. Names outside the zone delegate their challenge with a `CNAME`. DNS-01 needs no port 80 and works before any address record exists. NGINX sidecars and mail listeners read renewed files without a restart.

**Public ports.** `LoadBalancer` services with `externalTrafficPolicy: Local`, so the applications see the client's address. No ingress controller: the NGINX edges of `deploy/nginx` stay sidecars and terminate TLS. The portal is public unless `portal_ip_ranges` is set; the list is applied to the load balancer and again in NGINX.

**Secrets.** An init container reads the latest Key Vault versions into a memory volume. The only Kubernetes `Secret` objects are cert-manager's certificates and account key. No CSI driver: its files are symbolic links, which the applications refuse. Delivery has its own secrets identity, so the public mail listeners cannot read the DKIM wrapping key.

**Autoscaling.** CPU for portal, API and user page; KEDA `metrics-api` for open connections (mx, imap, submission) and due deliveries (dispatch, delivery). The installer installs KEDA 2.21.2 and cert-manager 1.22.0 itself, by digest. The AKS KEDA add-on is not used: up to 2.19 the scaler adds up the figures of every service in the namespace ([kedacore/keda#7641](https://github.com/kedacore/keda/issues/7641)), which the rehearsal reproduced, and the add-on of Kubernetes 1.36 is 2.19.

**Network.** Default deny in the namespace. Only the delivery pods may open port 25; only the portal and dispatcher may reach relay ports; only the mail listeners reach ClamAV; only the autoscaler reaches the metrics ports. All egress leaves through a NAT gateway with one static address.

**Database changes.** When a release changes images or what the grant job grants, the installer first scales every database user to zero, then runs the jobs and the new version. Senders retry; the public API is unavailable for that window. A release that was interrupted is rolled back or removed on the next run.

**Sizing.** The economy preset starts one `Standard_D4as_v5` node and may add a second. Microsoft recommends at least two nodes for a system pool; one is a cost choice the operator can override. Maximum replicas and nodes are the spending cap.

## Rejected

- Ingress NGINX (retired), Application Gateway or Front Door: cost, and mail ports need a layer 4 load balancer anyway.
- HTTP-01: needs port 80 and published address records before the first certificate.
- Secrets Store CSI driver: symbolic links, and a copy as Kubernetes `Secret` for environment variables.
- The AKS KEDA add-on, for the reason above; it can return once AKS offers 2.20 or later.

## Consequences

- cert-manager and KEDA are upgraded by the installer's pinned versions, not by AKS.
- The installer needs `kubectl`, `kubelogin` and Helm on the operator's machine, and the operator's address in the API server's authorized ranges.
- Mail scanning needs about 2 GiB of memory per ClamAV replica.
- Whether outbound port 25 passes a NAT gateway is not confirmed by Microsoft's documentation; direct delivery must be checked on the real subscription before it is relied on. The relay path does not depend on it.
- `infra/azure/network` and the App Service option (ADR 0236) are older separate work and are not part of this installation.
