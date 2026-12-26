# Install on Azure

One command installs the platform (specification [007](../specs/007-deployment/spec.md)) into your Azure subscription and updates it later. By default it is the relay edition (gate GM-A): it sends through your mail relay. A [mail server](#mail-server-optional) that receives mail and serves mailboxes can be added.

> The installation is tested offline (mocked Terraform, simulated Azure CLI, a local Docker rehearsal of the applications, the jobs and the mail server with stand-ins for Azure). It has **not** been run against a real Azure subscription yet. Use a dedicated subscription or resource group and synthetic data for the first run.

## What you get

| Part | Reachable from |
|---|---|
| Public sending API | The Internet, over TLS |
| Administration portal | Only your operator IP addresses, over TLS, with mandatory second factor |
| Settings page of mail users (only with a mail server) | The Internet, over TLS |
| Dispatch (relay), DNS refresh and retention workers | Nothing |
| PostgreSQL, Key Vault, key storage | Only inside the virtual network |
| Container registry | Entra ID sign-in only (it holds the built public code) |

There is no Application Gateway, no VPN and no web application firewall. Without the [mail server](#mail-server-optional) there is no virtual machine, messages leave through your mail relay and nothing is received.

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

The [mail server](#cost-of-the-mail-server) adds about €65 a month.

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
2. builds six images (eight with a mail server) in the registry and pins them by digest;
3. runs jobs inside the network that create the encryption keys and internal certificate, map the managed identities to database roles, migrate and grant;
4. deploys the portal, the API and the workers, and prints their addresses.

Before it changes anything, the installer checks the tools and their versions, that the checkout has no local changes, the setting names, the Azure sign-in and subscription, your permissions, and that no resource group of the same name exists without its state file. After you confirm, it also registers the resource providers and checks that PostgreSQL 17 in the chosen size is offered in the region. It does not check quotas or whether a custom API name is free.

If a step fails, fix the cause and run the same command again. A failing database job leaves the previous application versions in place. New permissions can take some minutes to apply; Terraform is retried once and jobs twice.

### Optional settings

| Setting | Meaning |
|---|---|
| `api_hostname` | Custom name of the public API with a free managed certificate. |
| `dns_zone_id` | Resource ID of the Azure DNS zone (same subscription) holding `api_hostname` and the names of the mail server; their records are then created for you. All those names must be in that zone. |
| `mail_server` | Adds the [mail server](#mail-server-optional). Default none. |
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

## Mail server (optional)

One Linux VM (Ubuntu 24.04) with a fixed public IPv4 address runs the mail hosts and their helpers as containers:

| Container | Does | Open to the Internet |
|---|---|---|
| `mx` | Receives mail for your domains and the delivery reports of sent mail | 25 |
| `imap` | Mail programs read mailboxes | 993 |
| `submission` | Mail programs send | 465, 587 |
| `clamav` | Scans mail for viruses; updates its signatures itself | no |
| `unbound` | DNSSEC-validating DNS resolver | no |
| `delivery` (only with `direct_delivery`) | Delivers straight to recipient servers | no |

The network security group allows 25, 465, 587, 993 and 80 (for certificates) and refuses everything else, SSH included. The installer works through the Azure management API (`az vm run-command`), so it needs no open port on the server. The server reaches the database, the vault and the storage over private addresses with managed identities: no password is stored.

### Outbound port 25 and reverse DNS

Azure [blocks outbound TCP 25](https://learn.microsoft.com/en-us/troubleshoot/azure/virtual-network/troubleshoot-outbound-smtp-connectivity) on most subscription types. It is open on Enterprise Agreement and MCA-E subscriptions, can be unblocked on Enterprise Dev/Test, and is blocked on all others (pay-as-you-go included).

- **Blocked:** receiving, IMAP and sending from mail programs work. Mail leaves through the mail relay you save in the portal, as before. Leave `direct_delivery` off.
- **Open:** you can switch `direct_delivery` on and, after its checks pass, organizations can send without a relay.

The installer sets the [reverse DNS](https://learn.microsoft.com/en-us/azure/dns/dns-reverse-dns-for-azure-services) of the public address to `hostname` once that name resolves to it (Azure refuses it earlier). If it does not yet, run the installer again later.

### Settings

```json
{
  "subscription_id": "00000000-0000-0000-0000-000000000001",
  "location": "westeurope",
  "name": "acme-mail",
  "operator_ip_ranges": ["203.0.113.10/32"],
  "mail_server": {
    "hostname": "mx.example.com",
    "imap_hostname": "imap.example.com",
    "submission_hostname": "smtp.example.com",
    "acme_email": "operations@example.com",
    "ssh_public_key": "ssh-ed25519 AAAA... operator"
  }
}
```

| Setting | Meaning |
|---|---|
| `hostname` | Name of the server: the MX target and the reverse DNS. A name below a domain you control. |
| `imap_hostname`, `submission_hostname` | Names shown to mail programs. Default `hostname`. |
| `acme_email` | Contact of the certificate account; Let's Encrypt [sends no expiry warnings](https://letsencrypt.org/2025/01/22/ending-expiration-emails). Setting it accepts the [Let's Encrypt terms](https://letsencrypt.org/repository/). |
| `ssh_public_key` | RSA or Ed25519 key of the VM account `rystem`. Azure requires one; a later change is ignored. |
| `ssh_source_ranges` | Public ranges that may use SSH. Default none. |
| `direct_delivery` | `true` adds the delivery role. Default `false`. |
| `egress_check_url` | Required with `direct_delivery`: an HTTPS service that answers with the address it sees, as plain text. |
| `vm_size` | Default `Standard_B2as_v2` (2 vCPU, 8 GB). Smaller sizes leave too little memory for the virus scanner. |

### Install

Run the installer as usual, also on an existing installation. It additionally:

1. creates the VM, its public address, the security group, the `mail-content` blob container and the database roles of the mail hosts;
2. prints the address records and waits until you confirm them (with `dns_zone_id` it creates them):

   ```text
   mx.example.com    A  <public address>
   imap.example.com  A  <public address>
   smtp.example.com  A  <public address>
   ```

   If the zone has CAA records, they must allow `letsencrypt.org`;
3. installs Docker and certbot on the server, obtains one certificate for the names (HTTP-01 on port 80; renewed automatically and picked up without restart), starts the containers and checks that they are healthy. The first time takes some minutes, mostly for the virus signatures;
4. sets the reverse DNS;
5. switches mailboxes on in the portal;
6. publishes the settings page of mail users as its own application, `<name>-user`, and prints its address.

If the certificate cannot be obtained, nothing on the server starts: fix the records and run the installer again. Let's Encrypt allows only a few failed attempts per hour.

### After installing

1. In the portal, an organization adds and verifies a domain, creates mailbox users and mailboxes, then turns receiving on under *Receiving domains* and publishes the `MX` record shown there ([mailboxes](mailboxes.md)).
2. For mail programs to send, the organization also needs a delivery method (the platform relay, or direct delivery), DKIM and a sender address ([mail programs](mail-submission.md)).
3. Test with synthetic mailboxes: receive from an outside provider, read with a mail program, send a reply.

**Direct delivery**, only if outbound port 25 is open: under *Platform delivery*, fill in the direct delivery settings ([direct delivery](direct-mx-operations.md)). The installer prints the public address, the local address and the name to enter for the sending address, and the SPF value `v=spf1 ip4:<public address> -all` to publish under the SPF record name you choose. The default blocklist (`zen.spamhaus.org`) may refuse queries from some networks; the check then stays *could not be decided*.

### Page of mail users

Mail users are not administrators and are not on your operator addresses, so their page ([mail user page](mail-user-page.md)) is a separate, public application on `https://<name>-user.<environment domain>/user`. It serves only that page, the sign-in with an organization's identity provider and the automatic settings of mail programs; every administration route answers *not found* there, and the portal serves none of the user routes. It connects to the database as `rystem_mail_user`, which can only run the functions of that page.

- Organizations with an identity provider register `https://<name>-user.<environment domain>/api/user/oidc/callback` as its redirect address. Others send each user a one-time code from *Mailbox users*.
- The page holds the content key and may write the mail storage, because every new app password is announced in the user's Inbox. Its database login reads no mail, but someone who takes over this application could delete or overwrite stored content (deleted blobs stay recoverable for 30 days).
- It has no custom host name. The domain setup names it in the `_autodiscover._tcp` record Outlook looks up; Thunderbird's per-domain lookup (`autoconfig.<domain>`) is not offered.
- Not yet tried on Azure.

### Keys, stored mail and backup

- Stored messages are encrypted by the applications and kept in the `mail-content` container of the installation's storage account. The key is the Key Vault secret `content-encryption-key`, created once and never replaced.
- **Without that key stored mail cannot be read.** It lives only in the vault. The vault has soft delete and purge protection; still, keep an offline copy, made by someone with access to the vault from inside the network, and protect it like the mail itself.
- The DKIM wrapping key reaches the server only with `direct_delivery`.
- Deleted blobs stay recoverable for 30 days. The database holds the mailboxes; restore database and storage together ([backup and recovery](backup-recovery.md)). Nothing on the VM needs a backup: it is rebuilt by the installer.

### Cost of the mail server

West Europe, EUR, without VAT, 730 hours, from the [Azure retail prices API](https://prices.azure.com/api/retail/prices) (queried 2026-12-25). Added to the table [above](#monthly-fixed-cost).

| Item | Per month |
|---|---|
| Linux VM `Standard_B2as_v2` (€0.0788/h) | €57.52 |
| Standard SSD 64 GiB (E6, locally redundant) | €4.38 |
| Static public IPv4 address (€0.0046/h) | €3.36 |
| **Total** | **about €65** |

The page of mail users is one more always-on Container Apps replica (0.5 vCPU, 1 GiB), billed like the others in the table above.

Plus stored mail (hot, locally redundant: €0.0179 per GB), disk and storage operations (cents) and outbound traffic beyond the free allowance. Without `mail_server` nothing is added.

### Remove the mail server

1. Delete the `MX` records that point to it, and the SPF entries with its address.
2. Remove `mail_server` from the settings and run:

   ```bash
   python3 tools/azure/install.py ~/rystem-azure/mail.tfvars.json --remove-mail-server
   ```

   Without the flag the installer refuses to remove a running server. The VM, its disk and its public address are deleted and mailboxes are switched off in the portal. Domains, mailboxes, stored messages and keys stay; adding `mail_server` again brings them back, with a new public address.
3. Delete the address records you published.

### Security notes and limits

- One VM: while it restarts or is updated, nothing is received or served. Sending servers retry; mail programs reconnect.
- Each mail container except the virus scanner and the resolver can request tokens of any identity of the VM, so a host that is taken over reaches what the others can reach: the mail database roles, the mail content and the keys above. It cannot reach the portal or API roles.
- The server patches itself with Ubuntu's unattended upgrades; images are replaced only by running the installer again.
- With a mail server keep `api_max_replicas` at 1 or 2: the database allows 120 connections.
- Not yet tried on Azure: the certificate from the real Let's Encrypt, the managed identities, the reverse DNS, and, for direct delivery, the server connecting to its own public address on port 25 (the bounce host check). No desktop or phone mail program has been tried.

## Update

```bash
git pull
python3 tools/azure/install.py ~/rystem-azure/mail.tfvars.json
```

Plan a maintenance window: the database is migrated while the previous version still runs, and it stops being ready once the schema changes. A mail server is stopped before the database changes and started with the new version afterwards; if the run fails in between it stays stopped until a run succeeds. Updating from an installation made before the mail server existed needs no new setting. There is no automatic rollback; the database keeps 35 days of [point-in-time restore](https://learn.microsoft.com/en-us/azure/postgresql/flexible-server/concepts-backup-restore), and restoring it needs the procedure in [backup and recovery](backup-recovery.md) with mail sending stopped.

## Keep safe

- `<name>.tfstate` (and `.backup`) next to your settings file describes the installation. It contains no application secret, but platform keys of the log workspace and storage account. Keep it private and backed up: without it the installer cannot update the installation.
- The Key Vault holds the keys that decrypt DKIM private keys, relay passwords and, with a mail server, stored mail. It has soft delete and purge protection.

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
- **The mail server is not deployed or a host is not healthy:** the installer prints the end of the server's log. Fix the cause and run it again. To look yourself:

  ```bash
  az vm run-command invoke --resource-group acme-mail-rg --name acme-mail-mail --command-id RunShellScript \
    --scripts "docker ps; journalctl -u rystem-mail -n 40; docker compose -p rystem -f /etc/rystem/compose.yml logs --tail 20 mx"
  ```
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

This deletes all messages, stored mail, keys in use, accounts and backups of the installation. With a mail server, delete the `MX` records first.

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
- No alerts yet, and Terraform state is local. Nothing warns when the mail server is down or its certificate could not be renewed: watch the served expiry date yourself.
