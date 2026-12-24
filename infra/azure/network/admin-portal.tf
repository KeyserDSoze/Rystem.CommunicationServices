variable "admin_portal" {
  description = "Optional environment-only private portal acceptance workload with reviewed deployment-bound image."
  type = object({
    image_digest = string
    host         = string
    tls_secrets  = map(object({ name = string, version = string }))
  })
  default = null

  validation {
    condition = var.admin_portal == null ? true : (
      can(regex("^sha256:[0-9a-f]{64}$", var.admin_portal.image_digest)) &&
      length(var.admin_portal.host) <= 253 &&
      length(split(".", var.admin_portal.host)) >= 2 &&
      alltrue([for label in split(".", var.admin_portal.host) : can(regex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", label))]) &&
      can(regex("[a-z]", element(reverse(split(".", var.admin_portal.host)), 0))) &&
      var.admin_portal.host != "application.internal" &&
      toset(keys(var.admin_portal.tls_secrets)) == toset(["edge-crt", "edge-key", "upstream-ca"]) &&
      alltrue([for item in values(var.admin_portal.tls_secrets) : can(regex("^[A-Za-z0-9-]{1,127}$", item.name)) && (can(regex("^[0-9a-f]{32}$", item.version)) && item.version != "00000000000000000000000000000000")]) &&
      length(distinct([for item in values(var.admin_portal.tls_secrets) : lower(item.name)])) == 3
    )
    error_message = "Use a reviewed digest, canonical distinct DNS host and exactly three distinct pinned TLS secret references."
  }
}

locals {
  portal_enabled = var.admin_portal != null
  portal_create  = local.portal_enabled && local.db_tls_enabled
  portal_refs    = local.portal_create ? var.admin_portal.tls_secrets : {}
}

resource "terraform_data" "portal_gate" {
  count = local.portal_enabled ? 1 : 0
  lifecycle {
    precondition {
      condition     = local.db_tls_enabled
      error_message = "Private portal acceptance requires the database workload with internal TCP TLS."
    }
    precondition {
      condition = length(setintersection(
        toset([for item in values(var.admin_portal.tls_secrets) : lower(item.name)]),
        toset(concat([for item in values(local.db_tls_refs) : lower(item.name)], [for name in values(var.runtime_secret_names) : lower(name)]))
      )) == 0
      error_message = "Portal certificate secrets must be separate from backend TLS and other runtime secrets."
    }
  }
}

resource "azurerm_user_assigned_identity" "portal_tls" {
  count               = local.portal_create ? 1 : 0
  name                = "${var.prefix}-portal-tls"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
  depends_on          = [terraform_data.portal_gate]
}

resource "azurerm_role_assignment" "portal_tls" {
  for_each                         = local.portal_refs
  scope                            = "${azurerm_key_vault.this[0].id}/secrets/${each.value.name}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.portal_tls[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_container_app" "portal" {
  count                        = local.portal_create ? 1 : 0
  name                         = local.runtime_app_names["admin-portal"]
  resource_group_name          = azurerm_resource_group.this.name
  container_app_environment_id = azurerm_container_app_environment.internal[0].id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.workload["pull"].id, azurerm_user_assigned_identity.portal_tls[0].id]
  }

  registry {
    server   = azurerm_container_registry.this[0].login_server
    identity = azurerm_user_assigned_identity.workload["pull"].id
  }

  dynamic "secret" {
    for_each = local.portal_refs
    content {
      name                = secret.key
      identity            = azurerm_user_assigned_identity.portal_tls[0].id
      key_vault_secret_id = "https://${var.vault.name}.vault.azure.net/secrets/${secret.value.name}/${secret.value.version}"
    }
  }

  ingress {
    external_enabled = contains(var.private_edge_access, "admin")
    transport        = "tcp"
    target_port      = 8443
    exposed_port     = local.runtime_tcp_ports["admin-portal"]
    traffic_weight {
      latest_revision = true
      percentage      = 100
    }
  }

  template {
    min_replicas = 1
    max_replicas = 1

    volume {
      name         = "portal-tls"
      storage_type = "Secret"

      # Mount exactly the three app-level TLS secrets by their native names.
      # No per-secret path mapping is needed.
    }

    container {
      name   = "portal"
      image  = "${azurerm_container_registry.this[0].login_server}/rystem/admin-portal@${var.admin_portal.image_digest}"
      cpu    = 0.25
      memory = "0.5Gi"

      volume_mounts {
        name = "portal-tls"
        path = "/tls"
      }

      startup_probe {
        transport               = "TCP"
        port                    = 8443
        interval_seconds        = 5
        timeout                 = 3
        failure_count_threshold = 24
      }

      liveness_probe {
        transport               = "TCP"
        port                    = 8443
        interval_seconds        = 10
        timeout                 = 3
        failure_count_threshold = 3
      }

      readiness_probe {
        transport               = "TCP"
        port                    = 8443
        interval_seconds        = 5
        timeout                 = 3
        failure_count_threshold = 3
      }
    }
  }

  tags = local.tags
  depends_on = [
    terraform_data.portal_gate,
    terraform_data.runtime_image_gate,
    terraform_data.private_edge_access_gate,
    azurerm_container_app.database,
    azurerm_role_assignment.registry_pull,
    azurerm_role_assignment.portal_tls,
    azurerm_private_endpoint.vault,
    azurerm_private_dns_zone_virtual_network_link.vault
  ]
}

output "admin_portal_acceptance" {
  value = local.portal_create ? {
    app_name = azurerm_container_app.portal[0].name
    host     = var.admin_portal.host
    port     = 9443
    upstream = azurerm_container_app.database[0].name
  } : null
}
