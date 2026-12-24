variable "metrics_publisher_credentials" {
  description = "Optional per-profile versioned client credential references for the managed mTLS collector. No private key values in Terraform."
  type = map(object({
    pfx      = object({ name = string, version = string })
    password = object({ name = string, version = string })
  }))
  default = {}

  validation {
    condition = alltrue([for profile, refs in var.metrics_publisher_credentials :
      contains(["api","dispatch","dns-refresh","retention"],profile) &&
      alltrue([for item in [refs.pfx,refs.password] : can(regex("^[A-Za-z0-9-]{1,127}$",item.name)) &&
        can(regex("^[0-9a-f]{32}$",item.version)) && item.version != "00000000000000000000000000000000"]) &&
      lower(refs.pfx.name) != lower(refs.password.name)
    ])
    error_message = "Use known publisher profiles and distinct named, version-pinned PFX/password references."
  }
}

locals {
  requested_metrics_client_names = flatten([
    for refs in values(var.metrics_publisher_credentials) : [lower(refs.pfx.name),lower(refs.password.name)]
  ])
  other_runtime_secret_names = concat(
    [for item in values(local.db_tls_refs) : lower(item.name)],
    [for item in values(local.portal_refs) : lower(item.name)],
    [for item in values(local.email_api_refs) : lower(item.name)],
    [for item in values(local.email_edge_refs) : lower(item.name)],
    [for item in values(local.metrics_collector_refs) : lower(item.name)],
    [for name in values(var.runtime_secret_names) : lower(name)]
  )
  metrics_publisher_refs = {
    for profile, refs in var.metrics_publisher_credentials : profile => {
      metrics-client-pfx      = { name = refs.pfx.name, version = refs.pfx.version, env = "Telemetry__ClientPfxBase64" }
      metrics-client-password = { name = refs.password.name, version = refs.password.version, env = "Telemetry__ClientPfxPassword" }
    }
    if local.metrics_collector_create && local.metrics_mtls_requested && contains(local.telemetry_profiles,profile)
  }
  metrics_publisher_grants = merge({}, [
    for profile, refs in local.metrics_publisher_refs : {
      for slot, item in refs : "${profile}/${slot}" => merge(item,{ profile = profile })
    }
  ]...)
}

resource "terraform_data" "metrics_publisher_gate" {
  count = local.metrics_mtls_requested || length(var.metrics_publisher_credentials) > 0 ? 1 : 0
  lifecycle {
    precondition {
      condition = local.metrics_collector_create && local.metrics_mtls_requested
      error_message = "Publisher credentials require the explicitly configured managed mTLS collector."
    }
    precondition {
      # Not `==`: the empty telemetry set is set(dynamic) and never equals an empty set(string).
      condition = length(var.metrics_publisher_credentials) == length(local.telemetry_profiles) && alltrue([for profile in local.telemetry_profiles : contains(keys(var.metrics_publisher_credentials),profile)])
      error_message = "Exactly one distinct credential pair is required for every selected metrics publisher, with no extras."
    }
    precondition {
      condition = (
        length(distinct(local.requested_metrics_client_names)) == length(local.requested_metrics_client_names) &&
        length(setintersection(toset(local.requested_metrics_client_names),toset(local.other_runtime_secret_names))) == 0
      )
      error_message = "Publisher credential names must not overlap one another or any other runtime secret."
    }
  }
}

resource "azurerm_user_assigned_identity" "metrics_publisher" {
  for_each            = local.metrics_publisher_refs
  name                = "${var.prefix}-metrics-${each.key}-client"
  resource_group_name = azurerm_resource_group.this.name
  location            = azurerm_resource_group.this.location
  tags                = local.tags
  depends_on          = [terraform_data.metrics_publisher_gate]
}

resource "azurerm_role_assignment" "metrics_publisher" {
  for_each                         = local.metrics_publisher_grants
  scope                            = "${azurerm_key_vault.this[0].id}/secrets/${each.value.name}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.metrics_publisher[each.value.profile].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}
