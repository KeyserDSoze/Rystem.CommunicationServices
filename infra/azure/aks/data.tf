resource "azurerm_postgresql_flexible_server" "this" {
  name                          = "${var.name}-pg-${local.unique}"
  resource_group_name           = azurerm_resource_group.this.name
  location                      = azurerm_resource_group.this.location
  version                       = "17"
  delegated_subnet_id           = azurerm_subnet.postgres.id
  private_dns_zone_id           = azurerm_private_dns_zone.this["postgres"].id
  public_network_access_enabled = false
  sku_name                      = var.postgres_sku
  storage_mb                    = var.postgres_storage_mb
  auto_grow_enabled             = true
  backup_retention_days         = 35
  geo_redundant_backup_enabled  = false

  dynamic "high_availability" {
    for_each = var.postgres_high_availability ? [1] : []
    content {
      mode = "ZoneRedundant"
    }
  }

  authentication {
    active_directory_auth_enabled = true
    password_auth_enabled         = false
    tenant_id                     = data.azurerm_client_config.current.tenant_id
  }

  tags       = local.tags
  depends_on = [azurerm_private_dns_zone_virtual_network_link.this]

  lifecycle {
    prevent_destroy = true
    # Azure picks the availability zones; do not move them on later applies.
    ignore_changes = [zone, high_availability[0].standby_availability_zone]
  }
}

# The chart refuses replica limits that could need more connections than the server offers.
resource "azurerm_postgresql_flexible_server_configuration" "connections" {
  count     = var.postgres_max_connections == null ? 0 : 1
  name      = "max_connections"
  server_id = azurerm_postgresql_flexible_server.this.id
  value     = tostring(var.postgres_max_connections)
}

# Mail search (008): the prepare job creates the extension, which the server has to allow first.
resource "azurerm_postgresql_flexible_server_configuration" "extensions" {
  name       = "azure.extensions"
  server_id  = azurerm_postgresql_flexible_server.this.id
  value      = "PG_TRGM"
  depends_on = [azurerm_postgresql_flexible_server_configuration.connections]
}

resource "azurerm_postgresql_flexible_server_active_directory_administrator" "provisioner" {
  server_name         = azurerm_postgresql_flexible_server.this.name
  resource_group_name = azurerm_resource_group.this.name
  tenant_id           = data.azurerm_client_config.current.tenant_id
  object_id           = azurerm_user_assigned_identity.job["admin"].principal_id
  principal_name      = azurerm_user_assigned_identity.job["admin"].name
  principal_type      = "ServicePrincipal"
}

resource "azurerm_key_vault" "this" {
  name                          = "${trim(substr(var.name, 0, 14), "-")}-kv-${local.unique}"
  location                      = azurerm_resource_group.this.location
  resource_group_name           = azurerm_resource_group.this.name
  tenant_id                     = data.azurerm_client_config.current.tenant_id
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

# Created through the management API because the vault has no public data plane.
# Azure returns the existing key, without a new version, when it already exists.
resource "azurerm_resource_group_template_deployment" "data_protection_key" {
  name                = "${var.name}-data-protection-key"
  resource_group_name = azurerm_resource_group.this.name
  deployment_mode     = "Incremental"
  template_content = jsonencode({
    "$schema"      = "https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#"
    contentVersion = "1.0.0.0"
    resources = [{
      type       = "Microsoft.KeyVault/vaults/keys"
      apiVersion = "2023-07-01"
      name       = "${azurerm_key_vault.this.name}/data-protection"
      properties = { kty = "RSA", keySize = 3072, keyOps = ["wrapKey", "unwrapKey"] }
    }]
    outputs = {
      keyUriWithVersion = {
        type  = "String"
        value = "[reference(resourceId('Microsoft.KeyVault/vaults/keys', '${azurerm_key_vault.this.name}', 'data-protection')).keyUriWithVersion]"
      }
    }
  })
}

locals {
  data_protection_key_version = try(element(reverse(split("/", jsondecode(azurerm_resource_group_template_deployment.data_protection_key.output_content).keyUriWithVersion.value)), 0), null)
}

resource "azurerm_storage_account" "this" {
  name                             = "${substr(local.compact, 0, 16)}st${local.unique}"
  resource_group_name              = azurerm_resource_group.this.name
  location                         = azurerm_resource_group.this.location
  account_kind                     = "StorageV2"
  account_tier                     = "Standard"
  account_replication_type         = "LRS"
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

resource "azurerm_storage_container" "data_protection" {
  name                  = "dataprotection"
  storage_account_id    = azurerm_storage_account.this.id
  container_access_type = "private"

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_private_endpoint" "data" {
  for_each = {
    vault = { id = azurerm_key_vault.this.id, subresource = "vault" }
    blob  = { id = azurerm_storage_account.this.id, subresource = "blob" }
  }
  name                = "${var.name}-${each.key}-pe"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  subnet_id           = azurerm_subnet.endpoints.id

  private_service_connection {
    name                           = "${var.name}-${each.key}"
    private_connection_resource_id = each.value.id
    subresource_names              = [each.value.subresource]
    is_manual_connection           = false
  }

  private_dns_zone_group {
    name                 = each.key
    private_dns_zone_ids = [azurerm_private_dns_zone.this[each.key].id]
  }

  tags = local.tags
}

# Images contain only public code. Basic has no private endpoint; access needs Entra ID.
resource "azurerm_container_registry" "this" {
  name                   = "${substr(local.compact, 0, 40)}acr${local.unique}"
  resource_group_name    = azurerm_resource_group.this.name
  location               = azurerm_resource_group.this.location
  sku                    = "Basic"
  admin_enabled          = false
  anonymous_pull_enabled = false
  tags                   = local.tags
}

resource "azurerm_log_analytics_workspace" "this" {
  count               = var.log_daily_quota_gb == null ? 0 : 1
  name                = "${var.name}-logs"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  sku                 = "PerGB2018"
  retention_in_days   = 30
  daily_quota_gb      = var.log_daily_quota_gb
  tags                = local.tags
}

# Content of stored mail and attachments, encrypted by the applications before it is written. It stays when both are
# switched off.
resource "azurerm_storage_container" "content" {
  name                  = "mail-content"
  storage_account_id    = azurerm_storage_account.this.id
  container_access_type = "private"

  lifecycle {
    prevent_destroy = true
  }
}

# Removed messages stay recoverable for the 30 days of soft delete, not forever as old blob versions.
resource "azurerm_storage_management_policy" "content" {
  storage_account_id = azurerm_storage_account.this.id

  rule {
    name    = "mail-content-old-versions"
    enabled = true

    filters {
      prefix_match = ["${azurerm_storage_container.content.name}/"]
      blob_types   = ["blockBlob"]
    }

    actions {
      version {
        delete_after_days_since_creation = 30
      }
    }
  }
}

# The logs of the applications only, through Container insights.
resource "azurerm_monitor_data_collection_rule" "logs" {
  count               = var.log_daily_quota_gb == null ? 0 : 1
  name                = "MSCI-${var.location}-${var.name}-aks"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  kind                = "Linux"

  destinations {
    log_analytics {
      workspace_resource_id = azurerm_log_analytics_workspace.this[0].id
      name                  = "workspace"
    }
  }

  data_flow {
    streams      = ["Microsoft-ContainerLogV2", "Microsoft-KubeEvents"]
    destinations = ["workspace"]
  }

  data_sources {
    extension {
      name           = "ContainerInsightsExtension"
      extension_name = "ContainerInsights"
      streams        = ["Microsoft-ContainerLogV2", "Microsoft-KubeEvents"]
      extension_json = jsonencode({
        dataCollectionSettings = {
          interval               = "5m"
          namespaceFilteringMode = "Include"
          namespaces             = ["rystem"]
          enableContainerLogV2   = true
        }
      })
    }
  }

  tags = local.tags
}

resource "azurerm_monitor_data_collection_rule_association" "logs" {
  count                   = var.log_daily_quota_gb == null ? 0 : 1
  name                    = "ContainerInsightsExtension"
  target_resource_id      = azurerm_kubernetes_cluster.this.id
  data_collection_rule_id = azurerm_monitor_data_collection_rule.logs[0].id
}
