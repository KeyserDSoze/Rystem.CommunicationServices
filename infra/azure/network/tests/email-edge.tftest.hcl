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
    condition = length(azurerm_container_app.email_edge) == 0 && length(azurerm_user_assigned_identity.email_edge_tls) == 0
    error_message = "Email edge must remain opt-in."
  }
}

run "private_email_edge" {
  command = plan
  variables {
    email_api_application = {
      image_digest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      dns_resolver = "10.42.3.4"
      pfx_secret_name = "synthetic-api-pfx"
      pfx_secret_version = "11111111111111111111111111111111"
      password_secret_name = "synthetic-api-password"
      password_secret_version = "22222222222222222222222222222222"
    }
    email_edge = {
      image_digest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      host = "mail.example.org"
      tls_secrets = {
        edge-crt = { name = "synthetic-mail-crt", version = "33333333333333333333333333333333" }
        edge-key = { name = "synthetic-mail-key", version = "44444444444444444444444444444444" }
        upstream-ca = { name = "synthetic-mail-upstream", version = "55555555555555555555555555555555" }
      }
    }
  }
  assert {
    condition = !one(azurerm_container_app.email_edge[0].ingress).external_enabled && one(azurerm_container_app.email_edge[0].ingress).exposed_port == 11443
    error_message = "Environment-only TLS edge."
  }
  assert {
    condition = length(one(azurerm_container_app.email_edge[0].identity).identity_ids) == 2 && length(azurerm_role_assignment.email_edge_tls) == 3 && length(azurerm_container_app.email_edge[0].secret) == 3
    error_message = "Only pull and dedicated certificate identity."
  }
  assert {
    condition = length(one(one(azurerm_container_app.email_edge[0].template).container).env) == 0 && length(azurerm_container_app.portal) == 0
    error_message = "No credential env or automatic portal."
  }
  assert {
    condition = output.email_edge_acceptance.upstream == azurerm_container_app.email_api[0].name
    error_message = "Email edge must point only to its isolated email API."
  }
  assert {
    condition = one(one(azurerm_container_app.email_edge[0].template).volume).name == "email-edge-tls" && toset([for item in azurerm_container_app.email_edge[0].secret : item.name]) == toset(["edge-crt","edge-key","upstream-ca"])
    error_message = "Native secret filenames, no unrelated secrets."
  }
}

run "reject_missing_api" {
  command = plan
  variables {
    email_edge = {
      image_digest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      host = "mail.example.org"
      tls_secrets = {
        edge-crt = { name = "synthetic-mail-crt", version = "33333333333333333333333333333333" }
        edge-key = { name = "synthetic-mail-key", version = "44444444444444444444444444444444" }
        upstream-ca = { name = "synthetic-mail-upstream", version = "55555555555555555555555555555555" }
      }
    }
  }
  expect_failures = [terraform_data.email_edge_gate]
}
