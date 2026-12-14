locals {
  app_service_keyring_requested = var.app_service_health == null ? false : var.app_service_health.keyring_check != null
  app_service_keyring_suffix = local.app_service_keyring_requested ? var.app_service_health.keyring_check.suffix : ""
  app_service_keyring_container = "acceptance-${local.app_service_keyring_suffix}-keys"
  app_service_keyring_application = "acceptance-${local.app_service_keyring_suffix}-ring"
  app_service_keyring_key = "acceptance-${local.app_service_keyring_suffix}-wrap"
  app_service_keyring_names_distinct = (
    local.app_service_keyring_container != var.artifact_container_name &&
    (var.shared_data_protection == null ? true : (
      local.app_service_keyring_container != var.shared_data_protection.container_name &&
      lower(local.app_service_keyring_application) != lower(var.shared_data_protection.application_name) &&
      lower(local.app_service_keyring_key) != lower(var.shared_data_protection.key_name)
    ))
  )
  app_service_keyring_ready = var.blob_storage != null && var.vault != null && local.app_service_keyring_names_distinct && !local.app_service_database_requested
  app_service_keyring_create = local.app_service_health_create && local.app_service_keyring_requested
  app_service_keyring_settings = local.app_service_keyring_create ? {
    HostRuntime__Profile = "KeyRingCheck"
    HostRuntime__AcceptanceRing = local.app_service_keyring_suffix
    DataProtection__Mode = "AzureBlobKeyVault"
    DataProtection__ApplicationName = local.app_service_keyring_application
    DataProtection__Azure__Account = azurerm_storage_account.blob[0].name
    DataProtection__Azure__Container = azurerm_storage_container.app_service_keyring[0].name
    DataProtection__Azure__VaultName = azurerm_key_vault.this[0].name
    DataProtection__Azure__KeyName = local.app_service_keyring_key
    DataProtection__Azure__KeyVersion = var.app_service_health.keyring_check.key_version
    DataProtection__Azure__ManagedIdentityClientId = azurerm_user_assigned_identity.app_service_keyring[0].client_id
  } : {}
}

resource "azurerm_user_assigned_identity" "app_service_keyring" {
  count               = local.app_service_keyring_create ? 1 : 0
  name                = "${var.prefix}-appservice-keyring-check"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
  depends_on          = [terraform_data.app_service_health_gate]
}

# Disposable acceptance ring only: never store production key material here.
resource "azurerm_storage_container" "app_service_keyring" {
  count                 = local.app_service_keyring_create ? 1 : 0
  name                  = local.app_service_keyring_container
  storage_account_id    = azurerm_storage_account.blob[0].id
  container_access_type = "private"
  depends_on            = [terraform_data.app_service_health_gate]
}

resource "azurerm_role_definition" "app_service_keyring_blob" {
  count       = local.app_service_keyring_create ? 1 : 0
  name        = "${var.prefix}-appservice-keyring-check"
  scope       = azurerm_resource_group.this.id
  description = "Read and write only the dedicated acceptance ring container."
  permissions {
    actions = []
    data_actions = [
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read",
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write"
    ]
  }
  assignable_scopes = [azurerm_resource_group.this.id]
}

resource "azurerm_role_assignment" "app_service_keyring_blob" {
  count                            = local.app_service_keyring_create ? 1 : 0
  scope                            = azurerm_storage_container.app_service_keyring[0].id
  role_definition_id               = azurerm_role_definition.app_service_keyring_blob[0].role_definition_resource_id
  principal_id                     = azurerm_user_assigned_identity.app_service_keyring[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

# The operator provisions the dedicated RSA wrapping key independently.
resource "azurerm_role_assignment" "app_service_keyring_key" {
  count                            = local.app_service_keyring_create ? 1 : 0
  scope                            = "${azurerm_key_vault.this[0].id}/keys/${local.app_service_keyring_key}"
  role_definition_name             = "Key Vault Crypto Service Encryption User"
  principal_id                     = azurerm_user_assigned_identity.app_service_keyring[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}
