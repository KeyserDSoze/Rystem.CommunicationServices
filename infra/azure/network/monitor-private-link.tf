variable "enable_monitor_private_link" {
  description = "Explicit private-only Azure Monitor scope for the dedicated VNet. Review DNS impact before enabling."
  type        = bool
  default     = false
}

locals {
  monitor_link_create = var.enable_monitor_private_link && var.monitoring != null
  monitor_link_zones = toset([
    "privatelink.monitor.azure.com",
    "privatelink.oms.opinsights.azure.com",
    "privatelink.ods.opinsights.azure.com",
    "privatelink.agentsvc.azure-automation.net"
  ])
}

resource "terraform_data" "monitor_link_gate" {
  count = var.enable_monitor_private_link ? 1 : 0
  lifecycle {
    precondition {
      condition     = var.monitoring != null
      error_message = "Private Monitor linkage requires the explicit workspace and Application Insights foundation."
    }
  }
}

resource "azurerm_monitor_private_link_scope" "this" {
  count                 = local.monitor_link_create ? 1 : 0
  name                  = "${var.prefix}-monitor-scope"
  resource_group_name   = azurerm_resource_group.this.name
  ingestion_access_mode = "PrivateOnly"
  query_access_mode     = "PrivateOnly"
  tags                  = local.tags
  depends_on            = [terraform_data.monitor_link_gate]
}

resource "azurerm_monitor_private_link_scoped_service" "workspace" {
  count               = local.monitor_link_create ? 1 : 0
  name                = "${var.prefix}-workspace"
  resource_group_name = azurerm_resource_group.this.name
  scope_name          = azurerm_monitor_private_link_scope.this[0].name
  linked_resource_id  = azurerm_log_analytics_workspace.this[0].id
}

resource "azurerm_monitor_private_link_scoped_service" "insights" {
  count               = local.monitor_link_create ? 1 : 0
  name                = "${var.prefix}-insights"
  resource_group_name = azurerm_resource_group.this.name
  scope_name          = azurerm_monitor_private_link_scope.this[0].name
  linked_resource_id  = azurerm_application_insights.this[0].id
}

resource "azurerm_private_dns_zone" "monitor" {
  for_each            = local.monitor_link_create ? local.monitor_link_zones : toset([])
  name                = each.key
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_private_dns_zone_virtual_network_link" "monitor" {
  for_each              = azurerm_private_dns_zone.monitor
  name                  = "${var.prefix}-monitor-${replace(each.key, ".", "-")}"
  resource_group_name   = azurerm_resource_group.this.name
  private_dns_zone_name = each.value.name
  virtual_network_id    = azurerm_virtual_network.this.id
  registration_enabled  = false
  tags                  = local.tags
}

resource "azurerm_private_endpoint" "monitor" {
  count               = local.monitor_link_create ? 1 : 0
  name                = "${var.prefix}-monitor-pe"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  subnet_id           = azurerm_subnet.endpoints.id

  private_service_connection {
    name                           = "${var.prefix}-monitor"
    private_connection_resource_id = azurerm_monitor_private_link_scope.this[0].id
    subresource_names              = ["azuremonitor"]
    is_manual_connection           = false
  }

  private_dns_zone_group {
    name = "monitor"
    private_dns_zone_ids = concat(
      [for name in sort(keys(azurerm_private_dns_zone.monitor)) : azurerm_private_dns_zone.monitor[name].id],
      [azurerm_private_dns_zone.blob[0].id]
    )
  }

  tags = local.tags
  depends_on = [
    azurerm_monitor_private_link_scoped_service.workspace,
    azurerm_monitor_private_link_scoped_service.insights,
    azurerm_private_dns_zone_virtual_network_link.monitor,
    azurerm_private_dns_zone_virtual_network_link.blob
  ]
}

output "monitor_private_link_scope_id" {
  value = try(azurerm_monitor_private_link_scope.this[0].id, null)
}
