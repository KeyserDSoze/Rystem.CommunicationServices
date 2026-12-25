variable "email_api_application" {
  description = "Optional isolated email API acceptance app, internal TCP TLS only. No workers or admin routes."
  type = object({
    image_digest            = string
    dns_resolver            = string
    pfx_secret_name         = string
    pfx_secret_version      = string
    password_secret_name    = string
    password_secret_version = string
  })
  default = null

  validation {
    condition = var.email_api_application == null ? true : (
      can(regex("^sha256:[0-9a-f]{64}$", var.email_api_application.image_digest)) &&
      try(cidrhost("${var.email_api_application.dns_resolver}/32",0) == var.email_api_application.dns_resolver && can(regex("^10\\.", var.email_api_application.dns_resolver)),false) &&
      alltrue([for name in [var.email_api_application.pfx_secret_name,var.email_api_application.password_secret_name] : can(regex("^[A-Za-z0-9-]{1,127}$",name))]) &&
      alltrue([for version in [var.email_api_application.pfx_secret_version,var.email_api_application.password_secret_version] : (can(regex("^[0-9a-f]{32}$",version)) && version != "00000000000000000000000000000000")]) &&
      lower(var.email_api_application.pfx_secret_name) != lower(var.email_api_application.password_secret_name)
    )
    error_message = "Use a reviewed digest, canonical private IPv4 resolver and distinct pinned TLS secrets."
  }
}

locals {
  email_api_required = toset(concat(["Postgres","PostgresTenant"],local.email_candidate_profile_capabilities.api))
  email_api_ready = local.health_app_ready && var.postgres != null && var.vault != null && length(setsubtract(local.email_api_required,var.database_capabilities)) == 0
  email_api_create = var.email_api_application != null && local.email_api_ready
  email_api_refs = local.email_api_create ? {
    api-pfx = {
      name = var.email_api_application.pfx_secret_name
      version = var.email_api_application.pfx_secret_version
      env = "BackendTls__PfxBase64"
    }
    api-password = {
      name = var.email_api_application.password_secret_name
      version = var.email_api_application.password_secret_version
      env = "BackendTls__Password"
    }
  } : {}
  email_api_flags = local.email_api_create ? merge(local.health_app_flags,{
    HostRuntime__Profile = "EmailApi"
    Administration__Enabled = "true"
    EmailPublicApi__Enabled = "true"
    ASPNETCORE_HTTP_PORTS = ""
    BackendTls__Mode = "ExplicitPfx"
    BackendTls__Host = "email-api.internal"
    DatabaseAuthentication__Mode = "AzureManagedIdentity"
    EmailDns__ResolverAddress = var.email_api_application.dns_resolver
    EmailDns__ResolverPort = "53"
    EmailDns__RequireAuthenticatedData = "true"
    EmailDns__AllowTestDomains = "false"
  },{
    for capability in local.email_api_required :
    "ConnectionStrings__${capability}" => "Host=${azurerm_postgresql_flexible_server.this[0].fqdn};Database=rystem;Username=${local.email_candidate_roles[capability]};Search Path=rystem;SSL Mode=VerifyFull"
  },{
    for capability in local.email_api_required :
    "DatabaseAuthentication__ManagedIdentityClientIds__${capability}" => azurerm_user_assigned_identity.database[capability].client_id
  }, lookup(local.telemetry_flags,"api",{}), local.email_template_flags) : {}
}

resource "terraform_data" "email_api_gate" {
  count = var.email_api_application == null ? 0 : 1
  lifecycle {
    precondition {
      condition = local.email_api_ready
      error_message = "Email API requires the private registry/environment/vault/database and seven dedicated database identities."
    }
    precondition {
      condition = length(setintersection(
        toset([lower(var.email_api_application.pfx_secret_name),lower(var.email_api_application.password_secret_name)]),
        toset(concat([for item in values(local.db_tls_refs) : lower(item.name)],[for item in values(local.portal_refs) : lower(item.name)],[for name in values(var.runtime_secret_names) : lower(name)]))
      )) == 0
      error_message = "Email API TLS secret names must be distinct from all other runtime certificate/secret names."
    }
  }
}

resource "azurerm_user_assigned_identity" "email_api_tls" {
  count = local.email_api_create ? 1 : 0
  name = "${var.prefix}-email-api-tls"
  location = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags = local.tags
  depends_on = [terraform_data.email_api_gate]
}

resource "azurerm_role_assignment" "email_api_tls" {
  for_each = local.email_api_refs
  scope = "${azurerm_key_vault.this[0].id}/secrets/${each.value.name}"
  role_definition_name = "Key Vault Secrets User"
  principal_id = azurerm_user_assigned_identity.email_api_tls[0].principal_id
  principal_type = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_container_app" "email_api" {
  count = local.email_api_create ? 1 : 0
  name = local.runtime_app_names["email-api"]
  resource_group_name = azurerm_resource_group.this.name
  container_app_environment_id = azurerm_container_app_environment.internal[0].id
  revision_mode = "Single"
  workload_profile_name = "Consumption"

  identity {
    type = "UserAssigned"
    identity_ids = concat(
      [azurerm_user_assigned_identity.workload["pull"].id,azurerm_user_assigned_identity.email_api_tls[0].id],
      [for capability in sort(tolist(local.email_api_required)) : azurerm_user_assigned_identity.database[capability].id],
      contains(keys(local.metrics_publisher_refs),"api") ? [azurerm_user_assigned_identity.metrics_publisher["api"].id] : []
    )
  }
  registry {
    server = azurerm_container_registry.this[0].login_server
    identity = azurerm_user_assigned_identity.workload["pull"].id
  }
  dynamic "secret" {
    for_each = local.email_api_refs
    content {
      name = secret.key
      identity = azurerm_user_assigned_identity.email_api_tls[0].id
      key_vault_secret_id = "https://${var.vault.name}.vault.azure.net/secrets/${secret.value.name}/${secret.value.version}"
    }
  }
  dynamic "secret" {
    for_each = try(local.metrics_publisher_refs["api"],{})
    content {
      name = secret.key
      identity = azurerm_user_assigned_identity.metrics_publisher["api"].id
      key_vault_secret_id = "https://${var.vault.name}.vault.azure.net/secrets/${secret.value.name}/${secret.value.version}"
    }
  }
  ingress {
    external_enabled = false
    transport = "tcp"
    target_port = 8443
    exposed_port = local.runtime_tcp_ports["email-api"]
    traffic_weight {
      latest_revision = true
      percentage = 100
    }
  }
  template {
    min_replicas = 1
    max_replicas = 1
    container {
      name = "application"
      image = "${azurerm_container_registry.this[0].login_server}/rystem/application@${var.email_api_application.image_digest}"
      cpu = 0.5
      memory = "1Gi"
      dynamic "env" {
        for_each = local.email_api_flags
        content {
          name = env.key
          value = env.value
        }
      }
      dynamic "env" {
        for_each = local.email_api_refs
        content {
          name = env.value.env
          secret_name = env.key
        }
      }
      dynamic "env" {
        for_each = try(local.metrics_publisher_refs["api"],{})
        content {
          name = env.value.env
          secret_name = env.key
        }
      }
      startup_probe {
        transport = "HTTPS"
        port = 8443
        path = "/api/health"
        interval_seconds = 5
        timeout = 3
        failure_count_threshold = 24
      }
      liveness_probe {
        transport = "HTTPS"
        port = 8443
        path = "/api/health"
        interval_seconds = 10
        timeout = 3
        failure_count_threshold = 3
      }
      readiness_probe {
        transport = "HTTPS"
        port = 8443
        path = "/api/ready"
        interval_seconds = 10
        timeout = 5
        failure_count_threshold = 3
      }
    }
  }
  tags = local.tags
  depends_on = [
    terraform_data.email_api_gate,
    terraform_data.runtime_image_gate,
    terraform_data.telemetry_gate,
    terraform_data.metrics_publisher_gate,
    azurerm_role_assignment.metrics_publisher,
    azurerm_role_assignment.email_api_tls,
    azurerm_role_assignment.registry_pull,
    azurerm_private_endpoint.registry,
    azurerm_private_dns_zone_virtual_network_link.registry,
    azurerm_private_endpoint.vault,
    azurerm_private_dns_zone_virtual_network_link.vault,
    azurerm_postgresql_flexible_server_active_directory_administrator.group,
    azurerm_postgresql_flexible_server_database.application
  ]
}

output "email_api_acceptance" {
  value = local.email_api_create ? {
    app_name = azurerm_container_app.email_api[0].name
    port = 10443
    tls_name = "email-api.internal"
  } : null
}
