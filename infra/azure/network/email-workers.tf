variable "email_worker_applications" {
  description = "Explicit worker activation. Empty map deploys no workers. Use only a reviewed disposable acceptance database until validated."
  type = map(object({
    image_digest = string
    dns_resolver = string
    activate     = bool
  }))
  default = {}
  validation {
    condition = alltrue([for profile,settings in var.email_worker_applications :
      contains(["dispatch","dns-refresh","retention"],profile) &&
      settings.activate &&
      can(regex("^sha256:[0-9a-f]{64}$",settings.image_digest)) &&
      try(cidrhost("${settings.dns_resolver}/32",0) == settings.dns_resolver && can(regex("^10\\.",settings.dns_resolver)),false)
    ])
    error_message = "Every selected worker must explicitly activate a known profile, reviewed image digest and trusted private IPv4 resolver."
  }
}

variable "dispatch_relay" {
  description = "Explicit approved SMTP submission and version-pinned DKIM/SMTP secret metadata. Never include a password or key value."
  type = object({
    host                 = string
    port                 = number
    tls                  = string
    username             = string
    dsn_return_path      = string
    wrapping_key_id      = string
    dkim_secret_version  = string
    smtp_secret_version  = string
  })
  default = null
  validation {
    condition = var.dispatch_relay == null ? true : (
      length(var.dispatch_relay.host) <= 253 &&
      length(split(".",var.dispatch_relay.host)) >= 2 &&
      alltrue([for label in split(".",var.dispatch_relay.host) : can(regex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$",label))]) &&
      can(regex("[a-z]",element(reverse(split(".",var.dispatch_relay.host)),0))) &&
      ((var.dispatch_relay.port == 587 && var.dispatch_relay.tls == "StartTls") || (var.dispatch_relay.port == 465 && var.dispatch_relay.tls == "ImplicitTls")) &&
      can(regex("^[!-~]{1,256}$",var.dispatch_relay.username)) &&
      length(var.dispatch_relay.dsn_return_path) <= 254 &&
      can(regex("^[!-~]+@[a-z0-9.-]+$",var.dispatch_relay.dsn_return_path)) &&
      can(regex("^[A-Za-z0-9._-]{1,64}$",var.dispatch_relay.wrapping_key_id)) &&
      alltrue([for version in [var.dispatch_relay.dkim_secret_version,var.dispatch_relay.smtp_secret_version] : (can(regex("^[0-9a-f]{32}$",version)) && version != "00000000000000000000000000000000")])
    )
    error_message = "Require reviewed canonical relay host, authenticated submission on 587/465 with matching TLS, return path, key ID and pinned secret versions."
  }
}

locals {
  worker_profiles = { dispatch = "Dispatch", dns-refresh = "DnsRefresh", retention = "Retention" }
  worker_required = {
    for profile in keys(var.email_worker_applications) : profile => toset(concat(
      ["Postgres","PostgresTenant"],lookup(local.email_candidate_profile_capabilities,profile,[])
    ))
  }
  dispatch_ready = var.dispatch_relay != null && var.vault != null && toset(keys(var.runtime_secret_names)) == toset(["DkimWrappingKey","SmtpPassword"])
  worker_ready = {
    for profile in keys(var.email_worker_applications) : profile => (
      local.health_app_ready && var.postgres != null &&
      contains(keys(local.worker_profiles),profile) &&
      length(setsubtract(local.worker_required[profile],var.database_capabilities)) == 0 &&
      (profile != "dispatch" || local.dispatch_ready)
    )
  }
  worker_create = {
    for profile,settings in var.email_worker_applications : profile => settings
    if local.worker_ready[profile] && settings.activate
  }
  dispatch_flags = contains(keys(local.worker_create),"dispatch") ? {
    EmailDkim__Enabled = "true"
    EmailDkim__WrappingKeyId = var.dispatch_relay.wrapping_key_id
    EmailSmtp__Host = var.dispatch_relay.host
    EmailSmtp__Port = tostring(var.dispatch_relay.port)
    EmailSmtp__Tls = var.dispatch_relay.tls
    EmailSmtp__Username = var.dispatch_relay.username
    EmailSmtp__DsnReturnPath = var.dispatch_relay.dsn_return_path
    KeyVaultSecrets__Mode = "VersionPinned"
    KeyVaultSecrets__VaultName = var.vault.name
    KeyVaultSecrets__ManagedIdentityClientId = azurerm_user_assigned_identity.secret_reader[0].client_id
    KeyVaultSecrets__References__DkimWrappingKey__Name = var.runtime_secret_names["DkimWrappingKey"]
    KeyVaultSecrets__References__DkimWrappingKey__Version = var.dispatch_relay.dkim_secret_version
    KeyVaultSecrets__References__SmtpPassword__Name = var.runtime_secret_names["SmtpPassword"]
    KeyVaultSecrets__References__SmtpPassword__Version = var.dispatch_relay.smtp_secret_version
  } : {}
  worker_flags = {
    for profile,settings in local.worker_create : profile => merge(local.health_app_flags,{
      HostRuntime__Profile = local.worker_profiles[profile]
      Administration__Enabled = "true"
      DatabaseAuthentication__Mode = "AzureManagedIdentity"
      EmailDns__ResolverAddress = settings.dns_resolver
      EmailDns__ResolverPort = "53"
      EmailDns__RequireAuthenticatedData = "true"
      EmailDns__AllowTestDomains = "false"
      EmailOutbox__DispatchEnabled = tostring(profile == "dispatch")
      EmailDns__RefreshEnabled = tostring(profile == "dns-refresh")
      EmailDns__RefreshDkim = tostring(profile == "dns-refresh")
      EmailOutbox__RetentionEnabled = tostring(profile == "retention")
    },{
      for capability in local.worker_required[profile] :
      "ConnectionStrings__${capability}" => "Host=${azurerm_postgresql_flexible_server.this[0].fqdn};Database=rystem;Username=${local.email_candidate_roles[capability]};Search Path=rystem;SSL Mode=VerifyFull"
    },{
      for capability in local.worker_required[profile] :
      "DatabaseAuthentication__ManagedIdentityClientIds__${capability}" => azurerm_user_assigned_identity.database[capability].client_id
    },profile == "dispatch" ? local.dispatch_flags : {},lookup(local.telemetry_flags,profile,{}))
  }
}

resource "terraform_data" "worker_gate" {
  for_each = var.email_worker_applications
  lifecycle {
    precondition {
      condition = local.worker_ready[each.key]
      error_message = "Worker needs private foundation and exact required database capabilities. Dispatch also requires exactly the DKIM and SMTP secret slots and explicit relay configuration."
    }
  }
}

resource "terraform_data" "dispatch_config_gate" {
  count = var.dispatch_relay == null ? 0 : 1
  lifecycle {
    precondition {
      condition = contains(keys(var.email_worker_applications),"dispatch")
      error_message = "Do not configure relay metadata without explicitly selecting dispatch."
    }
  }
}

resource "azurerm_container_app" "email_worker" {
  for_each = local.worker_create
  name = local.runtime_app_names[each.key]
  resource_group_name = azurerm_resource_group.this.name
  container_app_environment_id = azurerm_container_app_environment.internal[0].id
  revision_mode = "Single"
  workload_profile_name = "Consumption"

  identity {
    type = "UserAssigned"
    identity_ids = concat(
      [azurerm_user_assigned_identity.workload["pull"].id],
      [for capability in sort(tolist(local.worker_required[each.key])) : azurerm_user_assigned_identity.database[capability].id],
      each.key == "dispatch" ? [azurerm_user_assigned_identity.secret_reader[0].id] : [],
      contains(keys(local.metrics_publisher_refs),each.key) ? [azurerm_user_assigned_identity.metrics_publisher[each.key].id] : []
    )
  }
  registry {
    server = azurerm_container_registry.this[0].login_server
    identity = azurerm_user_assigned_identity.workload["pull"].id
  }
  dynamic "secret" {
    for_each = try(local.metrics_publisher_refs[each.key],{})
    content {
      name = secret.key
      identity = azurerm_user_assigned_identity.metrics_publisher[each.key].id
      key_vault_secret_id = "https://${var.vault.name}.vault.azure.net/secrets/${secret.value.name}/${secret.value.version}"
    }
  }
  template {
    min_replicas = 1
    max_replicas = 1
    container {
      name = "application"
      image = "${azurerm_container_registry.this[0].login_server}/rystem/application@${each.value.image_digest}"
      cpu = 0.5
      memory = "1Gi"
      dynamic "env" {
        for_each = local.worker_flags[each.key]
        content {
          name = env.key
          value = env.value
        }
      }
      dynamic "env" {
        for_each = try(local.metrics_publisher_refs[each.key],{})
        content {
          name = env.value.env
          secret_name = env.key
        }
      }
      startup_probe {
        transport = "HTTP"
        port = 8080
        path = "/api/health"
        interval_seconds = 5
        timeout = 3
        failure_count_threshold = 24
      }
      liveness_probe {
        transport = "HTTP"
        port = 8080
        path = "/api/health"
        interval_seconds = 10
        timeout = 3
        failure_count_threshold = 3
      }
      readiness_probe {
        transport = "HTTP"
        port = 8080
        path = "/api/ready"
        interval_seconds = 10
        timeout = 5
        failure_count_threshold = 3
      }
    }
  }
  # No ingress. Actual startup activates the selected worker.
  tags = local.tags
  depends_on = [
    terraform_data.worker_gate,
    terraform_data.runtime_image_gate,
    terraform_data.telemetry_gate,
    terraform_data.metrics_publisher_gate,
    azurerm_role_assignment.metrics_publisher,
    terraform_data.dispatch_config_gate,
    azurerm_role_assignment.registry_pull,
    azurerm_role_assignment.runtime_secret,
    azurerm_private_endpoint.registry,
    azurerm_private_dns_zone_virtual_network_link.registry,
    azurerm_private_endpoint.vault,
    azurerm_private_dns_zone_virtual_network_link.vault,
    azurerm_postgresql_flexible_server_active_directory_administrator.group,
    azurerm_postgresql_flexible_server_database.application
  ]
}

output "email_worker_application_ids" {
  value = { for profile,app in azurerm_container_app.email_worker : profile => app.id }
}
