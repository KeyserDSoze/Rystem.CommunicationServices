# One-click DNS apply: Azure DNS, Cloudflare, Amazon Route 53, Google Cloud DNS

For platform operators and organization administrators. With a connected zone the portal shows a preview of the records it would create or change and writes them after one confirmation. Publishing records by hand ([tenant guide](dns-records.md)) keeps working without any of this.

> **Not yet verified against any real provider.** All four adapters are tested against stand-ins written from each provider's API reference, never against a real account or zone (tasks T041–T043 of specification 005 and the acceptance of 005-SC-005). Try each one on a test zone first.

| Provider | Credential | Least permission | How a change is made safe |
|---|---|---|---|
| Azure DNS | platform identity, or an application with a secret | DNS Zone Contributor on the one zone | conditional on the set's etag |
| Cloudflare | API token | Zone · DNS · Edit and Zone · Zone · Read on the one zone | one atomic batch; no condition exists (see [below](#cloudflare)) |
| Amazon Route 53 | access key of a dedicated IAM user | list, read and change on the one hosted zone | atomic batch that deletes exactly what was read |
| Google Cloud DNS | service account key | custom role on the one managed zone | atomic change whose deletions must match |

## What the platform does with your zone

- Writes only TXT and MX record sets, only at the names your mail domain needs, and only after you confirm a preview.
- Changes or removes an existing value only when you approve that change one by one. DMARC records you already publish are never written over.
- Removes only values it created itself.
- Reads each record set again before writing. If it changed since the preview, nothing is overwritten.
- Reads record sets by name. It never lists the zone.
- Never repairs records on its own; it [reports](#records-changed-outside-the-portal) those changed outside the portal.

## Operator: switch it on

Every provider is off by default. Upgrade first ([database runtime](database-runtime.md#schema-5355-undo-drift-and-more-dns-providers-adr-0262-and-0263)), then set on the hosts that serve administration:

```text
EmailDns__Provisioning__Enabled=true
# One switch per provider you want to offer:
EmailDns__Provisioning__AzureDns__Enabled=true
EmailDns__Provisioning__Cloudflare__Enabled=true
EmailDns__Provisioning__Route53__Enabled=true
EmailDns__Provisioning__GoogleCloudDns__Enabled=true
# Azure connections that use the platform identity:
EmailDns__Provisioning__AzureDns__ManagedIdentityClientId=<client ID of a user-assigned managed identity>
# Required for every connection that stores a credential (all but the platform identity):
EmailDns__Provisioning__WrappingKeyId=<identifier>
EmailDns__Provisioning__WrappingKeyBase64=<secret 32-byte key as base64, different from the DKIM and relay keys>
# The worker that applies confirmed changes:
ConnectionStrings__PostgresDnsProvisioning=<login rystem_dns_provisioning>
```

The host needs outbound HTTPS to these fixed addresses, for the providers switched on. No address is ever taken from a credential or typed by a tenant.

| Provider | Outbound HTTPS |
|---|---|
| Azure DNS | `management.azure.com`, `login.microsoftonline.com` (public cloud only), and the managed identity endpoint for the platform identity |
| Cloudflare | `api.cloudflare.com` |
| Amazon Route 53 | `route53.amazonaws.com` (the global endpoint; the China partition is not supported) |
| Google Cloud DNS | `dns.googleapis.com`, `oauth2.googleapis.com` |

The worker runs in the `Combined` and `Administration` profiles. A separate `DnsProvisioning` profile can run it alone. In production a missing `ConnectionStrings__PostgresDnsProvisioning` stops startup.

Keep the wrapping key with your backups: losing it means every stored credential has to be entered again. It can also come from Key Vault through the `DnsCredentialWrappingKey` slot of `KeyVaultSecrets`.

## Azure installation

With the [one-command installation](azure-install.md#one-click-dns-records) set `dns_providers` (and `dns_provisioning_zone_ids` for the platform identity) in the settings file and run the installer. It sets the variables above, the wrapping key from Key Vault and the database login; nothing else is needed.

## Azure: platform identity (no secret)

For zones in the same Microsoft Entra directory as the platform.

With the Terraform in `infra/azure/network`, list the zones the platform may write:

```hcl
dns_provisioning = {
  zone_ids = ["/subscriptions/<id>/resourceGroups/<group>/providers/Microsoft.Network/dnsZones/example.org"]
}
```

`PostgresDnsProvisioning` must be among `database_capabilities`, and the database login `rystem_dns_provisioning` must be mapped to its identity as for the other capabilities. This creates one identity, gives it **DNS Zone Contributor on those zones only**, attaches it to the administration workload and sets the variables above for Azure DNS. Terraform does not create the wrapping key, and sets nothing for the other providers.

By hand:

```sh
zone=$(az network dns zone show -g <group> -n example.org --query id -o tsv)
az identity create -g <platform-group> -n rystem-dns-provisioning
az role assignment create --role "DNS Zone Contributor" --scope "$zone" \
  --assignee-object-id <principalId> --assignee-principal-type ServicePrincipal
# Attach the identity to the workload that serves administration, then use its clientId above.
```

Never grant the role on a resource group or subscription.

**Then assign the zone to one organization.** In the portal, *Platform DNS zones*: paste the zone resource ID and choose the organization. Do this only after checking that the zone belongs to it: the role alone would let the platform write the zone for whoever it is assigned to. Withdrawing the assignment stops further writes; it deletes no record.

## Azure: application with a secret

For zones in another directory, or when an organization manages its own access. The organization creates an application limited to its one zone:

```sh
zone=$(az network dns zone show -g <group> -n example.org --query id -o tsv)
az ad sp create-for-rbac --name rystem-dns-example-org --role "DNS Zone Contributor" --scopes "$zone" --years 1
```

The answer holds `tenant` (directory ID), `appId` (application ID) and `password` (client secret). Enter them in the portal; the secret is stored encrypted and never shown again.

A client secret expires (one year above). Note the date: after it, *Check access* reports that access is refused. Create a new secret (`az ad app credential reset --id <appId> --append`), use *Replace secret* on the connection, then remove the old one. To remove access, revoke the connection (the stored secret is erased) and delete the application in Entra ID.

## Cloudflare

Create an **API token** limited to the one zone (profile → *API Tokens* → custom token; an account-owned token works too):

- Permissions: **Zone · DNS · Edit** and **Zone · Zone · Read**, nothing else.
- Zone resources: **Include · Specific zone ·** your domain.
- Optionally an expiry date; note it.

Connect with the domain of the zone, the **Zone ID** (the domain's *Overview* page) and the token. The **Global API Key is refused**: it opens the whole account. The platform checks that the Zone ID really is the zone of that domain before reading or writing.

Cloudflare's API has no conditional write. The platform reads the records again immediately before writing and sends one atomic batch that removes by record ID and creates. If somebody else removes the same record in between, the batch fails and nothing changes; a value added by somebody else in the same instant stays beside the platform's; an edit made to a record in that same instant, when the platform is removing that very record, cannot be detected. Proxied, read-only and Email Routing records are never written.

## Amazon Route 53

Create an IAM user without console access, with only this inline policy (the portal shows it with your hosted zone ID and chosen record types filled in):

```json
{"Version":"2012-10-17","Statement":[
  {"Effect":"Allow","Action":["route53:GetHostedZone","route53:ListResourceRecordSets"],
   "Resource":"arn:aws:route53:::hostedzone/Z0123456789ABC"},
  {"Effect":"Allow","Action":"route53:ChangeResourceRecordSets",
   "Resource":"arn:aws:route53:::hostedzone/Z0123456789ABC",
   "Condition":{"ForAllValues:StringEquals":{"route53:ChangeResourceRecordSetsRecordTypes":["TXT","MX"]}}}]}
```

Then create an access key for that user. Connect with the domain of the zone, the **Hosted zone ID**, the access key ID and the secret access key. Only public hosted zones are accepted. Temporary credentials (`ASIA…`, which need a session token) and role assumption are not supported; never use a root account key. Alias and routing-policy record sets are never written. Rotate by creating a second key, *Replace credential*, then deleting the first.

## Google Cloud DNS

1. Create a **custom role** with only `dns.managedZones.get`, `dns.resourceRecordSets.list`, `dns.resourceRecordSets.create`, `dns.resourceRecordSets.update`, `dns.resourceRecordSets.delete` and `dns.changes.create`.
2. Create a **service account** without any project role.
3. Grant it the custom role **on the managed zone only** (Cloud DNS → select the zone → *Permissions*).
4. Add a **JSON key** to the service account. Some organizations forbid keys (`iam.disableServiceAccountKeyCreation`); an exception is then needed.

Connect with the domain of the zone, the **project ID**, the **zone name in Cloud DNS** (not the domain) and the whole key file. Only its `client_email`, `private_key_id` and `private_key` are kept, encrypted; its `token_uri` and other addresses are ignored. Only public zones are accepted, and record sets with a routing policy are never written. Workload identity federation is not supported.

## Organization: connect and apply

1. In *Domains*, register the domain first: a zone can be connected only if it contains one of your domains.
2. In *DNS connections*, choose where your DNS is managed, follow the steps shown there, choose the record types and accept the consent. For Azure the zone resource ID is in the Azure portal: DNS zone → *Properties* → *Resource ID*.
3. In *Domains* → *Set up domain*, choose *Preview changes in …* (your provider). Check the values, approve changes to existing ones, and *Confirm and apply*.

A new domain takes more than one round: the ownership record first, then SPF and DMARC once the domain is verified, then the DKIM record after you create the key.

A preview lasts ten minutes. Records are checked again after applying; public DNS can take longer to show them.

## Undo

Under *Changes made by the portal*, **Undo these changes** shows a preview of going back, and nothing happens before you confirm it. Records the portal added are removed and values it replaced are put back. Whatever changed since (outside the portal, or by a later apply) is shown and left as it is; a DKIM key revoked in the meantime is not restored. An undo itself cannot be undone: publish what you need with a new preview.

## Records changed outside the portal

An hour after publishing and then every six hours the platform compares what it published with the zone and with public DNS. A record that was removed or edited outside the portal, or that public DNS does not serve, is listed on the domain's setup screen with what to do. **Nothing is repaired automatically**, and a zone that cannot be read is reported as such rather than as a change. No notification is sent yet; the change is recorded in the audit (`drift.detected`, `drift.resolved`).

## Messages

| Portal message | What to do |
|---|---|
| The zone was not assigned to your organization | Ask the platform operator to assign it in *Platform DNS zones* |
| The domain uses other name servers than the connected zone | The connected zone is not the one the world reads. Check where the domain is delegated |
| Part of this domain is delegated | Change the records in the delegated zone |
| The DNS connection cannot be used | *DNS connections* → *Check access*; check the permission on the zone and whether the secret, token or key expired or was deleted |
| This is the Cloudflare Global API Key | Create an API token for the zone |
| Zone not found | Check the identifiers and that the domain is written as at the provider; private zones cannot be used |
| The zone changed after the preview | Preview again |
| It is not certain whether the changes were written | The provider did not confirm. Check again, then preview: what is already there is shown as correct |

## Try it without a provider account

The [local stack](getting-started.md#try-it-on-your-machine) includes a **simulated** Azure DNS that writes to its DNS stub; the portal labels it. The simulator is compiled only into that stack's image. It simulates Azure DNS only; the other providers have no simulator. An ordinary build does not contain it and refuses to start with `EmailDns__Provisioning__AzureDns__SimulatorUrl` set.
