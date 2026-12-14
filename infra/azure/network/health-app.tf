variable "health_application_digest" {
  description = "Optional reviewed sha256 digest for the application repository in the dedicated registry. Health-only workload, no ingress."
  type        = string
  default     = null

  validation {
    condition     = var.health_application_digest == null ? true : can(regex("^sha256:[0-9a-f]{64}$", var.health_application_digest))
    error_message = "Supply a reviewed immutable image digest, not a tag."
  }
}

locals {
  health_app_enabled = var.health_application_digest != null
  health_app_ready   = var.enable_container_apps_environment && var.registry_name != null && var.enable_workload_identities
  health_app_flags = {
    HostRuntime__Profile                  = "HealthOnly"
    ASPNETCORE_ENVIRONMENT                = "Production"
    DOTNET_ENVIRONMENT                    = "Production"
    ASPNETCORE_HTTP_PORTS                 = "8080"
    DOTNET_EnableDiagnostics             = "0"
    Administration__Enabled              = "false"
    Administration__InitializeOnly       = "false"
    Administration__AllowDevelopmentDefaults = "false"
    EmailPublicApi__Enabled               = "false"
    EmailDkim__Enabled                    = "false"
    EmailDns__RefreshEnabled              = "false"
    EmailOutbox__DispatchEnabled          = "false"
    EmailOutbox__RetentionEnabled         = "false"
    EmailDsn__IntakeEnabled               = "false"
    Telemetry__MetricsEnabled             = "false"
    KeyVaultSecrets__Mode                 = "Disabled"
  }
}

resource "terraform_data" "health_app_gate" {
  count = local.health_app_enabled ? 1 : 0
  lifecycle {
    precondition {
      condition     = local.health_app_ready
      error_message = "Health-only app requires the private environment, registry and pull identity."
    }
  }
}

resource "azurerm_container_app" "health" {
  count                        = local.health_app_enabled && local.health_app_ready ? 1 : 0
  name                         = local.runtime_app_names["health"]
  resource_group_name          = azurerm_resource_group.this.name
  container_app_environment_id = azurerm_container_app_environment.internal[0].id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.workload["pull"].id]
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
      image  = "${azurerm_container_registry.this[0].login_server}/rystem/application@${var.health_application_digest}"
      cpu    = 0.25
      memory = "0.5Gi"

      dynamic "env" {
        for_each = local.health_app_flags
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
        path                    = "/api/health"
        interval_seconds        = 5
        timeout                 = 3
        failure_count_threshold = 3
      }
    }
  }

  # No ingress, secrets, database or generic runtime identity.
  tags = local.tags
  depends_on = [
    terraform_data.health_app_gate,
    terraform_data.runtime_image_gate,
    azurerm_role_assignment.registry_pull,
    azurerm_private_endpoint.registry,
    azurerm_private_dns_zone_virtual_network_link.registry
  ]
}

output "health_application_id" {
  value = try(azurerm_container_app.health[0].id, null)
}
