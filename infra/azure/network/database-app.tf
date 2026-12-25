variable "database_application" {
  description = "Optional isolated database-ready acceptance workload. No ingress, mail, or bootstrap privileges."
  type = object({
    image_digest     = string
    dns_resolver     = string
    require_dns_ad   = bool
    tls = optional(object({
      pfx_secret_name         = string
      pfx_secret_version      = string
      password_secret_name    = string
      password_secret_version = string
    }))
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

  validation {
    condition = var.database_application == null ? true : var.database_application.tls == null ? true : (
      alltrue([for name in [var.database_application.tls.pfx_secret_name, var.database_application.tls.password_secret_name] : can(regex("^[A-Za-z0-9-]{1,127}$", name))]) &&
      alltrue([for version in [var.database_application.tls.pfx_secret_version, var.database_application.tls.password_secret_version] : (can(regex("^[0-9a-f]{32}$", version)) && version != "00000000000000000000000000000000")]) &&
      lower(var.database_application.tls.pfx_secret_name) != lower(var.database_application.tls.password_secret_name)
    )
    error_message = "TLS requires distinct explicit secret names and pinned versions."
  }
}

locals {
  db_app_enabled = var.database_application != null
  db_app_ready = (
    local.health_app_ready && var.postgres != null && local.dp_create &&
    contains(var.database_capabilities, "Postgres") && contains(var.database_capabilities, "PostgresTenant")
  )
  db_app_create = local.db_app_enabled && local.db_app_ready
  db_tls_requested = var.database_application == null ? false : var.database_application.tls != null
  db_tls_enabled   = local.db_app_create && local.db_tls_requested
  db_tls_refs = local.db_tls_enabled ? {
    "backend-pfx" = {
      name    = var.database_application.tls.pfx_secret_name
      version = var.database_application.tls.pfx_secret_version
      env     = "BackendTls__PfxBase64"
    }
    "backend-password" = {
      name    = var.database_application.tls.password_secret_name
      version = var.database_application.tls.password_secret_version
      env     = "BackendTls__Password"
    }
  } : {}

  # Construct from reviewed resources and fixed role aliases, never arbitrary
  # connection-string or environment-variable input.
  db_app_flags = local.db_app_create ? merge(local.health_app_flags, local.dns_app_flags, {
    HostRuntime__Profile = "Administration"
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
  }, local.db_tls_enabled ? {
    ASPNETCORE_HTTP_PORTS = ""
    BackendTls__Mode      = "ExplicitPfx"
    BackendTls__Host      = "application.internal"
  } : {}, local.email_template_flags) : {}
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
    precondition {
      condition = !local.db_tls_requested ? true : length(setintersection(
        toset([lower(var.database_application.tls.pfx_secret_name), lower(var.database_application.tls.password_secret_name)]),
        toset([for name in values(var.runtime_secret_names) : lower(name)])
      )) == 0
      error_message = "Backend TLS secrets must not overlap runtime DKIM, SMTP or key-ring certificate secret names."
    }
  }
}

resource "azurerm_user_assigned_identity" "backend_tls" {
  count               = local.db_tls_enabled ? 1 : 0
  name                = "${var.prefix}-backend-tls"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
  depends_on          = [terraform_data.db_app_gate]
}

resource "azurerm_role_assignment" "backend_tls" {
  for_each             = local.db_tls_refs
  scope                = "${azurerm_key_vault.this[0].id}/secrets/${each.value.name}"
  role_definition_name = "Key Vault Secrets User"
  principal_id         = azurerm_user_assigned_identity.backend_tls[0].principal_id
  principal_type       = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_container_app" "database" {
  count                        = local.db_app_create ? 1 : 0
  name                         = local.runtime_app_names["administration"]
  resource_group_name          = azurerm_resource_group.this.name
  container_app_environment_id = azurerm_container_app_environment.internal[0].id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"

  identity {
    type = "UserAssigned"
    identity_ids = concat([
      azurerm_user_assigned_identity.workload["pull"].id,
      azurerm_user_assigned_identity.database["Postgres"].id,
      azurerm_user_assigned_identity.database["PostgresTenant"].id,
      azurerm_user_assigned_identity.data_protection[0].id
    ], local.db_tls_enabled ? [azurerm_user_assigned_identity.backend_tls[0].id] : [], local.dns_create ? [
      azurerm_user_assigned_identity.dns_provisioning[0].id,
      azurerm_user_assigned_identity.database["PostgresDnsProvisioning"].id
    ] : [])
  }

  registry {
    server   = azurerm_container_registry.this[0].login_server
    identity = azurerm_user_assigned_identity.workload["pull"].id
  }

  dynamic "secret" {
    for_each = local.db_tls_refs
    content {
      name                = secret.key
      identity            = azurerm_user_assigned_identity.backend_tls[0].id
      key_vault_secret_id = "https://${var.vault.name}.vault.azure.net/secrets/${secret.value.name}/${secret.value.version}"
    }
  }

  dynamic "ingress" {
    for_each = local.db_tls_enabled ? [1] : []
    content {
      external_enabled = false
      transport        = "tcp"
      target_port      = 8443
      exposed_port     = local.runtime_tcp_ports["administration"]
      traffic_weight {
        latest_revision = true
        percentage      = 100
      }
    }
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

      dynamic "env" {
        for_each = local.db_tls_refs
        content {
          name        = env.value.env
          secret_name = env.key
        }
      }

      startup_probe {
        transport               = local.db_tls_enabled ? "HTTPS" : "HTTP"
        port                    = local.db_tls_enabled ? 8443 : 8080
        path                    = "/api/health"
        interval_seconds        = 5
        timeout                 = 3
        failure_count_threshold = 24
      }

      liveness_probe {
        transport               = local.db_tls_enabled ? "HTTPS" : "HTTP"
        port                    = local.db_tls_enabled ? 8443 : 8080
        path                    = "/api/health"
        interval_seconds        = 10
        timeout                 = 3
        failure_count_threshold = 3
      }

      readiness_probe {
        transport               = local.db_tls_enabled ? "HTTPS" : "HTTP"
        port                    = local.db_tls_enabled ? 8443 : 8080
        path                    = "/api/ready"
        interval_seconds        = 10
        timeout                 = 5
        failure_count_threshold = 3
      }
    }
  }

  # Optional environment-internal TCP passes TLS to Kestrel. No public/email routes.
  # Without TLS configuration the app still has no ingress.
  tags = local.tags
  depends_on = [
    terraform_data.db_app_gate,
    terraform_data.runtime_image_gate,
    azurerm_role_assignment.backend_tls,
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
