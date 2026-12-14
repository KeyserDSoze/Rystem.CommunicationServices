variable "artifact_container_name" {
  description = "Optional dedicated private container for existing immutable artifact adapter."
  type        = string
  default     = null

  validation {
    condition = var.artifact_container_name == null ? true : (
      can(regex("^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$", var.artifact_container_name)) &&
      !strcontains(var.artifact_container_name, "--")
    )
    error_message = "Use an explicit valid non-system Azure container name."
  }
}

resource "azurerm_user_assigned_identity" "artifact" {
  count               = var.artifact_container_name == null ? 0 : 1
  name                = "${var.prefix}-artifact-identity"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags

  lifecycle {
    precondition {
      condition     = var.blob_storage != null
      error_message = "The artifact identity requires the private Blob account."
    }
  }
}

resource "azurerm_storage_container" "artifact" {
  count                 = var.artifact_container_name != null && var.blob_storage != null ? 1 : 0
  name                  = var.artifact_container_name
  storage_account_id    = azurerm_storage_account.blob[0].id
  container_access_type = "private"

  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_role_definition" "artifact" {
  count       = var.artifact_container_name != null && var.blob_storage != null ? 1 : 0
  name        = "${var.prefix}-artifact-read-write"
  scope       = azurerm_resource_group.this.id
  description = "Read and write opaque artifacts, without delete, container administration or key delegation."

  permissions {
    actions = []
    data_actions = [
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read",
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write"
    ]
  }

  assignable_scopes = [azurerm_resource_group.this.id]
}

resource "azurerm_role_assignment" "artifact" {
  count                            = var.artifact_container_name != null && var.blob_storage != null ? 1 : 0
  scope                            = azurerm_storage_container.artifact[0].resource_manager_id
  role_definition_id               = azurerm_role_definition.artifact[0].role_definition_resource_id
  principal_id                     = azurerm_user_assigned_identity.artifact[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

output "artifact_storage_configuration" {
  value = var.artifact_container_name != null && var.blob_storage != null ? {
    account   = azurerm_storage_account.blob[0].name
    container = azurerm_storage_container.artifact[0].name
    client_id = azurerm_user_assigned_identity.artifact[0].client_id
  } : null
}
