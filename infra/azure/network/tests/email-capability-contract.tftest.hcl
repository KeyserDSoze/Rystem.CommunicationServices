mock_provider "azurerm" {
  source          = "./tests/mocks"
  override_during = plan
}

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
  shared_data_protection = {
    container_name = "private-keys"
    application_name = "rystem-synthetic"
    key_name = "wrapping-key"
    key_version = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  }
}

run "default_no_contract" {
  command = plan
  assert {
    condition     = output.email_candidate_database_contract == null
    error_message = "Review contract requires explicit profiles."
  }
}

run "api_and_dispatch_review_only" {
  command = plan
  variables {
    email_candidate_profiles = ["api", "dispatch"]
  }
  override_resource {
    target = azurerm_postgresql_flexible_server.this[0]
    override_during = plan
    values = {
      id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.DBforPostgreSQL/flexibleServers/rystem-lab-postgres"
      fqdn = "rystem-lab-postgres.postgres.database.azure.com"
    }
  }
  assert {
    condition     = length(local.email_candidate_required) == 9 && output.email_candidate_database_contract.review_only
    error_message = "Only auth, tenant, five API capabilities and two dispatch capabilities."
  }
  assert {
    condition     = output.email_candidate_database_contract.identities["PostgresDkimSigning"].sql_role == "rystem_signing" && strcontains(output.email_candidate_database_contract.identities["PostgresEmailOutbox"].connection,"Username=rystem_outbox_enqueue;Search Path=rystem;SSL Mode=VerifyFull")
    error_message = "Fixed role aliases and verified TLS."
  }
  assert {
    condition     = alltrue([for value in values(output.email_candidate_database_contract.disabled_features) : value == "false"]) && length(azurerm_container_app.database) == 0
    error_message = "Review output cannot activate email or create a workload."
  }
}

run "reject_missing_dispatch_roles" {
  command = plan
  variables {
    email_candidate_profiles = ["dispatch"]
    database_capabilities = ["Postgres","PostgresTenant"]
  }
  expect_failures = [terraform_data.email_candidate_gate]
}

run "reject_unknown_profile" {
  command = plan
  variables {
    email_candidate_profiles = ["unknown"]
  }
  expect_failures = [var.email_candidate_profiles]
}
