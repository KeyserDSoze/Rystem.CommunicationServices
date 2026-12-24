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

run "default_absent" {
  command = plan
  assert {
    condition = length(azurerm_container_app.portal) == 0 && length(azurerm_user_assigned_identity.portal_tls) == 0
    error_message = "Portal must remain opt-in."
  }
}

run "isolated_portal" {
  command = plan
  variables {
    database_application = {
      image_digest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      dns_resolver = "10.42.3.4"
      require_dns_ad = true
      tls = {
        pfx_secret_name = "synthetic-backend-pfx"
        pfx_secret_version = "11111111111111111111111111111111"
        password_secret_name = "synthetic-backend-password"
        password_secret_version = "22222222222222222222222222222222"
      }
    }
    admin_portal = {
      image_digest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      host = "admin.example.org"
      tls_secrets = {
        edge-crt = { name = "synthetic-edge-crt", version = "33333333333333333333333333333333" }
        edge-key = { name = "synthetic-edge-key", version = "44444444444444444444444444444444" }
        upstream-ca = { name = "synthetic-upstream-ca", version = "55555555555555555555555555555555" }
      }
    }
  }
  assert {
    condition = !one(azurerm_container_app.portal[0].ingress).external_enabled && one(azurerm_container_app.portal[0].ingress).transport == "tcp" && one(azurerm_container_app.portal[0].ingress).exposed_port == 9443
    error_message = "Only environment-internal TCP acceptance."
  }
  assert {
    condition = length(one(azurerm_container_app.portal[0].identity).identity_ids) == 2 && length(azurerm_role_assignment.portal_tls) == 3
    error_message = "Portal gets only pull and separate TLS identities."
  }
  assert {
    condition = length(azurerm_container_app.portal[0].secret) == 3 && one(one(azurerm_container_app.portal[0].template).volume).storage_type == "Secret"
    error_message = "Three explicit secret file references."
  }
  assert {
    condition = length(one(one(azurerm_container_app.portal[0].template).container).env) == 0
    error_message = "No database, mail or secret environment values in portal."
  }
}

run "reject_missing_backend" {
  command = plan
  variables {
    admin_portal = {
      image_digest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      host = "admin.example.org"
      tls_secrets = {
        edge-crt = { name = "synthetic-edge-crt", version = "33333333333333333333333333333333" }
        edge-key = { name = "synthetic-edge-key", version = "44444444444444444444444444444444" }
        upstream-ca = { name = "synthetic-upstream-ca", version = "55555555555555555555555555555555" }
      }
    }
  }
  expect_failures = [terraform_data.portal_gate]
}
