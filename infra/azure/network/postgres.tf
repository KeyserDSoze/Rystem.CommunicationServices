# Opt-in; no password or connection string is accepted by Terraform.
variable "postgres" {
  description = "Private PostgreSQL settings and an existing reviewed Entra administrator group. Null leaves the database absent."
  type = object({
    name               = string
    tenant_id          = string
    admin_group_id     = string
    admin_group_name   = string
    sku_name           = string
    storage_mb         = number
  })
  default = null

  validation {
    condition = var.postgres == null ? true : (
      can(regex("^[a-z][a-z0-9-]{1,61}[a-z0-9]$", var.postgres.name)) &&
      alltrue([for id in [var.postgres.tenant_id, var.postgres.admin_group_id] : can(regex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", id)) && id != "00000000-0000-0000-0000-000000000000"]) &&
      length(trimspace(var.postgres.admin_group_name)) > 0 &&
      length(var.postgres.admin_group_name) <= 128 &&
      can(regex("^GP_Standard_[A-Za-z0-9_]+$", var.postgres.sku_name)) &&
      contains([32768, 65536, 131072, 262144, 524288, 1048576], var.postgres.storage_mb)
    )
    error_message = "Supply a reviewed PostgreSQL name, Entra group and tenant, general-purpose SKU and supported storage tier."
  }
}

resource "azurerm_postgresql_flexible_server" "this" {
  count                         = var.postgres == null ? 0 : 1
  name                          = var.postgres.name
  resource_group_name           = azurerm_resource_group.this.name
  location                      = azurerm_resource_group.this.location
  version                       = "17"
  delegated_subnet_id           = azurerm_subnet.postgres.id
  private_dns_zone_id           = azurerm_private_dns_zone.postgres.id
  public_network_access_enabled = false
  sku_name                      = var.postgres.sku_name
  storage_mb                    = var.postgres.storage_mb
  auto_grow_enabled             = true
  backup_retention_days         = 35
  geo_redundant_backup_enabled  = false

  authentication {
    active_directory_auth_enabled = true
    password_auth_enabled         = false
    tenant_id                     = var.postgres.tenant_id
  }

  tags       = local.tags
  depends_on = [azurerm_private_dns_zone_virtual_network_link.postgres]

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_postgresql_flexible_server_active_directory_administrator" "group" {
  count               = var.postgres == null ? 0 : 1
  server_name         = azurerm_postgresql_flexible_server.this[0].name
  resource_group_name = azurerm_resource_group.this.name
  tenant_id           = var.postgres.tenant_id
  object_id           = var.postgres.admin_group_id
  principal_name      = var.postgres.admin_group_name
  principal_type      = "Group"
}

resource "azurerm_postgresql_flexible_server_database" "application" {
  count     = var.postgres == null ? 0 : 1
  name      = "rystem"
  server_id = azurerm_postgresql_flexible_server.this[0].id
  charset   = "UTF8"
  collation = "en_US.utf8"

  lifecycle {
    prevent_destroy = true
  }
}

output "postgres_fqdn" {
  value = try(azurerm_postgresql_flexible_server.this[0].fqdn, null)
}

output "postgres_database_name" {
  value = try(azurerm_postgresql_flexible_server_database.application[0].name, null)
}
