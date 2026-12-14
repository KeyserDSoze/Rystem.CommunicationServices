variable "registry_name" {
  description = "Optional globally unique name for the dedicated private Premium registry."
  type        = string
  default     = null

  validation {
    condition     = var.registry_name == null ? true : can(regex("^[a-z0-9]{5,50}$", var.registry_name))
    error_message = "Use 5 to 50 lowercase alphanumeric characters."
  }
}

resource "azurerm_container_registry" "this" {
  count                         = var.registry_name == null ? 0 : 1
  name                          = var.registry_name
  resource_group_name           = azurerm_resource_group.this.name
  location                      = azurerm_resource_group.this.location
  sku                           = "Premium"
  admin_enabled                 = false
  public_network_access_enabled = false
  network_rule_bypass_option    = "None"
  network_rule_bypass_for_tasks_enabled = false
  data_endpoint_enabled         = true
  role_assignment_mode          = "LegacyRegistryPermissions"
  anonymous_pull_enabled        = false
  # Container Apps managed-identity pulls require the ARM audience policy.
  azuread_authentication_as_arm_policy_enabled = true
  tags = local.tags

  lifecycle {
    prevent_destroy = true
    precondition {
      condition     = var.enable_workload_identities
      error_message = "The registry requires separate workload identities."
    }
  }
}

resource "azurerm_private_dns_zone" "registry" {
  count               = var.registry_name == null ? 0 : 1
  name                = "privatelink.azurecr.io"
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_private_dns_zone_virtual_network_link" "registry" {
  count                 = var.registry_name == null ? 0 : 1
  name                  = "${var.prefix}-registry-link"
  resource_group_name   = azurerm_resource_group.this.name
  private_dns_zone_name = azurerm_private_dns_zone.registry[0].name
  virtual_network_id    = azurerm_virtual_network.this.id
  registration_enabled  = false
  tags                  = local.tags
}

resource "azurerm_private_endpoint" "registry" {
  count               = var.registry_name == null ? 0 : 1
  name                = "${var.prefix}-registry-pe"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  subnet_id           = azurerm_subnet.endpoints.id

  private_service_connection {
    name                           = "${var.prefix}-registry"
    private_connection_resource_id = azurerm_container_registry.this[0].id
    subresource_names              = ["registry"]
    is_manual_connection           = false
  }

  private_dns_zone_group {
    name                 = "registry"
    private_dns_zone_ids = [azurerm_private_dns_zone.registry[0].id]
  }

  tags = local.tags
}

resource "azurerm_role_assignment" "registry_pull" {
  count                            = var.registry_name != null && var.enable_workload_identities ? 1 : 0
  scope                            = azurerm_container_registry.this[0].id
  role_definition_name             = "AcrPull"
  principal_id                     = azurerm_user_assigned_identity.workload["pull"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

output "registry_login_server" {
  value = try(azurerm_container_registry.this[0].login_server, null)
}
