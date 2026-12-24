output "resource_group_name" {
  value = azurerm_resource_group.this.name
}

output "registry" {
  value = {
    name         = azurerm_container_registry.this.name
    login_server = azurerm_container_registry.this.login_server
  }
}

output "vault_id" {
  value = azurerm_key_vault.this.id
}

# What the installer has applied so far; it passes these back on the next run.
output "deployment" {
  value = {
    images      = var.images
    app_release = var.app_release
  }
}

output "portal_url" {
  description = "Administration portal, reachable only from operator_ip_ranges."
  value       = "https://${local.portal_host}"
}

output "api_url" {
  description = "Public sending API."
  value       = "https://${local.api_host}"
}

output "api_custom_domain" {
  description = "Records the custom API name needs before its managed certificate can be bound."
  sensitive   = true
  value = var.api_hostname == null || var.app_release == null ? null : {
    app_name     = azurerm_container_app.app["api"].name
    environment  = azurerm_container_app_environment.this.name
    hostname     = var.api_hostname
    cname_target = local.api_platform_host
    txt_name     = "asuid.${var.api_hostname}"
    txt_value    = azurerm_container_app.app["api"].custom_domain_verification_id
  }
}
