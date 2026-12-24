# One-click DNS apply with Azure DNS

For platform operators and organization administrators. With a connected zone the portal shows a preview of the records it would create or change and writes them after one confirmation. Publishing records by hand ([tenant guide](dns-records.md)) keeps working without any of this.

> **Not yet verified against Azure.** The Azure DNS adapter is tested against a stand-in written from Microsoft's REST reference, not against a real zone (tasks T041–T043 of specification 005). Try it on a test zone first.

## What the platform does with your zone

- Writes only TXT and MX record sets, only at the names your mail domain needs, and only after you confirm a preview.
- Changes or removes an existing value only when you approve that change one by one. DMARC records you already publish are never written over.
- Removes only values it created itself.
- Reads each record set again before writing. If it changed since the preview, nothing is overwritten.
- Reads record sets by name. It never lists the zone.
- Does not repair records on its own and does not watch for later changes.

## Operator: switch it on

It is off by default. Upgrade first ([database runtime](database-runtime.md#schema-5052-dns-provider-connections-and-apply-adr-0262)), then set on the hosts that serve administration:

```text
EmailDns__Provisioning__Enabled=true
EmailDns__Provisioning__AzureDns__Enabled=true
# For connections that use the platform identity:
EmailDns__Provisioning__AzureDns__ManagedIdentityClientId=<client ID of a user-assigned managed identity>
# For connections that use an application with a secret:
EmailDns__Provisioning__WrappingKeyId=<identifier>
EmailDns__Provisioning__WrappingKeyBase64=<secret 32-byte key as base64, different from the DKIM and relay keys>
# The worker that applies confirmed changes:
ConnectionStrings__PostgresDnsProvisioning=<login rystem_dns_provisioning>
```

The host needs outbound HTTPS to `management.azure.com` and `login.microsoftonline.com`, and, for the platform identity, its managed identity endpoint. The endpoints are fixed to the Azure public cloud.

The worker runs in the `Combined` and `Administration` profiles. A separate `DnsProvisioning` profile can run it alone. In production a missing `ConnectionStrings__PostgresDnsProvisioning` stops startup.

Keep the wrapping key with your backups: losing it means every client secret has to be entered again. It can also come from Key Vault through the `DnsCredentialWrappingKey` slot of `KeyVaultSecrets`.

## Platform identity (no secret)

For zones in the same Microsoft Entra directory as the platform.

With the Terraform in `infra/azure/network`, list the zones the platform may write:

```hcl
dns_provisioning = {
  zone_ids = ["/subscriptions/<id>/resourceGroups/<group>/providers/Microsoft.Network/dnsZones/example.org"]
}
```

`PostgresDnsProvisioning` must be among `database_capabilities`, and the database login `rystem_dns_provisioning` must be mapped to its identity as for the other capabilities. This creates one identity, gives it **DNS Zone Contributor on those zones only**, attaches it to the administration workload and sets the variables above. Terraform does not create the wrapping key.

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

## Application with a secret

For zones in another directory, or when an organization manages its own access. The organization creates an application limited to its one zone:

```sh
zone=$(az network dns zone show -g <group> -n example.org --query id -o tsv)
az ad sp create-for-rbac --name rystem-dns-example-org --role "DNS Zone Contributor" --scopes "$zone" --years 1
```

The answer holds `tenant` (directory ID), `appId` (application ID) and `password` (client secret). Enter them in the portal; the secret is stored encrypted and never shown again.

A client secret expires (one year above). Note the date: after it, *Check access* reports that access is refused. Create a new secret (`az ad app credential reset --id <appId> --append`), use *Replace secret* on the connection, then remove the old one. To remove access, revoke the connection (the stored secret is erased) and delete the application in Entra ID.

## Organization: connect and apply

1. In *Domains*, register the domain first: a zone can be connected only if it contains one of your domains.
2. In *DNS connections*, choose how to sign in, paste the zone resource ID (Azure portal: DNS zone → *Properties* → *Resource ID*), choose the record types and accept the consent.
3. In *Domains* → *Set up domain*, choose *Preview changes in Azure DNS*. Check the values, approve changes to existing ones, and *Confirm and apply*.

A new domain takes more than one round: the ownership record first, then SPF and DMARC once the domain is verified, then the DKIM record after you create the key.

A preview lasts ten minutes. Records are checked again after applying; public DNS can take longer to show them.

## Messages

| Portal message | What to do |
|---|---|
| The zone was not assigned to your organization | Ask the platform operator to assign it in *Platform DNS zones* |
| The domain uses other name servers than the connected Azure zone | The connected zone is not the one the world reads. Check where the domain is delegated |
| Part of this domain is delegated | Change the records in the delegated zone |
| The DNS connection cannot be used | *DNS connections* → *Check access*; check the role on the zone and the secret's expiry |
| The zone changed after the preview | Preview again |
| It is not certain whether the changes were written | Azure did not confirm. Check again, then preview: what is already there is shown as correct |

## Try it without Azure

The [local stack](getting-started.md#try-it-on-your-machine) includes a **simulated** Azure DNS that writes to its DNS stub; the portal labels it. The simulator is compiled only into that stack's image. An ordinary build does not contain it and refuses to start with `EmailDns__Provisioning__AzureDns__SimulatorUrl` set.
