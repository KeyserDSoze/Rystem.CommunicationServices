# Metadata only: derive the inventory from the same reference maps as the
# runtime resources. Never read a Key Vault secret or output its value.
locals {
  runtime_pinned_secret_inventory = merge(
    { for slot, item in local.db_tls_refs : "administration/${slot}" => { workload = "administration", slot = slot, name = item.name, version = item.version, identity = "${var.prefix}-backend-tls" } },
    { for slot, item in local.portal_refs : "admin-portal/${slot}" => { workload = "admin-portal", slot = slot, name = item.name, version = item.version, identity = "${var.prefix}-portal-tls" } },
    { for slot, item in local.email_api_refs : "email-api/${slot}" => { workload = "email-api", slot = slot, name = item.name, version = item.version, identity = "${var.prefix}-email-api-tls" } },
    { for slot, item in local.email_edge_refs : "email-edge/${slot}" => { workload = "email-edge", slot = slot, name = item.name, version = item.version, identity = "${var.prefix}-email-edge-tls" } },
    { for slot, item in local.metrics_collector_refs : "metrics-collector/${slot}" => { workload = "metrics-collector", slot = slot, name = item.name, version = item.version, identity = "${var.prefix}-metrics-tls" } },
    { for key, item in local.metrics_publisher_grants :
      "${item.profile == "api" ? "email-api" : item.profile}/${split("/",key)[1]}" => {
        workload = item.profile == "api" ? "email-api" : item.profile
        slot     = split("/",key)[1]
        name     = item.name
        version  = item.version
        identity = "${var.prefix}-metrics-${item.profile}-client"
      }
    },
    contains(keys(local.worker_create),"dispatch") ? {
      "dispatch/DkimWrappingKey" = { workload = "dispatch", slot = "DkimWrappingKey", name = var.runtime_secret_names["DkimWrappingKey"], version = var.dispatch_relay.dkim_secret_version, identity = "${var.prefix}-secret-reader" }
      "dispatch/SmtpPassword" = { workload = "dispatch", slot = "SmtpPassword", name = var.runtime_secret_names["SmtpPassword"], version = var.dispatch_relay.smtp_secret_version, identity = "${var.prefix}-secret-reader" }
    } : {}
  )
  runtime_unbound_secret_inventory = {
    for slot, name in var.runtime_secret_names : slot => {
      name = name
      identity = "${var.prefix}-secret-reader"
    } if !contains(keys(local.runtime_pinned_secret_inventory),"dispatch/${slot}")
  }
  runtime_inventory_secret_names = concat(
    [for item in values(local.runtime_pinned_secret_inventory) : lower(item.name)],
    [for item in values(local.runtime_unbound_secret_inventory) : lower(item.name)]
  )
}

output "runtime_secret_reference_inventory" {
  description = "Review-only metadata, not proof of actual versions, permissions, secret values or live deployment. Existing component gates enforce isolation."
  value = {
    review_only = true
    vault_name = var.vault == null ? null : var.vault.name
    pinned = local.runtime_pinned_secret_inventory
    unbound_grants = local.runtime_unbound_secret_inventory
    distinct_names = length(distinct(local.runtime_inventory_secret_names)) == length(local.runtime_inventory_secret_names)
  }
}
