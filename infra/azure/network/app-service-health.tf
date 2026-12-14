variable "app_service_health" {
  description = "Optional separate Linux App Service health-only acceptance candidate. No production service activation."
  type = object({
    name         = string
    image_digest = string
    sku_name     = string
  })
  default = null

  validation {
    condition = var.app_service_health == null ? true : (
      can(regex("^[a-z][a-z0-9-]{1,58}[a-z0-9]$",var.app_service_health.name)) &&
      !strcontains(var.app_service_health.name,"--") &&
      can(regex("^sha256:[0-9a-f]{64}$",var.app_service_health.image_digest)) &&
      var.app_service_health.image_digest != "sha256:${strrep("0",64)}" &&
      contains(["P0v3","P1v3"],var.app_service_health.sku_name)
    )
    error_message = "Use an explicitly reviewed globally unique name, immutable digest and supported Premium v3 plan."
  }
}

locals {
  app_service_health_create = var.app_service_health != null && var.registry_name != null && var.enable_workload_identities
  app_service_health_settings = merge(local.health_app_flags,{
    WEBSITES_PORT                     = "8080"
    WEBSITES_ENABLE_APP_SERVICE_STORAGE = "false"
    WEBSITE_WARMUP_PATH               = "/api/health"
    WEBSITE_WARMUP_STATUSES           = "200"
  })
}

resource "terraform_data" "app_service_health_gate" {
  count = var.app_service_health == null ? 0 : 1
  lifecycle {
    precondition {
      condition     = local.app_service_health_create
      error_message = "App Service health acceptance requires the private registry and workload identity foundation."
    }
  }
}

# Independent fourth /24, not shared with ACA or the private endpoint subnet.
resource "azurerm_subnet" "app_service" {
  count                = local.app_service_health_create ? 1 : 0
  name                 = "app-service-integration"
  resource_group_name  = azurerm_resource_group.this.name
  virtual_network_name = azurerm_virtual_network.this.name
  address_prefixes     = [cidrsubnet(var.vnet_cidr,4,3)]

  delegation {
    name = "app-service"
    service_delegation {
      name    = "Microsoft.Web/serverFarms"
      actions = ["Microsoft.Network/virtualNetworks/subnets/action"]
    }
  }
}

resource "azurerm_service_plan" "health" {
  count               = local.app_service_health_create ? 1 : 0
  name                = "${var.prefix}-appservice-health"
  resource_group_name = azurerm_resource_group.this.name
  location            = azurerm_resource_group.this.location
  os_type             = "Linux"
  sku_name            = var.app_service_health.sku_name
  worker_count        = 1
  tags                = local.tags
  depends_on          = [terraform_data.app_service_health_gate]
}

resource "azurerm_user_assigned_identity" "app_service_pull" {
  count               = local.app_service_health_create ? 1 : 0
  name                = "${var.prefix}-appservice-pull"
  resource_group_name = azurerm_resource_group.this.name
  location            = azurerm_resource_group.this.location
  tags                = local.tags
}

resource "azurerm_role_assignment" "app_service_pull" {
  count                            = local.app_service_health_create ? 1 : 0
  scope                            = azurerm_container_registry.this[0].id
  role_definition_name             = "AcrPull"
  principal_id                     = azurerm_user_assigned_identity.app_service_pull[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_linux_web_app" "health" {
  count                                         = local.app_service_health_create ? 1 : 0
  name                                          = var.app_service_health.name
  resource_group_name                           = azurerm_resource_group.this.name
  location                                      = azurerm_resource_group.this.location
  service_plan_id                               = azurerm_service_plan.health[0].id
  public_network_access_enabled                 = false
  https_only                                    = true
  ftp_publish_basic_authentication_enabled      = false
  webdeploy_publish_basic_authentication_enabled = false
  virtual_network_subnet_id                     = azurerm_subnet.app_service[0].id
  vnet_image_pull_enabled                       = true
  app_settings                                  = local.app_service_health_settings

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.app_service_pull[0].id]
  }

  site_config {
    always_on                               = true
    ftps_state                              = "Disabled"
    minimum_tls_version                     = "1.2"
    scm_minimum_tls_version                 = "1.2"
    health_check_path                       = "/api/health"
    vnet_route_all_enabled                  = true
    container_registry_use_managed_identity = true
    container_registry_managed_identity_client_id = azurerm_user_assigned_identity.app_service_pull[0].client_id
    application_stack {
      docker_image_name   = "rystem/application@${var.app_service_health.image_digest}"
      docker_registry_url = "https://${azurerm_container_registry.this[0].login_server}"
    }
  }

  tags = local.tags
  depends_on = [
    azurerm_role_assignment.app_service_pull,
    azurerm_private_endpoint.registry,
    azurerm_private_dns_zone_virtual_network_link.registry
  ]
}

resource "azurerm_private_dns_zone" "app_service" {
  count               = local.app_service_health_create ? 1 : 0
  name                = "privatelink.azurewebsites.net"
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_private_dns_zone_virtual_network_link" "app_service" {
  count                 = local.app_service_health_create ? 1 : 0
  name                  = "${var.prefix}-appservice-link"
  resource_group_name   = azurerm_resource_group.this.name
  private_dns_zone_name = azurerm_private_dns_zone.app_service[0].name
  virtual_network_id    = azurerm_virtual_network.this.id
  registration_enabled  = false
  tags                  = local.tags
}

resource "azurerm_private_endpoint" "app_service" {
  count               = local.app_service_health_create ? 1 : 0
  name                = "${var.prefix}-appservice-pe"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  subnet_id           = azurerm_subnet.endpoints.id

  private_service_connection {
    name                           = "${var.prefix}-appservice"
    private_connection_resource_id = azurerm_linux_web_app.health[0].id
    subresource_names              = ["sites"]
    is_manual_connection           = false
  }
  private_dns_zone_group {
    name                 = "app-service"
    private_dns_zone_ids = [azurerm_private_dns_zone.app_service[0].id]
  }
  tags = local.tags
  depends_on = [azurerm_private_dns_zone_virtual_network_link.app_service]
}

output "app_service_health_acceptance" {
  description = "Review-only separate health candidate, not an applied or reachable deployment guarantee."
  value = local.app_service_health_create ? {
    review_only = true
    name        = var.app_service_health.name
    hostname    = azurerm_linux_web_app.health[0].default_hostname
    repository  = "rystem/application"
    digest      = var.app_service_health.image_digest
    sku         = var.app_service_health.sku_name
    visibility  = "private-endpoint"
  } : null
}
