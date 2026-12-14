variable "enable_container_apps_environment" {
  description = "Create an internal workload-profile environment, without applications or external ingress."
  type        = bool
  default     = false
}

variable "monitoring" {
  description = "Optional disconnected monitoring resources; configure private telemetry only after privacy review."
  type = object({
    daily_quota_gb = number
  })
  default = null

  validation {
    condition     = var.monitoring == null ? true : var.monitoring.daily_quota_gb >= 0.1 && var.monitoring.daily_quota_gb <= 10
    error_message = "Supply a reviewed daily Log Analytics quota of 0.1 to 10 GB."
  }
}

resource "azurerm_container_app_environment" "internal" {
  count                          = var.enable_container_apps_environment ? 1 : 0
  name                           = "${var.prefix}-apps"
  location                       = azurerm_resource_group.this.location
  resource_group_name            = azurerm_resource_group.this.name
  infrastructure_subnet_id       = azurerm_subnet.apps.id
  internal_load_balancer_enabled = true
  public_network_access          = "Disabled"
  logs_destination               = "" # AzureRM empty value disables log export

  workload_profile {
    name                  = "Consumption"
    workload_profile_type = "Consumption"
  }

  tags = local.tags
}

resource "azurerm_private_dns_zone" "apps" {
  count               = var.enable_container_apps_environment ? 1 : 0
  name                = azurerm_container_app_environment.internal[0].default_domain
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_private_dns_zone_virtual_network_link" "apps" {
  count                 = var.enable_container_apps_environment ? 1 : 0
  name                  = "${var.prefix}-apps-link"
  resource_group_name   = azurerm_resource_group.this.name
  private_dns_zone_name = azurerm_private_dns_zone.apps[0].name
  virtual_network_id    = azurerm_virtual_network.this.id
  registration_enabled  = false
  tags                  = local.tags
}

resource "azurerm_private_dns_a_record" "apps" {
  for_each            = var.enable_container_apps_environment ? toset(["@", "*"]) : toset([])
  name                = each.key
  zone_name           = azurerm_private_dns_zone.apps[0].name
  resource_group_name = azurerm_resource_group.this.name
  ttl                 = 60
  records             = [azurerm_container_app_environment.internal[0].static_ip_address]
  tags                = local.tags
}

# These resources are deliberately disconnected from the environment and app.
# Do not configure exports before private Monitor connectivity and redaction.
resource "azurerm_log_analytics_workspace" "this" {
  count                         = var.monitoring == null ? 0 : 1
  name                          = "${var.prefix}-logs"
  location                      = azurerm_resource_group.this.location
  resource_group_name           = azurerm_resource_group.this.name
  sku                           = "PerGB2018"
  retention_in_days             = 30
  daily_quota_gb                = var.monitoring.daily_quota_gb
  internet_ingestion_enabled    = false
  internet_query_enabled        = false
  local_authentication_enabled  = false
  tags                          = local.tags
}

resource "azurerm_application_insights" "this" {
  count                         = var.monitoring == null ? 0 : 1
  name                          = "${var.prefix}-insights"
  location                      = azurerm_resource_group.this.location
  resource_group_name           = azurerm_resource_group.this.name
  workspace_id                  = azurerm_log_analytics_workspace.this[0].id
  application_type              = "web"
  internet_ingestion_enabled    = false
  internet_query_enabled        = false
  local_authentication_enabled  = false
  tags                          = local.tags
}

output "container_apps_environment_id" {
  value = try(azurerm_container_app_environment.internal[0].id, null)
}

output "container_apps_private_domain" {
  value = try(azurerm_container_app_environment.internal[0].default_domain, null)
}

output "monitoring_resource_ids" {
  value = var.monitoring == null ? null : {
    workspace = azurerm_log_analytics_workspace.this[0].id
    insights  = azurerm_application_insights.this[0].id
  }
}
