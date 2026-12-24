variable "app_service_health" {
  description = "Optional private Linux App Service acceptance candidate. No production service activation."
  type = object({
    name         = string
    image_digest = string
    sku_name     = string
    database_check = optional(bool,false)
    keyring_check = optional(object({
      suffix      = string
      key_version = string
    }))
    proxy_check = optional(object({
      host  = string
      peers = set(string)
    }))
  })
  default = null

  validation {
    condition = var.app_service_health == null ? true : (
      can(regex("^[a-z][a-z0-9-]{1,58}[a-z0-9]$",var.app_service_health.name)) &&
      !strcontains(var.app_service_health.name,"--") &&
      can(regex("^sha256:[0-9a-f]{64}$",var.app_service_health.image_digest)) &&
      var.app_service_health.image_digest != "sha256:0000000000000000000000000000000000000000000000000000000000000000" &&
      contains(["P0v3","P1v3"],var.app_service_health.sku_name)
    )
    error_message = "Use an explicitly reviewed globally unique name, immutable digest and supported Premium v3 plan."
  }

  validation {
    condition = var.app_service_health == null ? true : var.app_service_health.keyring_check == null ? true : (
      !var.app_service_health.database_check &&
      can(regex("^[a-z0-9][a-z0-9-]{1,28}[a-z0-9]$",var.app_service_health.keyring_check.suffix)) &&
      !strcontains(var.app_service_health.keyring_check.suffix,"--") &&
      can(regex("^[0-9a-f]{32}$",var.app_service_health.keyring_check.key_version)) &&
      var.app_service_health.keyring_check.key_version != "00000000000000000000000000000000"
    )
    error_message = "KeyRingCheck requires a dedicated suffix, nonzero pinned key version and no simultaneous database check."
  }

  validation {
    condition = var.app_service_health == null ? true : var.app_service_health.proxy_check == null ? true : (
      !var.app_service_health.database_check && var.app_service_health.keyring_check == null &&
      (var.app_service_health.proxy_check.host == "${var.app_service_health.name}.azurewebsites.net" ||
        can(regex("^${var.app_service_health.name}-[a-z0-9]{1,32}[.][a-z0-9]{2,40}[.]azurewebsites[.]net$",var.app_service_health.proxy_check.host))) &&
      length(split(".",var.app_service_health.proxy_check.host)[0]) <= 63 &&
      length(var.app_service_health.proxy_check.peers) >= 1 && length(var.app_service_health.proxy_check.peers) <= 8 &&
      alltrue([for peer in var.app_service_health.proxy_check.peers :
        try(cidrhost("${peer}/32",0)==peer && can(regex("^(10[.]|172[.](1[6-9]|2[0-9]|3[01])[.]|192[.]168[.])",peer)),false)
      ])
    )
    error_message = "ProxyCheck requires the reviewed platform hostname, 1–8 exact private IPv4 peers and no other acceptance mode."
  }
}

locals {
  app_service_proxy_requested = var.app_service_health == null ? false : var.app_service_health.proxy_check != null
  app_service_proxy_create = local.app_service_health_create && local.app_service_proxy_requested
  app_service_proxy_settings = local.app_service_proxy_create ? {
    HostRuntime__Profile = "ProxyCheck"
    HostRuntime__ProxyHost = var.app_service_health.proxy_check.host
    HostRuntime__ProxyPeers = join(",",sort(tolist(var.app_service_health.proxy_check.peers)))
    ASPNETCORE_FORWARDEDHEADERS_ENABLED = "false"
  } : {}
  app_service_database_requested = var.app_service_health == null ? false : var.app_service_health.database_check
  app_service_database_ready = var.postgres != null && contains(var.database_capabilities,"Postgres") && contains(var.database_capabilities,"PostgresTenant")
  app_service_health_create = var.app_service_health != null && var.registry_name != null && var.enable_workload_identities && (!local.app_service_database_requested || local.app_service_database_ready) && (!local.app_service_keyring_requested || local.app_service_keyring_ready)
  app_service_database_create = local.app_service_health_create && local.app_service_database_requested
  app_service_database_settings = local.app_service_database_create ? {
    HostRuntime__Profile = "DatabaseCheck"
    DatabaseAuthentication__Mode = "AzureManagedIdentity"
    DatabaseAuthentication__ManagedIdentityClientIds__Postgres = azurerm_user_assigned_identity.database["Postgres"].client_id
    DatabaseAuthentication__ManagedIdentityClientIds__PostgresTenant = azurerm_user_assigned_identity.database["PostgresTenant"].client_id
    ConnectionStrings__Postgres = "Host=${azurerm_postgresql_flexible_server.this[0].fqdn};Database=rystem;Username=rystem_auth;Search Path=rystem;SSL Mode=VerifyFull"
    ConnectionStrings__PostgresTenant = "Host=${azurerm_postgresql_flexible_server.this[0].fqdn};Database=rystem;Username=rystem_tenant;Search Path=rystem;SSL Mode=VerifyFull"
  } : {}
  app_service_health_settings = merge(local.health_app_flags,{
    WEBSITES_PORT                     = "8080"
    WEBSITES_ENABLE_APP_SERVICE_STORAGE = "false"
    WEBSITE_WARMUP_PATH               = "/api/health"
    WEBSITE_WARMUP_STATUSES           = "200"
  },local.app_service_database_settings,local.app_service_keyring_settings,local.app_service_proxy_settings)
}

resource "terraform_data" "app_service_health_gate" {
  count = var.app_service_health == null ? 0 : 1
  lifecycle {
    precondition {
      condition     = var.registry_name != null && var.enable_workload_identities
      error_message = "App Service acceptance requires the private registry and workload identity foundation."
    }
    precondition {
      condition     = !local.app_service_database_requested || local.app_service_database_ready
      error_message = "DatabaseCheck requires private PostgreSQL and the two explicitly selected auth/tenant identities."
    }
    precondition {
      condition     = !local.app_service_keyring_requested || local.app_service_keyring_ready
      error_message = "KeyRingCheck requires private Blob and Key Vault foundations and names distinct from operational resources."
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
    identity_ids = concat([azurerm_user_assigned_identity.app_service_pull[0].id],local.app_service_database_create ? [
      azurerm_user_assigned_identity.database["Postgres"].id,
      azurerm_user_assigned_identity.database["PostgresTenant"].id
    ] : [],local.app_service_keyring_create ? [azurerm_user_assigned_identity.app_service_keyring[0].id] : [])
  }

  site_config {
    always_on                               = true
    ftps_state                              = "Disabled"
    minimum_tls_version                     = "1.2"
    scm_minimum_tls_version                 = "1.2"
    health_check_path                       = "/api/health"
    health_check_eviction_time_in_min       = 10
    vnet_route_all_enabled                  = true
    container_registry_use_managed_identity = true
    container_registry_managed_identity_client_id = azurerm_user_assigned_identity.app_service_pull[0].client_id
    application_stack {
      docker_image_name   = "rystem/application@${var.app_service_health.image_digest}"
      docker_registry_url = "https://${azurerm_container_registry.this[0].login_server}"
    }
  }

  lifecycle {
    postcondition {
      condition = local.app_service_proxy_create ? self.default_hostname == var.app_service_health.proxy_check.host : true
      error_message = "The explicitly reviewed proxy hostname must match the actual platform default hostname."
    }
  }

  tags = local.tags
  depends_on = [
    azurerm_role_assignment.app_service_pull,
    azurerm_private_endpoint.registry,
    azurerm_private_dns_zone_virtual_network_link.registry,
    azurerm_postgresql_flexible_server_active_directory_administrator.group,
    azurerm_postgresql_flexible_server_database.application,
    azurerm_role_assignment.app_service_keyring_blob,
    azurerm_role_assignment.app_service_keyring_key,
    azurerm_private_endpoint.blob,
    azurerm_private_endpoint.vault,
    azurerm_private_dns_zone_virtual_network_link.blob,
    azurerm_private_dns_zone_virtual_network_link.vault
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
    runtime_profile = local.app_service_proxy_create ? "ProxyCheck" : local.app_service_keyring_create ? "KeyRingCheck" : local.app_service_database_create ? "DatabaseCheck" : "HealthOnly"
  } : null
}

output "app_service_proxy_acceptance" {
  description = "Private review-only transport metadata for ProxyCheck; not proof of actual proxy identity or deployment."
  sensitive   = true
  value = local.app_service_proxy_create ? {
    review_only        = true
    name               = var.app_service_health.name
    hostname           = azurerm_linux_web_app.health[0].default_hostname
    digest             = var.app_service_health.image_digest
    runtime_profile    = azurerm_linux_web_app.health[0].app_settings["HostRuntime__Profile"]
    proxy_host         = azurerm_linux_web_app.health[0].app_settings["HostRuntime__ProxyHost"]
    peers              = split(",",azurerm_linux_web_app.health[0].app_settings["HostRuntime__ProxyPeers"])
    ambient_forwarding = azurerm_linux_web_app.health[0].app_settings["ASPNETCORE_FORWARDEDHEADERS_ENABLED"]
  } : null
}
