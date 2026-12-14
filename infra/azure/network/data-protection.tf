variable "shared_data_protection" {
  description = "Optional shared ring and existing independently provisioned RSA Key Vault key. No key material in Terraform."
  type = object({
    container_name   = string
    application_name = string
    key_name         = string
    key_version      = string
  })
  default = null

  validation {
    condition = var.shared_data_protection == null ? true : (
      can(regex("^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$", var.shared_data_protection.container_name)) &&
      !strcontains(var.shared_data_protection.container_name, "--") &&
      can(regex("^[a-zA-Z0-9][a-zA-Z0-9._-]{7,79}$", var.shared_data_protection.application_name)) &&
      can(regex("^[A-Za-z0-9-]{1,127}$", var.shared_data_protection.key_name)) &&
      can(regex("^[0-9a-f]{32}$", var.shared_data_protection.key_version))
    )
    error_message = "Supply a reviewed private ring container, application discriminator and explicit key name/version."
  }
}

locals {
  dp_enabled = var.shared_data_protection != null
  dp_ready   = var.blob_storage != null && var.vault != null
  dp_create  = local.dp_enabled && local.dp_ready
}

resource "terraform_data" "dp_gate" {
  count = local.dp_enabled ? 1 : 0
  lifecycle {
    precondition {
      condition     = local.dp_ready
      error_message = "Shared Data Protection requires the private Blob and Key Vault foundations."
    }
    precondition {
      condition     = var.shared_data_protection.container_name != var.artifact_container_name
      error_message = "Data Protection must never share the artifact container."
    }
  }
}

resource "azurerm_user_assigned_identity" "data_protection" {
  count               = local.dp_create ? 1 : 0
  name                = "${var.prefix}-data-protection"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
  depends_on          = [terraform_data.dp_gate]
}

resource "azurerm_storage_container" "data_protection" {
  count                 = local.dp_create ? 1 : 0
  name                  = var.shared_data_protection.container_name
  storage_account_id    = azurerm_storage_account.blob[0].id
  container_access_type = "private"

  lifecycle {
    prevent_destroy = true
  }
  depends_on = [terraform_data.dp_gate]
}

resource "azurerm_role_definition" "data_protection_blob" {
  count       = local.dp_create ? 1 : 0
  name        = "${var.prefix}-keyring-read-write"
  scope       = azurerm_resource_group.this.id
  description = "Read and update the dedicated Data Protection key-ring blob without delete or account management."

  permissions {
    actions = []
    data_actions = [
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read",
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write"
    ]
  }

  assignable_scopes = [azurerm_resource_group.this.id]
}

resource "azurerm_role_assignment" "data_protection_blob" {
  count                            = local.dp_create ? 1 : 0
  scope                            = azurerm_storage_container.data_protection[0].resource_manager_id
  role_definition_id               = azurerm_role_definition.data_protection_blob[0].role_definition_resource_id
  principal_id                     = azurerm_user_assigned_identity.data_protection[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "data_protection_key" {
  count                            = local.dp_create ? 1 : 0
  scope                            = "${azurerm_key_vault.this[0].id}/keys/${var.shared_data_protection.key_name}"
  role_definition_name             = "Key Vault Crypto Service Encryption User"
  principal_id                     = azurerm_user_assigned_identity.data_protection[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

output "shared_data_protection_configuration" {
  value = local.dp_create ? {
    application_name = var.shared_data_protection.application_name
    account          = azurerm_storage_account.blob[0].name
    container        = azurerm_storage_container.data_protection[0].name
    vault_name       = azurerm_key_vault.this[0].name
    key_name         = var.shared_data_protection.key_name
    key_version      = var.shared_data_protection.key_version
    client_id        = azurerm_user_assigned_identity.data_protection[0].client_id
  } : null
}
