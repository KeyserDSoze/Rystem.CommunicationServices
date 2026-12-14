variable "runtime_secret_names" {
  description = "Explicit existing Key Vault secret names mapped to the three supported runtime slots. No values or versions are stored here."
  type        = map(string)
  default     = {}

  validation {
    condition = alltrue([for slot, name in var.runtime_secret_names :
      contains(["DkimWrappingKey", "SmtpPassword", "DataProtectionCertificatePassword"], slot) &&
      can(regex("^[A-Za-z0-9-]{1,127}$", name))
    ]) && length(distinct([for name in values(var.runtime_secret_names) : lower(name)])) == length(var.runtime_secret_names)
    error_message = "Use unique secret names and only the three supported runtime slots."
  }
}

resource "azurerm_user_assigned_identity" "secret_reader" {
  count               = length(var.runtime_secret_names) == 0 ? 0 : 1
  name                = "${var.prefix}-secret-reader"
  resource_group_name = azurerm_resource_group.this.name
  location            = azurerm_resource_group.this.location
  tags                = local.tags

  lifecycle {
    precondition {
      condition     = var.vault != null
      error_message = "Runtime secret access requires the private vault."
    }
  }
}

resource "azurerm_role_assignment" "runtime_secret" {
  for_each                         = var.vault != null ? var.runtime_secret_names : {}
  scope                            = "${azurerm_key_vault.this[0].id}/secrets/${each.value}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.secret_reader[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

output "runtime_secret_reader_client_id" {
  value = try(azurerm_user_assigned_identity.secret_reader[0].client_id, null)
}

output "runtime_secret_reader_identity_id" {
  value = try(azurerm_user_assigned_identity.secret_reader[0].id, null)
}
