# Install on Azure

One command installs the platform (specification [007](../specs/007-deployment/spec.md)) on Azure Kubernetes Service (AKS) in your subscription, and updates it later. Design: [ADR 0274](../adr/0274-azure-kubernetes-installation-and-scaling.md) and [ADR 0275](../adr/0275-aks-chart-terraform-and-installer.md). By default it sends through your mail relay; a [mail server](#mail-server-optional) that receives mail and serves mailboxes can be added.

> Tested offline (mocked Terraform, chart and installer tests) and rehearsed on a local Kubernetes cluster with stand-ins for Entra ID, Key Vault, Blob Storage and PostgreSQL. It has **not** been run against a real Azure subscription. Use a dedicated subscription or resource group and synthetic data for the first run.

## What you get

| Part | Reachable from |
|---|---|
| Public sending API `https://api.<domain>` | The Internet, over TLS |
| Administration portal `https://portal.<domain>` | The Internet, over TLS, with mandatory second factor; optionally only listed addresses ([public portal](#the-portal-is-public)) |
| Mail server and page of mail users (optional) | The Internet: ports 25, 465, 587, 993 and `https://user.<domain>` |
| Kubernetes API | Your operator IP addresses, with Entra ID sign-in |
| PostgreSQL, Key Vault, key and mail storage | Only inside the virtual network |
| Container registry | Entra ID sign-in only (it holds the built public code) |

Everything runs in the cluster: one Helm chart (`deploy/helm/rystem-mail`), with cert-manager for certificates and KEDA for scaling on connections and queued mail. All outgoing connections leave through a NAT gateway with one fixed public address.

## Presets and monthly cost

Two presets set nodes, database and replicas; every value can be [overridden](#settings).

| | `economy` (default) | `high-availability` |
|---|---|---|
| Nodes `Standard_D4as_v5` (4 vCPU, 16 GiB) | 1, up to 2 | 2, up to 5, in zones 1–3 |
| Cluster tier | Free (no SLA) | Standard (API server SLA) |
| PostgreSQL | `B_Standard_B2s` | `GP_Standard_D2ds_v5` with standby in another zone |
| Replicas per service | 1, scaling up to 2 or 3 | at least 2, scaling up to 3–6 |

West Europe, EUR, without VAT, 730 hours, from the [Azure retail prices API](https://prices.azure.com/api/retail/prices) (queried 2026-12-26). Prices change and differ by region and agreement.

| Item | Economy | High availability |
|---|---|---|
| Nodes (€0.1896/h each) | €138.41 | €276.82 |
| Node disks, Premium P6 (€10.23 each) | €10.23 | €20.47 |
| AKS tier (Standard €0.0912/h) | €0 | €66.58 |
| PostgreSQL compute (B2s €0.0726/h; D2ds_v5 €0.1932/h, twice with standby) | €53.00 | €282.07 |
| PostgreSQL storage, 32 GiB (€0.1248/GiB) | €3.99 | €7.99 |
| NAT gateway (€0.041/h) | €29.93 | €29.93 |
| Standard load balancer, up to 5 rules (€0.0228/h) | €16.64 | €16.64 |
| Public IPv4 addresses: outgoing, portal, API (€0.0046/h each) | €10.07 | €10.07 |
| Two private endpoints: vault and storage (€0.0091/h each) | €13.29 | €13.29 |
| Basic container registry (€0.1519/day) | €4.62 | €4.62 |
| Private DNS zones (three) and the public zone (€0.46 each) | €1.82 | €1.82 |
| Application logs (first 5 GB a month free, then €2.73/GB) | €0 (capped at 0.15 GB a day) | up to €27 (capped at 0.5 GB a day) |
| **Total without mail** | **about €282** | **about €730–757** |
| Mail server: two more addresses, two more load balancer rules (€0.0091/h each), virus signature disks | +€20 | +€21 |
| **Total with mail** | **about €302** | **about €750–778** |

**The most you can spend on compute** is set by the maximum number of nodes and replicas. Each node the autoscaler adds costs about €149 a month: economy adds at most one (+€149), high availability at most three (+€446). Database, addresses and gateway do not grow by themselves.

Not included: data processed by the NAT gateway (€0.041/GB) and load balancer (€0.0046/GB), outbound transfer beyond Azure's free allowance, stored mail (€0.0179/GB), database backups larger than the provisioned storage, vault and registry operations (cents), the domain registration and your mail relay provider.

## Before you start

**Azure**

- A subscription where you are `Owner`, or `Contributor` plus `Role Based Access Control Administrator` (the installation creates role assignments).
- A **public Azure DNS zone**. Certificates are obtained through it. Your names may be in it or delegate to it ([DNS records](#dns-records)).
- vCPU quota of the `Standard Dasv5` family in the region, counting one spare node for upgrades: 12 for economy, 24 for high availability. New subscriptions often have 10.
- New subscriptions are often not offered PostgreSQL in some regions. Choose another region then.
- A subscription that runs on free credits may not allow registry builds; use `--local-build` with Docker then.

**Workstation** (Linux, macOS or WSL)

- [Azure CLI](https://learn.microsoft.com/en-us/cli/azure/install-azure-cli), signed in with `az login`
- [Terraform](https://developer.hashicorp.com/terraform/install) 1.9 or later (tested with 1.12.2)
- [`kubectl`](https://kubernetes.io/docs/tasks/tools/), [`kubelogin`](https://azure.github.io/kubelogin/install.html) and [Helm](https://helm.sh/docs/intro/install/) (tested with 3.19)
- Python 3.12 or later (patched 3.10.12+ and 3.11.4+ also work) and git
- A checkout of this repository without local changes: the images are built from the current commit

## Install

Create a settings file in a private folder, outside the repository, for example `~/rystem-azure/mail.json`:

```json
{
  "subscription_id": "00000000-0000-0000-0000-000000000001",
  "location": "westeurope",
  "name": "acme-mail",
  "operator_ip_ranges": ["203.0.113.10/32"],
  "domain": "example.com",
  "dns_zone_id": "/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/dns/providers/Microsoft.Network/dnsZones/example.com",
  "acme_email": "operations@example.com"
}
```

Then, from the repository:

```bash
python3 tools/azure/install.py ~/rystem-azure/mail.json
```

The installer:

1. checks the tools, the checkout, the settings (including that the replica limits fit the database), your sign-in and permissions, and asks for confirmation;
2. creates the network, cluster, database, vault, storage and registry (the first time about 15 to 25 minutes on Azure, not measured);
3. asks for the initial password of `admin` and stores it in the vault;
4. builds the images in the registry (six, eight with mail) and pins them by digest;
5. installs cert-manager and KEDA (fixed versions, by digest) and runs a job that creates the encryption keys;
6. asks you to publish any [DNS records](#dns-records) it could not create;
7. releases the chart: jobs map the managed identities to database roles, migrate and grant; then the applications start. The first release starts one portal replica, which creates the shared key ring, before scaling;
8. prints the addresses.

If a step fails, fix the cause and run the same command again. A release interrupted halfway (a closed terminal, for example) is cleared on the next run. New permissions can take some minutes to apply; Terraform is retried once.

### DNS records

Names below the zone of `dns_zone_id` get their address records from Terraform. For names elsewhere the installer prints two records per name and waits until you have published them:

```text
api.example.net                  A      <public address>
_acme-challenge.api.example.net  CNAME  api-example-net.<your Azure DNS zone>
```

The `CNAME` lets cert-manager answer the certificate challenge in your Azure zone, so later renewals need nothing from you. If a zone has CAA records, they must allow `letsencrypt.org`. Certificates are renewed automatically and picked up without restart.

## First sign-in

1. Open the portal address and sign in as `admin`, leaving the organization ID empty, with the initial password.
2. Set a new password, sign in again and enroll the second factor. Store the recovery codes.
3. Under *Platform delivery*, save your mail relay and test it.
4. Follow the [steps](getting-started.md#steps): domain, DNS records, DKIM, sender, API key, delivery method, test message.
5. To check delivery end to end, send a test from *Messages* to a mailbox you can read, confirm that it arrived (also look in spam), and send one request with your API key to check the public address.

## The portal is public

Customers' administrators must reach the portal from the Internet, so it is public unless you set `portal_ip_ranges`.

**What protects it**

- TLS 1.2 or 1.3, with `Strict-Transport-Security`, a strict content security policy, no framing, `__Host-` cookies and anti-forgery tokens.
- Every administrator must replace the first password and use a second factor.
- Sign-in attempts are limited in the database, per client address, per account and per unknown name, across all replicas. A browser that signed in before has its own limit, so attempts by others do not lock its user out.
- The edge in front of the application limits each client address to 20 requests a second and 16 connections, and each replica to 100 requests a second and 64 connections. The load balancer keeps the client's address, so limits apply to real clients.
- The portal serves no public API or mail user routes, and they serve no administration route.
- Containers run without root or privileges, and the network denies everything not needed.

**What still needs your review before customers rely on it**

- There is no web application firewall and no Azure DDoS Protection plan, only Azure's basic platform protection.
- Nothing alerts on failed sign-ins or unusual traffic. Watch the audit feed and the logs.
- No external penetration test has been done.
- The platform administrator's name `admin` is known. Someone can use up its limit and slow sign-ins from browsers that have not signed in before.
- The edge limits are per replica and grow with the number of replicas.
- Marketplace sign-in and licensing are not integrated.

To close the portal to all but listed addresses:

```json
"portal_ip_ranges": ["198.51.100.0/24"]
```

The list is applied by the load balancer and again by the edge. The public API and the mail ports stay public.

## Settings

Required: `subscription_id`, `location`, `name` (3–20 lowercase letters, digits and hyphens; names all resources), `operator_ip_ranges` (public addresses that may manage the cluster, where you run the installer), `dns_zone_id`, `acme_email` (accepts the [Let's Encrypt terms](https://letsencrypt.org/repository/)), and `domain` or `hostnames`.

| Setting | Meaning |
|---|---|
| `preset` | `economy` (default) or `high-availability`. Any field below overrides it. |
| `domain` | Names default to `portal.`, `api.`, `user.`, `mx.`, `imap.`, `smtp.` and `out.<domain>`. |
| `hostnames` | Own names: `portal`, `api`, `user`, `mx`, `imap`, `submission`, `egress` (direct delivery). |
| `portal_ip_ranges` | Addresses that may open the portal. Default: everyone. |
| `mail` | `{"enabled": true}` adds the [mail server](#mail-server-optional); `direct_delivery` and `egress_check_url` add [direct delivery](#outbound-port-25-and-direct-delivery). |
| `email_templates` | `true` offers [email templates](#email-templates). |
| `content_filter` | Outgoing mail is [checked for spam and abuse](content-filtering.md) by rspamd, on by default: `enabled`, `reject_score`, `refuse_when_unavailable`, `url`, `secret_header`, `overrides`. |
| `marketplace` | `{"enabled": true, "hub_url": ..., "entra_client_id": ...}` [sells the installation on the Azure Marketplace](#sell-on-the-azure-marketplace); `webhook_key_header` only if the hub does not use `X-API-Key`; `email_tag` only if the hub does not call sent e-mail `email_sent`. |
| `webhooks` | [Signed webhooks](webhooks.md) that tell customers' applications about their messages, on by default: `{"enabled": false}` turns them off. |
| `attachments` | [Files sent with the public API](#attachments), off by default: `{"enabled": true}` adds them, `{"accept": false}` stops taking new ones. |
| `spf_include` | SPF include of your relay provider, shown to organizations in their DNS setup. |
| `dns_providers` | DNS providers offered for one-click records: `azure_dns`, `cloudflare`, `route53`, `google_cloud_dns`. |
| `dns_provisioning_zone_ids` | Azure DNS zones the platform's own identity may write. Switches `azure_dns` on. |
| `cluster` | `kubernetes_version` (1.34–1.36), `sku_tier` (`Free` or `Standard`), `zones`, `system_pool` (`vm_size`, `min_count`, `max_count`, `os_disk_size_gb`), `user_pool` (the same, for a separate application pool; default none). |
| `database` | `sku`, `storage_mb`, `high_availability` (needs a `GP_` or `MO_` size and two zones), `pool_size` (connections per capability and replica, default 3), `max_connections` (needed only for a size the installer does not know). |
| `services` | Per service (`portal`, `api`, `user`, `dispatch`, `dns`, `retention`, `mx`, `imap`, `submission`, `delivery`, `clamav`, `rspamd`, `webhooks`): `autoscaling`, `min_replicas`, `max_replicas`, `cpu_target`, `connections_target`, `backlog_target`; for `clamav` also `storage`, `storage_class`. |
| `resources` | Container `requests` and `limits` per service, and for `edge`, `unbound`, `job`. |
| `high_availability` | Spread replicas over nodes and zones. |
| `log_daily_quota_gb` | Daily cap of application logs, kept 30 days; `null` disables them. |
| `acme_server` | Another ACME directory, such as Let's Encrypt staging for a first test. |
| `tags` | Tags of the Azure resources. |

Unknown settings and combinations that cannot work are refused before anything is created.

For example, a high-availability installation with a smaller node maximum and no portal autoscaling:

```json
"preset": "high-availability",
"cluster": {"system_pool": {"max_count": 3}},
"services": {"portal": {"autoscaling": false, "min_replicas": 2, "max_replicas": 2}}
```

### Email templates

```json
"email_templates": true
```

Run the installer again. The grant job also grants the template send functions and the portal and API are switched on; the applications stop for that update like for any [update](#update). To switch templates off, set `false` and run it again. Stored templates and accepted messages stay. See [email templates](email-templates.md#in-the-portal).

### Attachments

```json
"attachments": {"enabled": true}
```

Applications can then [upload files and send them](public-email-api.md#attachments), with or without the mail server. The installer adds the virus scanner (`clamav`, about 2 GiB of memory and a 4 GiB disk per replica, shared with the mail server), gives the public API and the services that send access to the content storage and its key, and has the `retention` service remove the files nothing needs. Uploads use the public API address; nothing else is published. Each organization sets its own [limits and virus check](attachment-policy-administration.md).

To stop using them, first set `"attachments": {"enabled": true, "accept": false}` and run the installer: new files and messages with files are refused, queued messages still leave and stored files are still removed. The files of a message are erased 30 days after it finishes. Then set `"enabled": false` and add `--remove-attachments`; without the flag the installer refuses. This removes the access and, without mail, the scanner. The storage and its key stay, and so does whatever had not been erased yet.

### Sell on the Azure Marketplace

```json
"marketplace": {"enabled": true, "hub_url": "https://api.licensing.agic.it", "entra_client_id": "<application ID>"}
```

First register the product at Licensing Hub and the sign-in app in Entra ID ([marketplace](marketplace.md#set-it-up)). `hub_url` is public HTTPS on port 443. The installer asks once for the hub API key, the webhook key, the signing secret and the client secret (or reads `RYSTEM_MARKETPLACE_HUB_API_KEY`, `RYSTEM_MARKETPLACE_WEBHOOK_KEY`, `RYSTEM_MARKETPLACE_SIGNING_SECRET`, `RYSTEM_MARKETPLACE_ENTRA_CLIENT_SECRET`), keeps them in the key vault and lets each service read only its own. At the end it prints the webhook and redirect addresses to register. To replace a key, see [watch and troubleshoot](marketplace.md#watch-and-troubleshoot).

### Webhooks

Webhooks are on by default. A `webhooks` service sends them, one replica scaling up with the deliveries waiting; it may connect only to public addresses on TCP 443 and 8443, and no webhook may lead to the installation itself (its names, its public addresses or the API server of the cluster). The key that encrypts signing secrets (`webhook-secret-key`) is created once in the Key Vault and read by the portal and that service alone. `{"webhooks": {"enabled": false}}` removes the service and hides the portal page; recorded events and stored webhooks stay. See [webhooks](webhooks.md).

### One-click DNS records

```json
"dns_providers": ["cloudflare", "route53", "google_cloud_dns"]
```

Each organization then connects its own zone in the portal under *DNS connections*, with a credential limited to that zone ([DNS providers](dns-providers.md)). Credentials are stored encrypted with a key in the Key Vault. `azure_dns` alone offers connections with an application secret; `dns_provisioning_zone_ids` adds the platform identity, without any secret; assign each zone to an organization in the portal. No provider has been tried with a real account yet.

## Scaling and spending cap

| Service | Scales on | Economy | High availability |
|---|---|---|---|
| `portal`, `user` | CPU | 1–2 | 2–3, 2–4 |
| `api` | CPU | 1–3 | 2–6 |
| `dispatch`, `delivery` | due deliveries waiting | 1–2 | 2–4 |
| `webhooks` ([webhooks](webhooks.md)) | due webhook deliveries waiting | 1–2 | 2–4 |
| `mx`, `imap`, `submission` | open connections | 1–2 | 2–4 |
| `dns`, `retention` | fixed | 1 | 2 |
| `clamav` | fixed; CPU when autoscaling | 1 | 2–3 |
| `rspamd` ([content filter](content-filtering.md)) | CPU | 1–2 | 2–3 |

- Replicas are removed after five minutes of lower load. A removed pod takes no new work and finishes what is in flight; long IMAP sessions are closed after their drain time and mail programs reconnect.
- The node autoscaler adds nodes when pods do not fit. When `max_count` is reached, further pods wait.
- Every replica holds database connections. The installer computes the worst case and refuses replica limits that could exceed the database's `max_connections`.
- `autoscaling: false` keeps `min_replicas`. **One replica of everything is a supported installation**; restarts then interrupt that service briefly.

How the application behaves with several replicas: [running several replicas](scaling.md).

## Mail server (optional)

```json
"mail": {"enabled": true}
```

adds, on one public address:

| Service | Does | Port |
|---|---|---|
| `mx` | Receives mail for your domains and the delivery reports of sent mail | 25 |
| `imap` | Mail programs read mailboxes | 993 |
| `submission` | Mail programs send | 465, 587 |
| `clamav` | Scans mail for viruses; updates its signatures itself (about 2 GiB of memory per replica) | – |
| `user` | [Page of mail users](#page-of-mail-users), on its own address | 443 |

A DNSSEC-validating resolver runs beside the services that look up mail records. While the virus scanner is not available, mail that must be scanned is refused temporarily and sending servers retry.

After installing:

1. In the portal, an organization adds and verifies a domain, creates mailbox users and mailboxes, then turns receiving on under *Receiving domains* and publishes the `MX` record shown there ([mailboxes](mailboxes.md)).
2. For mail programs to send, the organization also needs a delivery method (the platform relay, or direct delivery), DKIM and a sender address ([mail programs](mail-submission.md)).
3. Test with synthetic mailboxes: receive from an outside provider, read with a mail program, send a reply.
4. To act on [spam complaints](spam-complaints.md), set the `mx` name as the bounce host under *Platform delivery*, register `fbl@<that name>` with the mailbox providers and list them there.

### Outbound port 25 and direct delivery

Azure [blocks outbound TCP 25](https://learn.microsoft.com/en-us/troubleshoot/azure/virtual-network/troubleshoot-outbound-smtp-connectivity) on most subscription types: it is open on Enterprise Agreement and MCA-E subscriptions, can be unblocked on Enterprise Dev/Test, and is blocked on all others (pay-as-you-go included).

To have it unblocked on a subscription that qualifies, open any of its virtual networks in the Azure portal, then **Diagnose and solve problems** → **Cannot send email (SMTP-Port 25)**. The answer is immediate and covers every virtual machine of the subscription: new ones at once, running ones after they are stopped and started.

> **Test it before you rely on it.** Outgoing connections of this installation leave through a NAT gateway. From a temporary AKS cluster behind one, in a Dev/Test subscription unblocked this way, port 25 of Gmail and Outlook answered (2026-12-29). Try the same on your subscription. The relay path needs no port 25.

- **Blocked:** receiving, IMAP and sending from mail programs work. Mail leaves through the mail relay you save in the portal. Leave `direct_delivery` off.
- **Open:** set

  ```json
  "mail": {"enabled": true, "direct_delivery": true, "egress_check_url": "https://<service that answers with the address it sees>"}
  ```

  and, after the installer ran, fill in the sending address under *Platform delivery* ([direct delivery](direct-mx-operations.md)): the public address it printed, local address `0.0.0.0`, EHLO name `out.<domain>`, and the SPF value it printed. Only the delivery pods may open port 25.

The installer sets the [reverse DNS](https://learn.microsoft.com/en-us/azure/dns/dns-reverse-dns-for-azure-services) of the outgoing address to the EHLO name once that name resolves to it; if it does not yet, run the installer again later.

### Page of mail users

Mail users are not administrators, so their [page](mail-user-page.md) is a separate service on `https://user.<domain>/user`. It serves only that page, the sign-in with an organization's identity provider and the automatic settings of mail programs.

- Organizations with an identity provider register `https://user.<domain>/api/user/oidc/callback` as its redirect address. Others send each user a one-time code from *Mailbox users*.
- The page holds the content key and may write the mail storage, because every new app password is announced in the user's Inbox. Its database login reads no mail, but someone who takes over this application could delete or overwrite stored content (deleted blobs stay recoverable for 30 days).
- Thunderbird's per-domain lookup (`autoconfig.<domain>`) is not offered.

### Keys, stored mail and backup

- Stored messages are encrypted by the applications and kept in the `mail-content` container of the installation's storage account. The key is the Key Vault secret `content-encryption-key`, created once and never replaced.
- **Without that key stored mail cannot be read.** It lives only in the vault. The vault has soft delete and purge protection; still, keep an offline copy, made by someone with access to the vault from inside the network, and protect it like the mail itself.
- Deleted blobs stay recoverable for 30 days. The database holds the mailboxes; restore database and storage together ([backup and recovery](backup-recovery.md)).

### Remove the mail server

1. Delete the `MX` records that point to it, and the SPF entries with its address.
2. Set `"mail": {"enabled": false}` (or remove `mail`) and run:

   ```bash
   python3 tools/azure/install.py ~/rystem-azure/mail.json --remove-mail
   ```

   Without the flag the installer refuses to remove it. The mail ports are closed first, then the mail and user page addresses are deleted and mailboxes are switched off in the portal. Domains, mailboxes, stored messages and keys stay; adding mail again brings them back, with new public addresses.
3. Delete the address records you published.

## Update

```bash
git pull
python3 tools/azure/install.py ~/rystem-azure/mail.json
```

Plan a maintenance window. When a new version or a change of mail or templates touches the database, the installer stops every service that uses it, runs the migration and grants, and starts the new version: the portal, API and mail are unavailable for some minutes, sending servers retry and API clients get connection errors. If the run fails in between, the services stay stopped until a run succeeds. There is no automatic rollback; the database keeps 35 days of [point-in-time restore](https://learn.microsoft.com/en-us/azure/postgresql/flexible-server/concepts-backup-restore), and restoring it needs the procedure in [backup and recovery](backup-recovery.md) with mail sending stopped.

AKS installs Kubernetes patch versions and node images by itself, one node at a time; with one node or single replicas this interrupts services briefly. cert-manager and KEDA are updated by the installer.

## Keep safe

- `<name>.tfstate` (and `.backup`) next to your settings file describes the installation. It contains no application secret, but keys of the log workspace and storage account. Keep it private and backed up: without it the installer cannot update the installation.
- `<name>.kubeconfig` holds no credential; `kubectl` signs in with your Azure CLI.
- The Key Vault holds the keys that decrypt DKIM private keys, relay passwords, webhook signing secrets and, with mail or attachments, stored mail and files. It has soft delete and purge protection.

## Troubleshooting

```bash
export KUBECONFIG=~/rystem-azure/acme-mail.kubeconfig
kubectl -n rystem get pods
kubectl -n rystem logs deploy/api -c application
kubectl -n rystem logs job/db-migrate
kubectl -n rystem get certificate
kubectl -n rystem describe certificate portal
```

Application logs are also kept in the Log Analytics workspace `acme-mail-logs`.

- **The installer cannot reach the cluster:** your public address is not in `operator_ip_ranges`. Change it and run the installer again.
- **A certificate stays not ready:** check the DNS records and CAA; `kubectl -n rystem describe certificaterequest` names the reason. Let's Encrypt allows only a few failed attempts per hour.
- **Pods stay `Pending`:** the nodes are full. Raise `max_count` or lower replicas.
- **A test message stays in *Waiting*** with no attempt: read the logs of `dispatch` (or `delivery`). **Waiting to try again** or **Not sent**: the *Messages* screen names the reason ([what to do](getting-started.md#following-messages)).
- **Registry build fails** with `TasksOperationsNotAllowed` or `toomanyrequests`: run with `--local-build`.

## Recover from a partial installation

Running the installer again is enough in most cases. Terraform can also stop because a resource *already exists*: Azure created it, but the run ended before recording it.

- **First installation, nothing to keep:** delete `<name>-rg`, `<name>-addresses-rg` and, if it remains, `<name>-aks-nodes-rg`, delete `<name>.tfstate*`, choose another `name` and install again.
- **Anything else:** record it in the state with the address and resource ID shown in the error, then run the installer again:

  ```bash
  terraform -chdir=infra/azure/aks import -state="$HOME/rystem-azure/<name>.tfstate" \
    -var-file=<file with the variables of infra/azure/aks/variables.tf> '<address>' '<resource ID>'
  ```

Never delete the state file of an installation that holds data.

## Remove everything

This deletes all messages, stored mail, keys in use, accounts and backups of the installation. With mail, delete the `MX` records first.

1. If you set `dns_provisioning_zone_ids`, remove the `DNS Zone Contributor` assignments of the identity `<name>-dns-apply` on those zones. Remove the role assignment of `<name>-acme` on your DNS zone, and delete the address records (those in the zone too) and `_acme-challenge` records.
2. Delete the cluster first, so that it releases the public addresses, then the groups:

   ```bash
   az aks delete --resource-group acme-mail-rg --name acme-mail-aks
   az group delete --name acme-mail-rg
   az group delete --name acme-mail-addresses-rg
   ```

3. Delete `<name>.tfstate*` and `<name>.kubeconfig`.

Terraform destroy is deliberately blocked for the database, vault and storage. The deleted Key Vault stays recoverable for 90 days and cannot be purged earlier; installing again with the same subscription and name within that time recovers it with its old keys and secrets, including the old initial password (role assignments are not recovered). Use a different name for a clean installation.

## Known limits

- The platform has not run on AKS: identities, private endpoints, the load balancer keeping client addresses, Let's Encrypt, reverse DNS and sending on port 25 must be checked on the first real installation.
- One node in the economy preset: a node failure or upgrade stops everything until it is back. Microsoft recommends at least two nodes for a system pool.
- No alerts yet, and Terraform state is local. Watch pods, certificates and the database yourself.
- One region, locally redundant storage and backups.
