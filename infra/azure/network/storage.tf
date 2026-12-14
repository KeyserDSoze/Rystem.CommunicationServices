variable "blob_storage" {
  description = "Optional dedicated Blob Storage account; no container data or credentials in Terraform."
  type = object({
    name        = string
    replication = string
  })
  default = null

  validation {
    condition = var.blob_storage == null ? true : (
      can(regex("^[a-z0-9]{3,24}$", var.blob_storage.name)) &&
      contains(["LRS", "ZRS"], var.blob_storage.replication)
    )
    error_message = "Use a globally unique storage name and an explicitly reviewed LRS or ZRS replication policy."
  }
}

resource "azurerm_storage_account" "blob" {
  count                            = var.blob_storage == null ? 0 : 1
  name                             = var.blob_storage.name
  resource_group_name              = azurerm_resource_group.this.name
  location                         = azurerm_resource_group.this.location
  account_kind                     = "StorageV2"
  account_tier                     = "Standard"
  account_replication_type         = var.blob_storage.replication
  access_tier                      = "Hot"
  https_traffic_only_enabled       = true
  min_tls_version                  = "TLS1_2"
  public_network_access_enabled    = false
  allow_nested_items_to_be_public  = false
  shared_access_key_enabled        = false
  default_to_oauth_authentication  = true
  cross_tenant_replication_enabled = false

  network_rules {
    default_action = "Deny"
    bypass         = ["None"]
  }

  blob_properties {
    versioning_enabled = true

    delete_retention_policy {
      days = 30
    }

    container_delete_retention_policy {
      days = 30
    }
  }

  tags = local.tags

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_private_dns_zone" "blob" {
  count               = var.blob_storage != null || local.monitor_link_create ? 1 : 0
  name                = "privatelink.blob.core.windows.net"
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_private_dns_zone_virtual_network_link" "blob" {
  count                 = var.blob_storage != null || local.monitor_link_create ? 1 : 0
  name                  = "${var.prefix}-blob-link"
  resource_group_name   = azurerm_resource_group.this.name
  private_dns_zone_name = azurerm_private_dns_zone.blob[0].name
  virtual_network_id    = azurerm_virtual_network.this.id
  registration_enabled  = false
  tags                  = local.tags
}

resource "azurerm_private_endpoint" "blob" {
  count               = var.blob_storage == null ? 0 : 1
  name                = "${var.prefix}-blob-pe"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  subnet_id           = azurerm_subnet.endpoints.id

  private_service_connection {
    name                           = "${var.prefix}-blob"
    private_connection_resource_id = azurerm_storage_account.blob[0].id
    subresource_names              = ["blob"]
    is_manual_connection           = false
  }

  private_dns_zone_group {
    name                 = "blob"
    private_dns_zone_ids = [azurerm_private_dns_zone.blob[0].id]
  }

  tags = local.tags
}

output "blob_account_id" {
  value = try(azurerm_storage_account.blob[0].id, null)
}

output "blob_endpoint" {
  value = try(azurerm_storage_account.blob[0].primary_blob_endpoint, null)
}
