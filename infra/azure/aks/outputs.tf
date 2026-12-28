output "cluster" {
  value = {
    name           = azurerm_kubernetes_cluster.this.name
    resource_group = azurerm_resource_group.this.name
    fqdn           = azurerm_kubernetes_cluster.this.fqdn
  }
}

output "registry" {
  value = {
    name         = azurerm_container_registry.this.name
    login_server = azurerm_container_registry.this.login_server
  }
}

output "vault_id" {
  value = azurerm_key_vault.this.id
}

# What the installer has applied; it reads it before the next run.
output "deployment" {
  value = {
    mail            = var.mail
    direct_delivery = var.direct_delivery
    reverse_dns     = var.reverse_dns
    marketplace     = var.marketplace
    webhooks        = var.webhooks
    attachments     = var.attachments
  }
}

output "addresses" {
  description = "Public addresses, for DNS records created by hand."
  value = merge(
    { for name, ip in azurerm_public_ip.inbound : name => ip.ip_address },
    { egress = azurerm_public_ip.egress.ip_address }
  )
}

# The Azure part of the chart values; none of them is secret.
output "helm_values" {
  value = {
    azure = {
      tenantId                 = data.azurerm_client_config.current.tenant_id
      keyVaultName             = azurerm_key_vault.this.name
      keyVaultUri              = azurerm_key_vault.this.vault_uri
      storageAccount           = azurerm_storage_account.this.name
      dataProtectionContainer  = azurerm_storage_container.data_protection.name
      contentContainer         = azurerm_storage_container.content.name
      dataProtectionKeyVersion = local.data_protection_key_version
      adminName                = azurerm_user_assigned_identity.job["admin"].name
      loadBalancer = {
        resourceGroup = azurerm_resource_group.addresses.name
        publicIpNames = { for name, ip in azurerm_public_ip.inbound : name => ip.name }
      }
      identities = {
        capabilities = { for name, identity in azurerm_user_assigned_identity.capability : name => identity.client_id }
        principals = merge(
          { rystem_owner = azurerm_user_assigned_identity.job["owner"].principal_id },
          { for name, role in local.capabilities : role => azurerm_user_assigned_identity.capability[name].principal_id }
        )
        owner   = azurerm_user_assigned_identity.job["owner"].client_id
        admin   = azurerm_user_assigned_identity.job["admin"].client_id
        seed    = azurerm_user_assigned_identity.job["seed"].client_id
        keyring = azurerm_user_assigned_identity.keyring.client_id
        content = local.content ? azurerm_user_assigned_identity.content[0].client_id : ""
        dns     = length(var.dns_provisioning_zone_ids) > 0 ? azurerm_user_assigned_identity.dns[0].client_id : ""
        secrets = { for name, identity in azurerm_user_assigned_identity.secrets : name => identity.client_id }
      }
    }
    database = {
      host = azurerm_postgresql_flexible_server.this.fqdn
    }
    network = {
      databaseCidr  = local.postgres
      endpointsCidr = local.endpoints
    }
    certificates = {
      issuer = {
        acmeClientId = azurerm_user_assigned_identity.acme.client_id
        dnsZone = {
          subscriptionId = element(split("/", var.dns_zone_id), 2)
          resourceGroup  = local.zone_group
          name           = local.zone_name
        }
      }
    }
  }
}
