# Same names as tools/azure/prepare_sql_principals.py and deploy/database/roles (contract test).
locals {
  capabilities = {
    Postgres                        = "rystem_auth"
    PostgresTenant                  = "rystem_tenant"
    PostgresApiKeyIngress           = "rystem_api_key_ingress"
    PostgresApiKeyAuthentication    = "rystem_api_key_auth"
    PostgresApiKeySendAuthorization = "rystem_api_key_send"
    PostgresEmailOutbox             = "rystem_outbox_enqueue"
    PostgresOutboxStatus            = "rystem_outbox_status"
    PostgresDnsWorker               = "rystem_dns_worker"
    PostgresOutboxRetention         = "rystem_outbox_retention"
    PostgresOutboxWorker            = "rystem_outbox_worker"
    PostgresDkimSigning             = "rystem_signing"
    PostgresFeedbackCorrelation     = "rystem_feedback_correlation"
    PostgresRecipientBounce         = "rystem_bounce_feedback"
    PostgresDnsProvisioning         = "rystem_dns_provisioning"
    PostgresMx                      = "rystem_mx"
    PostgresDelivery                = "rystem_delivery"
    PostgresMailAccess              = "rystem_mail_access"
    PostgresMailAuth                = "rystem_mail_auth"
    PostgresMailSubmit              = "rystem_mail_submit"
    PostgresMailMaintenance         = "rystem_mail_maintenance"
    PostgresMailUser                = "rystem_mail_user"
  }

  # owner: schema owner, used only by the database jobs; admin: database administrator,
  # used only to map principals; seed: creates the runtime secrets.
  job_identities = ["pull", "owner", "admin", "seed"]
}

resource "azurerm_user_assigned_identity" "job" {
  for_each            = toset(local.job_identities)
  name                = "${var.name}-${each.key}"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

# All capability roles get an identity, so deploy/database/provision.sh applies unchanged.
# An identity that no app uses cannot be used by anyone.
resource "azurerm_user_assigned_identity" "capability" {
  for_each            = local.capabilities
  name                = "${var.name}-${replace(trimprefix(each.value, "rystem_"), "_", "-")}"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

# One vault reader per workload that reads secrets, and the portal's key ring identity.
resource "azurerm_user_assigned_identity" "secrets" {
  for_each            = toset(concat(["portal", "api", "dispatch", "keyring"], local.mail_server ? ["user"] : []))
  name                = "${var.name}-${each.key}-secrets"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_role_assignment" "pull" {
  scope                            = azurerm_container_registry.this.id
  role_definition_name             = "AcrPull"
  principal_id                     = azurerm_user_assigned_identity.job["pull"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "seed" {
  scope                            = azurerm_key_vault.this.id
  role_definition_name             = "Key Vault Secrets Officer"
  principal_id                     = azurerm_user_assigned_identity.job["seed"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

# Scoped to one secret, so it is created after the installer has written that secret.
resource "azurerm_role_assignment" "initial_password" {
  count                            = var.images == null ? 0 : 1
  scope                            = "${azurerm_key_vault.this.id}/secrets/initial-admin-password"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.job["owner"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "keyring_blob" {
  scope                            = azurerm_storage_container.data_protection.id
  role_definition_name             = "Storage Blob Data Contributor"
  principal_id                     = azurerm_user_assigned_identity.secrets["keyring"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "keyring_key" {
  scope                            = "${azurerm_key_vault.this.id}/keys/data-protection"
  role_definition_name             = "Key Vault Crypto Service Encryption User"
  principal_id                     = azurerm_user_assigned_identity.secrets["keyring"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
  depends_on                       = [azurerm_resource_group_template_deployment.data_protection_key]
}
