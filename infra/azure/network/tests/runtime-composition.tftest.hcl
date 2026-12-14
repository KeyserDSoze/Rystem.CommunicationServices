mock_provider "azurerm" {}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
  enable_workload_identities         = true
  enable_container_apps_environment = true
  registry_name                    = "rystemlabregistry"
  postgres = {
    name             = "rystem-lab-postgres"
    tenant_id        = "22222222-2222-4222-8222-222222222222"
    admin_group_id   = "33333333-3333-4333-8333-333333333333"
    admin_group_name = "Synthetic DB operators"
    sku_name         = "GP_Standard_D2ds_v5"
    storage_mb       = 65536
  }
  vault = {
    name              = "rystem-lab-vault"
    tenant_id         = "22222222-2222-4222-8222-222222222222"
    operator_group_id = "44444444-4444-4444-8444-444444444444"
  }
  blob_storage = {
    name        = "rystemlabstorage"
    replication = "ZRS"
  }
  monitoring = { daily_quota_gb = 1 }
  database_capabilities = ["Postgres", "PostgresTenant", "PostgresApiKeyIngress", "PostgresApiKeyAuthentication", "PostgresApiKeySendAuthorization", "PostgresEmailOutbox", "PostgresOutboxStatus", "PostgresDnsWorker", "PostgresOutboxRetention", "PostgresOutboxWorker", "PostgresDkimSigning", "PostgresFeedbackCorrelation", "PostgresRecipientBounce"]
  runtime_secret_names = {
    DkimWrappingKey = "synthetic-dkim"
    SmtpPassword = "synthetic-smtp"
    DataProtectionCertificatePassword = "synthetic-dp"
  }
  artifact_container_name = "opaque-artifacts"
  health_application_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  shared_data_protection = {
    container_name   = "private-keys"
    application_name = "rystem-synthetic"
    key_name         = "wrapping-key"
    key_version      = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  }
  database_application = {
    image_digest   = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
    dns_resolver   = "10.42.3.4"
    require_dns_ad = true
  }
}

run "all_optional_runtime_foundations" {
  command = plan

  assert {
    condition     = length(azurerm_user_assigned_identity.database) == 13 && length(azurerm_user_assigned_identity.secret_reader) == 1 && length(azurerm_user_assigned_identity.artifact) == 1
    error_message = "Database, artifact and secret identities must remain independently provisioned."
  }

  assert {
    condition = length(distinct(concat(
      [for identity in azurerm_user_assigned_identity.database : identity.name],
      [for identity in azurerm_user_assigned_identity.workload : identity.name],
      [azurerm_user_assigned_identity.secret_reader[0].name, azurerm_user_assigned_identity.artifact[0].name, azurerm_user_assigned_identity.data_protection[0].name]
    ))) == 18
    error_message = "Every identity name must be distinct."
  }

  assert {
    condition     = length(azurerm_role_assignment.runtime_secret) == 3 && length(azurerm_role_assignment.artifact) == 1 && length(azurerm_role_assignment.registry_pull) == 1 && length(azurerm_role_assignment.vault_operator) == 1
    error_message = "All grants must remain explicit and separated."
  }

  assert {
    condition     = length(azurerm_container_app.health) == 1 && length(one(azurerm_container_app.health[0].identity).identity_ids) == 1 && length(azurerm_container_app.health[0].ingress) == 0
    error_message = "Even with all data services selected, the acceptance app must retain only its pull identity and no ingress."
  }

  assert {
    condition = alltrue([for setting in one(one(azurerm_container_app.health[0].template).container).env :
      !startswith(setting.name,"ConnectionStrings") &&
      !startswith(setting.name,"DatabaseAuthentication") &&
      !startswith(setting.name,"ArtifactStorage") &&
      !startswith(setting.name,"KeyVaultSecrets__References") &&
      !startswith(setting.name,"DataProtection__")
    ])
    error_message = "Provisioning identities must not automatically activate data access."
  }

  assert {
    condition     = length(azurerm_container_app.database) == 1 && length(one(azurerm_container_app.database[0].identity).identity_ids) == 4 && length(azurerm_container_app.database[0].ingress) == 0
    error_message = "Database acceptance workload uses only four required identities and no ingress."
  }

  assert {
    condition     = azurerm_storage_container.data_protection[0].name != azurerm_storage_container.artifact[0].name && length(azurerm_role_assignment.data_protection_blob) == 1 && length(azurerm_role_assignment.data_protection_key) == 1
    error_message = "Key ring and artifact access remain separate."
  }

  assert {
    condition     = local.db_app_flags["EmailPublicApi__Enabled"] == "false" && local.db_app_flags["EmailDkim__Enabled"] == "false" && local.db_app_flags["Telemetry__MetricsEnabled"] == "false" && local.db_app_flags["KeyVaultSecrets__Mode"] == "Disabled"
    error_message = "Selecting all foundations never automatically enables dispatch, secret loading or telemetry."
  }

  assert {
    condition     = !azurerm_storage_account.blob[0].public_network_access_enabled && !azurerm_storage_account.blob[0].shared_access_key_enabled && !azurerm_key_vault.this[0].public_network_access_enabled && !azurerm_postgresql_flexible_server.this[0].public_network_access_enabled && !azurerm_container_registry.this[0].public_network_access_enabled
    error_message = "All backing services remain private."
  }
}
