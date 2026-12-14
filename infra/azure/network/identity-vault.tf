variable "enable_workload_identities" {
  description = "Create separate user-assigned identities for image pull and future runtime access."
  type        = bool
  default     = false
}

variable "vault" {
  description = "Optional private vault and explicit existing secret operator group. No secret values."
  type = object({
    name              = string
    tenant_id         = string
    operator_group_id = string
  })
  default = null

  validation {
    condition = var.vault == null ? true : (
      can(regex("^[a-z][a-z0-9-]{1,22}[a-z0-9]$", var.vault.name)) &&
      !strcontains(var.vault.name, "--") &&
      alltrue([for id in [var.vault.tenant_id, var.vault.operator_group_id] : can(regex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", id)) && id != "00000000-0000-0000-0000-000000000000"])
    )
    error_message = "Supply a reviewed vault name, tenant UUID and operator group UUID."
  }
}

resource "azurerm_user_assigned_identity" "workload" {
  for_each            = var.enable_workload_identities ? toset(["pull", "runtime"]) : toset([])
  name                = "${var.prefix}-${each.key}-identity"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_key_vault" "this" {
  count                         = var.vault == null ? 0 : 1
  name                          = var.vault.name
  location                      = azurerm_resource_group.this.location
  resource_group_name           = azurerm_resource_group.this.name
  tenant_id                     = var.vault.tenant_id
  sku_name                      = "standard"
  rbac_authorization_enabled    = true
  public_network_access_enabled = false
  purge_protection_enabled      = true
  soft_delete_retention_days    = 90

  network_acls {
    bypass         = "None"
    default_action = "Deny"
  }

  tags = local.tags

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_private_dns_zone" "vault" {
  count               = var.vault == null ? 0 : 1
  name                = "privatelink.vaultcore.azure.net"
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_private_dns_zone_virtual_network_link" "vault" {
  count                 = var.vault == null ? 0 : 1
  name                  = "${var.prefix}-vault-link"
  resource_group_name   = azurerm_resource_group.this.name
  private_dns_zone_name = azurerm_private_dns_zone.vault[0].name
  virtual_network_id    = azurerm_virtual_network.this.id
  registration_enabled  = false
  tags                  = local.tags
}

resource "azurerm_private_endpoint" "vault" {
  count               = var.vault == null ? 0 : 1
  name                = "${var.prefix}-vault-pe"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  subnet_id           = azurerm_subnet.endpoints.id

  private_service_connection {
    name                           = "${var.prefix}-vault"
    private_connection_resource_id = azurerm_key_vault.this[0].id
    subresource_names              = ["vault"]
    is_manual_connection           = false
  }

  private_dns_zone_group {
    name                 = "vault"
    private_dns_zone_ids = [azurerm_private_dns_zone.vault[0].id]
  }

  tags = local.tags
}

resource "azurerm_role_assignment" "vault_operator" {
  count                = var.vault == null ? 0 : 1
  scope                = azurerm_key_vault.this[0].id
  role_definition_name = "Key Vault Secrets Officer"
  principal_id         = var.vault.operator_group_id
  principal_type       = "Group"
}

output "vault_uri" {
  value = try(azurerm_key_vault.this[0].vault_uri, null)
}

output "workload_identities" {
  value = { for key, identity in azurerm_user_assigned_identity.workload : key => {
    id = identity.id
    client_id = identity.client_id
    principal_id = identity.principal_id
  } }
}
