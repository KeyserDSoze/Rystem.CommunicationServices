# One deterministic name/port contract for all independently selected apps.
locals {
  runtime_name_specs = {
    health            = { limit = 23, suffix = "health" }
    administration    = { limit = 23, suffix = "dbcheck" }
    admin-portal      = { limit = 23, suffix = "portal" }
    email-api         = { limit = 23, suffix = "emailapi" }
    email-edge        = { limit = 20, suffix = "email-edge" }
    dispatch          = { limit = 19, suffix = "dispatch" }
    dns-refresh       = { limit = 19, suffix = "dns-refresh" }
    retention         = { limit = 19, suffix = "retention" }
    metrics-collector = { limit = 23, suffix = "metrics" }
  }
  runtime_app_names = {
    for profile, spec in local.runtime_name_specs :
    profile => "${trim(substr(var.prefix, 0, spec.limit), "-")}-${spec.suffix}"
  }
  runtime_tcp_ports = {
    administration    = 8443
    admin-portal      = 9443
    email-api         = 10443
    email-edge        = 11443
    metrics-collector = 4318
  }
  runtime_requested_images = merge(
    { for profile, digest in {
      health            = var.health_application_digest
      administration    = var.database_application == null ? null : var.database_application.image_digest
      admin-portal      = var.admin_portal == null ? null : var.admin_portal.image_digest
      email-api         = var.email_api_application == null ? null : var.email_api_application.image_digest
      email-edge        = var.email_edge == null ? null : var.email_edge.image_digest
      metrics-collector = var.metrics_collector == null ? null : var.metrics_collector.image_digest
    } : profile => digest if digest != null },
    { for profile, settings in var.email_worker_applications : profile => settings.image_digest if contains(keys(local.worker_profiles), profile) }
  )
  runtime_image_repositories = {
    for profile in keys(local.runtime_name_specs) : profile => (
      profile == "admin-portal" ? "rystem/admin-portal" :
      profile == "email-edge" ? "rystem/email-edge" :
      profile == "metrics-collector" ? "rystem/metrics-collector" : "rystem/application"
    )
  }
  runtime_review_ports = {
    for profile in keys(local.runtime_requested_images) : profile => (
      profile == "administration" && !local.db_tls_requested ? null : lookup(local.runtime_tcp_ports, profile, null)
    )
  }
}

resource "terraform_data" "runtime_image_gate" {
  for_each = local.runtime_requested_images
  lifecycle {
    precondition {
      condition     = each.value != "sha256:0000000000000000000000000000000000000000000000000000000000000000"
      error_message = "A zero digest is not a reviewed immutable workload image."
    }
  }
}

# Review requested configuration only; no claim that any image exists,
# infrastructure was applied, or endpoints are reachable.
output "runtime_workload_inventory" {
  value = {
    review_only = true
    workloads = {
      for profile, digest in local.runtime_requested_images : profile => {
        app_name   = local.runtime_app_names[profile]
        repository = local.runtime_image_repositories[profile]
        digest     = digest
        tcp_port   = local.runtime_review_ports[profile]
        visibility = local.runtime_review_ports[profile] == null ? "none" : (
          (profile == "admin-portal" && contains(var.private_edge_access, "admin")) ||
          (profile == "email-edge" && contains(var.private_edge_access, "email"))
        ) ? "vnet" : "environment"
      }
    }
  }
}
