variable "metrics_collector" {
  description = "Optional private metrics-only collector acceptance app; does not activate any publisher."
  type = object({
    image_digest = string
    tls_secrets  = map(object({ name = string, version = string }))
    client_ca    = optional(object({ name = string, version = string }))
  })
  default = null

  validation {
    condition = var.metrics_collector == null ? true : (
      can(regex("^sha256:[0-9a-f]{64}$", var.metrics_collector.image_digest)) &&
      toset(keys(var.metrics_collector.tls_secrets)) == toset(["server-crt","server-key"]) &&
      alltrue([for item in values(var.metrics_collector.tls_secrets) : can(regex("^[A-Za-z0-9-]{1,127}$",item.name)) && (can(regex("^[0-9a-f]{32}$",item.version)) && item.version != "00000000000000000000000000000000")]) &&
      length(distinct([for item in values(var.metrics_collector.tls_secrets) : lower(item.name)])) == 2 &&
      (var.metrics_collector.client_ca == null ? true : (
        can(regex("^[A-Za-z0-9-]{1,127}$",var.metrics_collector.client_ca.name)) &&
        (can(regex("^[0-9a-f]{32}$",var.metrics_collector.client_ca.version)) && var.metrics_collector.client_ca.version != "00000000000000000000000000000000") &&
        !contains([for item in values(var.metrics_collector.tls_secrets) : lower(item.name)],lower(var.metrics_collector.client_ca.name))
      ))
    )
    error_message = "Use a reviewed immutable collector digest and two distinct pinned TLS secret references."
  }
}

locals {
  metrics_collector_create = var.metrics_collector != null && local.health_app_ready && var.vault != null
  metrics_collector_name   = local.runtime_app_names["metrics-collector"]
  metrics_mtls_requested = var.metrics_collector == null ? false : var.metrics_collector.client_ca != null
  metrics_collector_refs = local.metrics_collector_create ? merge(var.metrics_collector.tls_secrets,
    local.metrics_mtls_requested ? { client-ca = var.metrics_collector.client_ca } : {}) : {}
}

resource "terraform_data" "metrics_collector_gate" {
  count = var.metrics_collector == null ? 0 : 1
  lifecycle {
    precondition {
      condition     = local.metrics_collector_create
      error_message = "Collector requires the private environment, registry, vault and workload identities."
    }
    precondition {
      condition = length(setintersection(
        toset([for item in values(local.metrics_collector_refs) : lower(item.name)]),
        toset(concat(
          [for item in values(local.db_tls_refs) : lower(item.name)],
          [for item in values(local.portal_refs) : lower(item.name)],
          [for item in values(local.email_api_refs) : lower(item.name)],
          [for item in values(local.email_edge_refs) : lower(item.name)],
          [for name in values(var.runtime_secret_names) : lower(name)]
        ))
      )) == 0
      error_message = "Collector TLS references must not overlap any other runtime secret names."
    }
  }
}

resource "azurerm_user_assigned_identity" "metrics_tls" {
  count               = local.metrics_collector_create ? 1 : 0
  name                = "${var.prefix}-metrics-tls"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
  depends_on          = [terraform_data.metrics_collector_gate]
}

resource "azurerm_role_assignment" "metrics_tls" {
  for_each                         = local.metrics_collector_refs
  scope                            = "${azurerm_key_vault.this[0].id}/secrets/${each.value.name}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.metrics_tls[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_container_app" "metrics" {
  count                        = local.metrics_collector_create ? 1 : 0
  name                         = local.metrics_collector_name
  resource_group_name          = azurerm_resource_group.this.name
  container_app_environment_id = azurerm_container_app_environment.internal[0].id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.workload["pull"].id, azurerm_user_assigned_identity.metrics_tls[0].id]
  }

  registry {
    server   = azurerm_container_registry.this[0].login_server
    identity = azurerm_user_assigned_identity.workload["pull"].id
  }

  dynamic "secret" {
    for_each = local.metrics_collector_refs
    content {
      name                = secret.key
      identity            = azurerm_user_assigned_identity.metrics_tls[0].id
      key_vault_secret_id = "https://${var.vault.name}.vault.azure.net/secrets/${secret.value.name}/${secret.value.version}"
    }
  }

  ingress {
    external_enabled = false
    transport        = "tcp"
    target_port      = 4318
    exposed_port     = local.runtime_tcp_ports["metrics-collector"]
    traffic_weight {
      latest_revision = true
      percentage      = 100
    }
  }

  template {
    min_replicas = 1
    max_replicas = 1

    volume {
      name         = "metrics-tls"
      storage_type = "Secret"
    }

    container {
      name   = "metrics"
      image  = "${azurerm_container_registry.this[0].login_server}/rystem/metrics-collector@${var.metrics_collector.image_digest}"
      cpu    = 0.25
      memory = "0.5Gi"

      volume_mounts {
        name = "metrics-tls"
        path = "/tls"
      }

      startup_probe {
        transport               = "TCP"
        port                    = 4318
        interval_seconds        = 5
        timeout                 = 3
        failure_count_threshold = 24
      }

      liveness_probe {
        transport               = "TCP"
        port                    = 4318
        interval_seconds        = 10
        timeout                 = 3
        failure_count_threshold = 3
      }

      readiness_probe {
        transport               = "TCP"
        port                    = 4318
        interval_seconds        = 5
        timeout                 = 3
        failure_count_threshold = 3
      }
    }
  }

  tags = local.tags
  depends_on = [
    terraform_data.metrics_collector_gate,
    terraform_data.runtime_image_gate,
    azurerm_role_assignment.registry_pull,
    azurerm_role_assignment.metrics_tls,
    azurerm_private_endpoint.registry,
    azurerm_private_dns_zone_virtual_network_link.registry,
    azurerm_private_endpoint.vault,
    azurerm_private_dns_zone_virtual_network_link.vault
  ]
}

output "metrics_collector_acceptance" {
  value = local.metrics_collector_create ? {
    app_name = azurerm_container_app.metrics[0].name
    endpoint = "https://${local.metrics_collector_name}:4318/v1/metrics"
    client_certificate_required = local.metrics_mtls_requested
  } : null
}
