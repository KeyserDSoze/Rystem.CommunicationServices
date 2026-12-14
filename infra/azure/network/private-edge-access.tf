variable "private_edge_access" {
  description = "Explicitly allow selected existing edges from the dedicated VNet via the internal ACA load balancer. Never creates a public endpoint."
  type        = set(string)
  default     = []

  validation {
    condition     = alltrue([for edge in var.private_edge_access : contains(["admin", "email"], edge)])
    error_message = "Select only the admin and/or email private edges."
  }
}

locals {
  private_edge_hosts = merge(
    local.portal_create && contains(var.private_edge_access, "admin") ? { admin = var.admin_portal.host } : {},
    local.email_edge_create && contains(var.private_edge_access, "email") ? { email = var.email_edge.host } : {}
  )
}

resource "terraform_data" "private_edge_access_gate" {
  count = length(var.private_edge_access) > 0 ? 1 : 0
  lifecycle {
    precondition {
      condition     = var.enable_container_apps_environment && toset(keys(local.private_edge_hosts)) == var.private_edge_access
      error_message = "Private VNet access requires the selected existing edge workloads and internal environment."
    }
    precondition {
      condition = alltrue([for host in values(local.private_edge_hosts) :
        !endswith(host, ".azurecontainerapps.io") && host != "azurecontainerapps.io" &&
        !startswith(host, "privatelink.") &&
        !contains(["application.internal", "email-api.internal"], host)
      ])
      error_message = "Use independently approved client DNS origins, not reserved backend or Azure service DNS namespaces."
    }
    precondition {
      condition = length(distinct(values(local.private_edge_hosts))) == length(local.private_edge_hosts) && alltrue(flatten([
        for a in values(local.private_edge_hosts) : [
          for b in values(local.private_edge_hosts) : a == b || !endswith(a, ".${b}")
        ]
      ]))
      error_message = "Client origins must be distinct and must not shadow one another's DNS zones."
    }
  }
}

# Exact hostname zones avoid taking over the entire operator-owned parent
# domain. The dedicated VNet must not already link a competing zone.
resource "azurerm_private_dns_zone" "edge_client" {
  for_each            = local.private_edge_hosts
  name                = each.value
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
  depends_on          = [terraform_data.private_edge_access_gate]
}

resource "azurerm_private_dns_zone_virtual_network_link" "edge_client" {
  for_each              = azurerm_private_dns_zone.edge_client
  name                  = "${var.prefix}-${each.key}-client-link"
  resource_group_name   = azurerm_resource_group.this.name
  private_dns_zone_name = each.value.name
  virtual_network_id    = azurerm_virtual_network.this.id
  registration_enabled  = false
  tags                  = local.tags
}

resource "azurerm_private_dns_a_record" "edge_client" {
  for_each            = azurerm_private_dns_zone.edge_client
  name                = "@"
  zone_name           = each.value.name
  resource_group_name = azurerm_resource_group.this.name
  ttl                 = 60
  records             = [azurerm_container_app_environment.internal[0].static_ip_address]
  tags                = local.tags
}

output "private_edge_client_urls" {
  description = "Configuration-only endpoints, not evidence of live connectivity."
  value = { for edge, host in local.private_edge_hosts : edge => "https://${host}:${edge == "admin" ? 9443 : 11443}" }
}
