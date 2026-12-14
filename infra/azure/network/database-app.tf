variable "database_application" {
  description = "Optional isolated database-ready acceptance workload. No ingress, mail, or bootstrap privileges."
  type = object({
    image_digest     = string
    dns_resolver     = string
    require_dns_ad   = bool
  })
  default = null

  validation {
    condition = var.database_application == null ? true : (
      can(regex("^sha256:[0-9a-f]{64}$", var.database_application.image_digest)) &&
      try(cidrhost("${var.database_application.dns_resolver}/32", 0) == var.database_application.dns_resolver &&
        can(regex("^10\\.", var.database_application.dns_resolver)), false)
    )
    error_message = "Supply a reviewed immutable digest and canonical trusted private 10/8 IPv4 resolver address."
  }
}

locals {
  db_app_enabled = var.database_application != null
  db_app_ready = (
    local.health_app_ready && var.postgres != null && local.dp_create &&
    contains(var.database_capabilities, "Postgres") && contains(var.database_capabilities, "PostgresTenant")
  )
  db_app_create = local.db_app_enabled && local.db_app_ready

  # Construct from reviewed resources and fixed role aliases, never arbitrary
  # connection-string or environment-variable input.
  db_app_flags = local.db_app_create ? merge(local.health_app_flags, {
    Administration__Enabled = "true"
    DatabaseAuthentication__Mode = "AzureManagedIdentity"
    DatabaseAuthentication__ManagedIdentityClientIds__Postgres = azurerm_user_assigned_identity.database["Postgres"].client_id
    DatabaseAuthentication__ManagedIdentityClientIds__PostgresTenant = azurerm_user_assigned_identity.database["PostgresTenant"].client_id
    ConnectionStrings__Postgres = "Host=${azurerm_postgresql_flexible_server.this[0].fqdn};Database=rystem;Username=rystem_auth;Search Path=rystem;SSL Mode=VerifyFull"
    ConnectionStrings__PostgresTenant = "Host=${azurerm_postgresql_flexible_server.this[0].fqdn};Database=rystem;Username=rystem_tenant;Search Path=rystem;SSL Mode=VerifyFull"
    EmailDns__ResolverAddress = var.database_application.dns_resolver
    EmailDns__ResolverPort = "53"
    EmailDns__RequireAuthenticatedData = tostring(var.database_application.require_dns_ad)
    EmailDns__AllowTestDomains = "false"
    DataProtection__Mode = "AzureBlobKeyVault"
    DataProtection__VerifyOnStartup = "true"
    DataProtection__ApplicationName = var.shared_data_protection.application_name
    DataProtection__Azure__Account = azurerm_storage_account.blob[0].name
    DataProtection__Azure__Container = azurerm_storage_container.data_protection[0].name
    DataProtection__Azure__VaultName = azurerm_key_vault.this[0].name
    DataProtection__Azure__KeyName = var.shared_data_protection.key_name
    DataProtection__Azure__KeyVersion = var.shared_data_protection.key_version
    DataProtection__Azure__ManagedIdentityClientId = azurerm_user_assigned_identity.data_protection[0].client_id
  }) : {}
}

resource "terraform_data" "db_app_gate" {
  count = local.db_app_enabled ? 1 : 0
  lifecycle {
    precondition {
      condition     = local.db_app_ready
      error_message = "Database acceptance requires private registry, environment, PostgreSQL, separate auth/tenant identities and shared key ring."
    }
    precondition {
      condition     = var.database_application.require_dns_ad
      error_message = "This Azure acceptance workload requires a reviewed DNSSEC-validating resolver with authenticated data."
    }
  }
}

resource "azurerm_container_app" "database" {
  count                        = local.db_app_create ? 1 : 0
  name                         = "${substr(var.prefix, 0, 23)}-dbcheck"
  resource_group_name          = azurerm_resource_group.this.name
  container_app_environment_id = azurerm_container_app_environment.internal[0].id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"

  identity {
    type = "UserAssigned"
    identity_ids = [
      azurerm_user_assigned_identity.workload["pull"].id,
      azurerm_user_assigned_identity.database["Postgres"].id,
      azurerm_user_assigned_identity.database["PostgresTenant"].id,
      azurerm_user_assigned_identity.data_protection[0].id
    ]
  }

  registry {
    server   = azurerm_container_registry.this[0].login_server
    identity = azurerm_user_assigned_identity.workload["pull"].id
  }

  template {
    min_replicas = 1
    max_replicas = 1

    container {
      name   = "application"
      image  = "${azurerm_container_registry.this[0].login_server}/rystem/application@${var.database_application.image_digest}"
      cpu    = 0.5
      memory = "1Gi"

      dynamic "env" {
        for_each = local.db_app_flags
        content {
          name  = env.key
          value = env.value
        }
      }

      startup_probe {
        transport               = "HTTP"
        port                    = 8080
        path                    = "/api/health"
        interval_seconds        = 5
        timeout                 = 3
        failure_count_threshold = 24
      }

      liveness_probe {
        transport               = "HTTP"
        port                    = 8080
        path                    = "/api/health"
        interval_seconds        = 10
        timeout                 = 3
        failure_count_threshold = 3
      }

      readiness_probe {
        transport               = "HTTP"
        port                    = 8080
        path                    = "/api/ready"
        interval_seconds        = 10
        timeout                 = 5
        failure_count_threshold = 3
      }
    }
  }

  # No ingress. The application still requires HTTPS for administration;
  # plain HTTP is used only by the platform probes. No public/email routes.
  tags = local.tags
  depends_on = [
    terraform_data.db_app_gate,
    azurerm_role_assignment.registry_pull,
    azurerm_private_endpoint.registry,
    azurerm_private_dns_zone_virtual_network_link.registry,
    azurerm_postgresql_flexible_server_active_directory_administrator.group,
    azurerm_postgresql_flexible_server_database.application,
    azurerm_role_assignment.data_protection_blob,
    azurerm_role_assignment.data_protection_key,
    azurerm_private_endpoint.blob,
    azurerm_private_endpoint.vault,
    azurerm_private_dns_zone_virtual_network_link.blob,
    azurerm_private_dns_zone_virtual_network_link.vault
  ]
}

output "database_application_id" {
  value = try(azurerm_container_app.database[0].id, null)
}
