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

output "user_url" {
  description = "Public settings page of mail users. Null before the release with mail."
  value       = local.mail_release ? "https://${local.user_host}" : null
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

output "mail_server" {
  description = "The mail server and what its names have to point to. Null without mail_server."
  value = !local.mail_server ? null : {
    vm_name         = azurerm_linux_virtual_machine.mail[0].name
    public_ip       = azurerm_public_ip.mail[0].ip_address
    private_ip      = local.mail_private_ip
    hostnames       = local.mail_names
    direct_delivery = local.mail_direct
  }
}

# Written onto the server by the installer; no value in it is secret.
output "mail_deployment" {
  sensitive = true
  value = !local.mail_release ? null : {
    "compose.yml"  = yamlencode(local.mail_compose)
    "unbound.conf" = local.mail_unbound
    "server.env"   = join("", [for key, value in local.mail_env : "${key}='${value}'\n"])
    "mail.sh"      = file("${path.module}/vm/mail.sh")
  }
}
