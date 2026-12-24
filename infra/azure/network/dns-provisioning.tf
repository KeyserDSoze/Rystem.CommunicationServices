# One-click DNS apply (specification 005): the platform's managed identity for Azure DNS. It may write only the
# zones listed here; the platform administrator then assigns each zone to one organization in the portal.
# Organizations whose zones live in another directory connect their own application with a secret instead.
variable "dns_provisioning" {
  description = "Optional Azure DNS integration of the administration workload. Lists the public DNS zones its identity may write."
  type = object({
    zone_ids = set(string)
  })
  default = null

  validation {
    condition = var.dns_provisioning == null ? true : length(var.dns_provisioning.zone_ids) <= 50 && alltrue([
      for id in var.dns_provisioning.zone_ids : can(regex("^/subscriptions/[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}/resourceGroups/[A-Za-z0-9._()-]{1,90}/providers/Microsoft\\.Network/dnsZones/[a-z0-9]([a-z0-9._-]{0,251}[a-z0-9])?$", id))
    ])
    error_message = "List complete resource IDs of public DNS zones, at most 50. A resource group or subscription is never accepted."
  }
}

locals {
  dns_enabled = var.dns_provisioning != null
  dns_create  = local.dns_enabled && local.db_app_create && contains(var.database_capabilities, "PostgresDnsProvisioning")
  dns_zones   = local.dns_create ? var.dns_provisioning.zone_ids : toset([])
  dns_app_flags = local.dns_create ? {
    EmailDns__Provisioning__Enabled                                           = "true"
    EmailDns__Provisioning__AzureDns__Enabled                                 = "true"
    EmailDns__Provisioning__AzureDns__ManagedIdentityClientId                 = azurerm_user_assigned_identity.dns_provisioning[0].client_id
    ConnectionStrings__PostgresDnsProvisioning                                = "Host=${azurerm_postgresql_flexible_server.this[0].fqdn};Database=rystem;Username=rystem_dns_provisioning;Search Path=rystem;SSL Mode=VerifyFull"
    DatabaseAuthentication__ManagedIdentityClientIds__PostgresDnsProvisioning = azurerm_user_assigned_identity.database["PostgresDnsProvisioning"].client_id
  } : {}
}

resource "terraform_data" "dns_provisioning_gate" {
  count = local.dns_enabled ? 1 : 0
  lifecycle {
    precondition {
      condition     = local.db_app_ready && var.database_application != null && contains(var.database_capabilities, "PostgresDnsProvisioning")
      error_message = "DNS provisioning requires the administration workload and the PostgresDnsProvisioning database identity."
    }
  }
}

resource "azurerm_user_assigned_identity" "dns_provisioning" {
  count               = local.dns_create ? 1 : 0
  name                = "${var.prefix}-dns-provisioning"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
  depends_on          = [terraform_data.dns_provisioning_gate]
}

resource "azurerm_role_assignment" "dns_zone" {
  for_each                         = local.dns_zones
  scope                            = each.value
  role_definition_name             = "DNS Zone Contributor"
  principal_id                     = azurerm_user_assigned_identity.dns_provisioning[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}
