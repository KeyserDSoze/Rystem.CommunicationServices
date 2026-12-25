# Install on Azure

One command installs the relay edition of the platform (specification [007](../specs/007-deployment/spec.md), gate GM-A) into your Azure subscription and updates it later.

> The installation is tested offline (mocked Terraform, simulated Azure CLI, a local Docker rehearsal of the applications and jobs). It has **not** been run against a real Azure subscription yet. Use a dedicated subscription or resource group and synthetic data for the first run.

## What you get

| Part | Reachable from |
|---|---|
| Public sending API | The Internet, over TLS |
| Administration portal | Only your operator IP addresses, over TLS, with mandatory second factor |
| Dispatch (relay), DNS refresh and retention workers | Nothing |
| PostgreSQL, Key Vault, key storage | Only inside the virtual network |
| Container registry | Entra ID sign-in only (it holds the built public code) |

There is no Application Gateway, no VPN, no virtual machine and no web application firewall. Messages leave through your mail relay; direct delivery to recipient servers is not part of this edition.

## Monthly fixed cost

West Europe, EUR, without VAT, 730 hours, from the [Azure retail prices API](https://prices.azure.com/api/retail/prices) (queried 2026-12-24). Prices change and differ by region and agreement.

| Item | Per month |
|---|---|
| Container Apps: 1.75 vCPU and 3.5 GiB in five always-on replicas | €48 if billed as idle, up to €169 if billed as active all month |
| Standard load balancer of the environment (€0.0228/h) | €16.64 |
| Two static public IPv4 addresses of the environment (€0.0046/h each) | €6.72 |
| Two private endpoints: vault and key storage (€0.0091/h each) | €13.29 |
| PostgreSQL B1ms (€0.0181/h) | €13.21 |
| PostgreSQL storage, 32 GiB (€0.1248/GiB) | €3.99 |
| Basic container registry (€0.1519/day) | €4.62 |
| Three private DNS zones (€0.4558 each) | €1.37 |
| **Total** | **about €108 to €229** |

Container Apps meters are published in USD (active: $0.000034 per vCPU-second, idle: $0.000004; memory $0.000004 per GiB-second; 180,000 vCPU-seconds and 360,000 GiB-seconds free per subscription) and converted at the API's EUR rate. A replica is billed as idle only while it is [nearly unused](https://learn.microsoft.com/en-us/azure/container-apps/billing), so expect the low end only for a quiet installation.

Not included: log ingestion beyond the 5 GB free per month (capped at 0.2 GB per day, a few euros at most), database backups larger than the provisioned storage, vault, blob and registry operations (cents), outbound traffic, a public DNS zone, and your mail relay provider.

## Before you start

**Azure**

- A subscription where you are `Owner`, or `Contributor` plus `Role Based Access Control Administrator` (the installation creates role assignments).
- A subscription that runs on free credits may not allow registry builds; use `--local-build` with Docker then.
- New subscriptions are often not offered PostgreSQL in some regions, or have low [Container Apps quotas](https://learn.microsoft.com/en-us/azure/container-apps/quotas). Choose another region or request a quota increase.

**Workstation** (Linux, macOS or WSL)

- [Azure CLI](https://learn.microsoft.com/en-us/cli/azure/install-azure-cli), signed in with `az login`
- [Terraform](https://developer.hashicorp.com/terraform/install) 1.9 or later (tested with 1.12.2)
- Python 3.12 or later (patched 3.10.12+ and 3.11.4+ also work) and git
- A checkout of this repository without local changes: the images are built from the current commit

**Values you choose**

| Value | Notes |
|---|---|
| Subscription ID and region | For example `westeurope`. |
| Installation name | 3–20 lowercase letters, digits and hyphens. It names all resources. |
| Operator IP ranges | The public IPv4 addresses that may open the portal, as CIDR (`203.0.113.10/32`). A changing address locks you out until you run the installer again. |
| Initial password | 20–128 characters, asked once by the installer. |
| DNS providers (optional) | Which DNS providers organizations may connect for one-click records, see [below](#one-click-dns-records). No provider credential is needed to install. |
| API host name (optional) | For example `api.example.com`, not the domain apex. Without it Azure's host name is used. |
| Mail relay (after installing) | Host, port 587 or 465, user and password. Entered in the portal. |

## Install

Create a settings file in a private folder, outside the repository, for example `~/rystem-azure/mail.tfvars.json`:

```json
{
  "subscription_id": "00000000-0000-0000-0000-000000000001",
  "location": "westeurope",
  "name": "acme-mail",
  "operator_ip_ranges": ["203.0.113.10/32"]
}
```

Then, from the repository:

```bash
python3 tools/azure/install.py ~/rystem-azure/mail.tfvars.json
```

The installer asks for confirmation and the initial password, then:

1. creates the network, database, vault, storage, registry and Container Apps environment;
2. builds six images in the registry and pins them by digest;
3. runs jobs inside the network that create the encryption keys and internal certificate, map the managed identities to database roles, migrate and grant;
4. deploys the portal, the API and the workers, and prints their addresses.

Before it changes anything, the installer checks the tools and their versions, that the checkout has no local changes, the setting names, the Azure sign-in and subscription, your permissions, and that no resource group of the same name exists without its state file. After you confirm, it also registers the resource providers and checks that PostgreSQL 17 in the chosen size is offered in the region. It does not check quotas or whether a custom API name is free.

If a step fails, fix the cause and run the same command again. A failing database job leaves the previous application versions in place. New permissions can take some minutes to apply; Terraform is retried once and jobs twice.

### Optional settings

| Setting | Meaning |
|---|---|
| `api_hostname` | Custom name of the public API with a free managed certificate. |
| `dns_zone_id` | Resource ID of the Azure DNS zone (same subscription) holding `api_hostname`; the records are then created for you. |
| `email_templates` | `true` offers [email templates](#email-templates). Default `false`. |
| `spf_include` | SPF include of your relay provider, shown to organizations in their DNS setup. |
| `dns_providers` | DNS providers offered for one-click records: `azure_dns`, `cloudflare`, `route53`, `google_cloud_dns`. Default none. |
| `dns_provisioning_zone_ids` | Azure DNS zones the platform's own identity may write. Switches `azure_dns` on. Assign each to an organization in the portal. |
| `postgres_sku`, `postgres_storage_mb` | Default `B_Standard_B1ms`, 32 GiB. `B_Standard_B2s` or a `GP_` size for more load. |
| `api_max_replicas` | 1 (default) to 3. |
| `log_daily_quota_gb` | Default 0.2; `null` disables log export. |

### Email templates

```json
"email_templates": true
```

Run the installer again after adding it. The grant job also grants the template send functions, and the portal and the API are switched on with the release deployed at the end of that run, so the running applications stay as they are until the database is ready. Between the grant job and that release, a restart of the running API would fail its start-up check; the new release replaces it. To switch templates off, set `false` and run the installer again: the grants are removed the same way. Stored templates and accepted messages stay. What administrators see is described in [email templates](email-templates.md#in-the-portal).

### One-click DNS records

```json
"dns_providers": ["cloudflare", "route53", "google_cloud_dns"]
```

This switches the providers on. Each organization then connects its own zone in the portal under *DNS connections*, with a credential limited to that zone (see [DNS providers](dns-providers.md)). The credentials are stored encrypted with a key kept in the Key Vault, and the applications reach the providers directly over HTTPS. `azure_dns` alone offers connections with an application secret; `dns_provisioning_zone_ids` adds the platform identity, without any secret. No provider has been tried with a real account yet.

### Custom API name

Without `dns_zone_id` the installer prints two records to publish at your DNS provider and waits for your confirmation:

```text
api.example.com        CNAME  acme-mail-api.<environment>.<region>.azurecontainerapps.io
asuid.api.example.com  TXT    <verification ID>
```

The CNAME must point directly to that name (no intermediate proxy), and if the zone has CAA records they must allow `digicert.com`. Azure then issues and renews the [managed certificate](https://learn.microsoft.com/en-us/azure/container-apps/custom-domains-managed-certificates) by itself.

The portal keeps Azure's host name: a managed certificate is [neither issued nor renewed behind IP restrictions](https://github.com/microsoft/azure-container-apps/issues/1542).

## First sign-in

1. Open the portal address from an allowed IP and sign in as `admin`, leaving the organization ID empty, with the initial password.
2. Set a new password, sign in again and enroll the second factor. Store the recovery codes.
3. Under *Platform delivery*, save your mail relay and test it.
4. Follow the [steps](getting-started.md#steps): domain, DNS records, DKIM, sender, API key, delivery method, test message.
5. To check delivery end to end, send a test from *Messages* to a mailbox you can read, confirm that it arrived (also look in spam), and send one request with your API key to check the public address.

## Update

```bash
git pull
python3 tools/azure/install.py ~/rystem-azure/mail.tfvars.json
```

Plan a maintenance window: the database is migrated while the previous version still runs, and it stops being ready once the schema changes. There is no automatic rollback; the database keeps 35 days of [point-in-time restore](https://learn.microsoft.com/en-us/azure/postgresql/flexible-server/concepts-backup-restore), and restoring it needs the procedure in [backup and recovery](backup-recovery.md) with mail sending stopped.

## Keep safe

- `<name>.tfstate` (and `.backup`) next to your settings file describes the installation. It contains no application secret, but platform keys of the log workspace and storage account. Keep it private and backed up: without it the installer cannot update the installation.
- The Key Vault holds the keys that decrypt DKIM private keys and relay passwords. It has soft delete and purge protection.

## Troubleshooting

```bash
az extension add --name containerapp   # needed for the job logs
az containerapp logs show --resource-group acme-mail-rg --name acme-mail-api --container application
az containerapp job logs show --resource-group acme-mail-rg --name acme-mail-db-migrate --container db-migrate
```

The same lines are kept for 30 days in the Log Analytics workspace `acme-mail-logs`.

- **Portal refuses you (403):** your public address is not in `operator_ip_ranges`. Change it and run the installer again.
- **Managed certificate fails:** check both DNS records and CAA, then run the installer again.
- **A test message stays in *Waiting*** with no attempt: the delivery worker is not running; read the logs of the applications. **Waiting to try again** or **Not sent**: the *Messages* screen names the reason ([what to do](getting-started.md#following-messages)).
- **Registry build fails** with `TasksOperationsNotAllowed` or `toomanyrequests`: run with `--local-build`.
- **PostgreSQL or the environment cannot be created** in the region: choose another region (with a new name if resources already exist) or request quota.

## Recover from a partial installation

Running the installer again is enough in most cases. Terraform can also stop because a resource *already exists*: Azure created it, but the run ended before recording it.

- **First installation, nothing to keep:** delete `<name>-rg` (and `<name>-aca-rg` if it remains), delete `<name>.tfstate*`, choose another `name` and install again.
- **An app or job** holds no data: delete it (`az containerapp delete` or `az containerapp job delete`) and run the installer again.
- **Anything else:** record it in the state with the address and resource ID shown in the error, then run the installer again:

  ```bash
  terraform -chdir=infra/azure/install import -state="$HOME/rystem-azure/<name>.tfstate" \
    -var-file="$HOME/rystem-azure/mail.tfvars.json" '<address>' '<resource ID>'
  ```

Never delete the state file of an installation that holds data.

## Remove everything

This deletes all messages, accounts and backups of the installation.

1. If you set `dns_provisioning_zone_ids`, remove the `DNS Zone Contributor` assignments of the identity `<name>-dns-apply` on those zones. If you set `dns_zone_id` or published records yourself, delete the `CNAME` and `TXT` records.
2. Delete the resource group (the Container Apps group `<name>-aca-rg` goes with its environment). If the deletion stops at the virtual network, run it again after some minutes:

   ```bash
   az group delete --name acme-mail-rg
   ```

3. Delete `<name>.tfstate` and `<name>.tfstate.backup`.

Terraform destroy is deliberately blocked for the database, vault and key storage. The deleted Key Vault stays recoverable for 90 days and cannot be purged earlier; installing again with the same subscription and name within that time recovers it with its old keys and secrets, including the old initial password (role assignments are not recovered). Use a different name for a clean installation.

## Known limits

- One replica per workload and a Burstable database: restarts and platform maintenance interrupt service briefly.
- No web application firewall; the API is protected by route admission, rate limits and API keys.
- The connection from Azure's ingress to the edge container stays inside the environment and is not encrypted.
- No alerts yet, and Terraform state is local.
