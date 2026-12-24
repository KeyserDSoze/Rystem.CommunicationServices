variable "email_edge" {
  description = "Optional environment-only email edge acceptance workload with reviewed deployment-bound image."
  type = object({
    image_digest = string
    host         = string
    tls_secrets  = map(object({ name = string, version = string }))
  })
  default = null

  validation {
    condition = var.email_edge == null ? true : (
      can(regex("^sha256:[0-9a-f]{64}$", var.email_edge.image_digest)) &&
      length(var.email_edge.host) <= 253 &&
      length(split(".", var.email_edge.host)) >= 2 &&
      alltrue([for label in split(".", var.email_edge.host) : can(regex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", label))]) &&
      can(regex("[a-z]", element(reverse(split(".", var.email_edge.host)), 0))) &&
      !contains(["application.internal","email-api.internal"],var.email_edge.host) &&
      toset(keys(var.email_edge.tls_secrets)) == toset(["edge-crt", "edge-key", "upstream-ca"]) &&
      alltrue([for item in values(var.email_edge.tls_secrets) : can(regex("^[A-Za-z0-9-]{1,127}$", item.name)) && (can(regex("^[0-9a-f]{32}$", item.version)) && item.version != "00000000000000000000000000000000")]) &&
      length(distinct([for item in values(var.email_edge.tls_secrets) : lower(item.name)])) == 3
    )
    error_message = "Use a reviewed digest, canonical distinct DNS host and exactly three distinct pinned TLS secret references."
  }
}

locals {
  email_edge_enabled = var.email_edge != null
  email_edge_create  = local.email_edge_enabled && local.email_api_create
  email_edge_refs    = local.email_edge_create ? var.email_edge.tls_secrets : {}
}

resource "terraform_data" "email_edge_gate" {
  count = local.email_edge_enabled ? 1 : 0
  lifecycle {
    precondition {
      condition     = local.email_api_create
      error_message = "Email edge acceptance requires the isolated email API workload."
    }
    precondition {
      condition = length(setintersection(
        toset([for item in values(var.email_edge.tls_secrets) : lower(item.name)]),
        toset(concat([for item in values(local.db_tls_refs) : lower(item.name)], [for item in values(local.portal_refs) : lower(item.name)], [for item in values(local.email_api_refs) : lower(item.name)], [for name in values(var.runtime_secret_names) : lower(name)]))
      )) == 0
      error_message = "Email edge certificate secrets must be separate from all other runtime certificate/secret names."
    }
    precondition {
      condition     = var.admin_portal == null ? true : var.email_edge.host != var.admin_portal.host
      error_message = "Email and administrative origins must remain distinct."
    }
  }
}

resource "azurerm_user_assigned_identity" "email_edge_tls" {
  count               = local.email_edge_create ? 1 : 0
  name                = "${var.prefix}-email-edge-tls"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
  depends_on          = [terraform_data.email_edge_gate]
}

resource "azurerm_role_assignment" "email_edge_tls" {
  for_each                         = local.email_edge_refs
  scope                            = "${azurerm_key_vault.this[0].id}/secrets/${each.value.name}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.email_edge_tls[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_container_app" "email_edge" {
  count                        = local.email_edge_create ? 1 : 0
  name                         = local.runtime_app_names["email-edge"]
  resource_group_name          = azurerm_resource_group.this.name
  container_app_environment_id = azurerm_container_app_environment.internal[0].id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.workload["pull"].id, azurerm_user_assigned_identity.email_edge_tls[0].id]
  }

  registry {
    server   = azurerm_container_registry.this[0].login_server
    identity = azurerm_user_assigned_identity.workload["pull"].id
  }

  dynamic "secret" {
    for_each = local.email_edge_refs
    content {
      name                = secret.key
      identity            = azurerm_user_assigned_identity.email_edge_tls[0].id
      key_vault_secret_id = "https://${var.vault.name}.vault.azure.net/secrets/${secret.value.name}/${secret.value.version}"
    }
  }

  ingress {
    external_enabled = contains(var.private_edge_access, "email")
    transport        = "tcp"
    target_port      = 8443
    exposed_port     = local.runtime_tcp_ports["email-edge"]
    traffic_weight {
      latest_revision = true
      percentage      = 100
    }
  }

  template {
    min_replicas = 1
    max_replicas = 1

    volume {
      name         = "email-edge-tls"
      storage_type = "Secret"

      # Mount exactly the three app-level TLS secrets by their native names.
      # No per-secret path mapping is needed.
    }

    container {
      name   = "email-edge"
      image  = "${azurerm_container_registry.this[0].login_server}/rystem/email-edge@${var.email_edge.image_digest}"
      cpu    = 0.25
      memory = "0.5Gi"

      volume_mounts {
        name = "email-edge-tls"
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
    terraform_data.email_edge_gate,
    terraform_data.runtime_image_gate,
    terraform_data.private_edge_access_gate,
    azurerm_container_app.email_api,
    azurerm_role_assignment.registry_pull,
    azurerm_role_assignment.email_edge_tls,
    azurerm_private_endpoint.vault,
    azurerm_private_dns_zone_virtual_network_link.vault
  ]
}

output "email_edge_acceptance" {
  value = local.email_edge_create ? {
    app_name = azurerm_container_app.email_edge[0].name
    host     = var.email_edge.host
    port     = 11443
    upstream = azurerm_container_app.email_api[0].name
  } : null
}
