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
    condition = length(azurerm_container_app.email_api) == 0
    error_message = "API workload is opt-in."
  }
}

run "separate_api" {
  command = plan
  variables {
    email_api_application = {
      image_digest = "sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
      dns_resolver = "10.42.3.4"
      pfx_secret_name = "synthetic-api-pfx"
      pfx_secret_version = "11111111111111111111111111111111"
      password_secret_name = "synthetic-api-password"
      password_secret_version = "22222222222222222222222222222222"
    }
  }
  assert {
    condition = !one(azurerm_container_app.email_api[0].ingress).external_enabled && one(azurerm_container_app.email_api[0].ingress).exposed_port == 10443
    error_message = "Environment-only direct TLS API."
  }
  assert {
    condition = length(local.email_api_required) == 7 && length(one(azurerm_container_app.email_api[0].identity).identity_ids) == 9 && length(azurerm_role_assignment.email_api_tls) == 2
    error_message = "Only API, auth/tenant, pull and separate TLS identities."
  }
  assert {
    condition = local.email_api_flags["HostRuntime__Profile"] == "EmailApi" && local.email_api_flags["EmailPublicApi__Enabled"] == "true" && local.email_api_flags["EmailOutbox__DispatchEnabled"] == "false" && local.email_api_flags["EmailDkim__Enabled"] == "false" && !contains(keys(local.email_api_flags),"DataProtection__Mode")
    error_message = "API profile only, no admin key ring or worker."
  }
  assert {
    condition = !contains(keys(local.email_api_flags),"EmailTemplates__Enabled")
    error_message = "Templates are off by default."
  }
}

run "templates_switched_on" {
  command = plan
  variables {
    email_templates = true
    email_api_application = {
      image_digest = "sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
      dns_resolver = "10.42.3.4"
      pfx_secret_name = "synthetic-api-pfx"
      pfx_secret_version = "11111111111111111111111111111111"
      password_secret_name = "synthetic-api-password"
      password_secret_version = "22222222222222222222222222222222"
    }
  }
  assert {
    condition = try(local.email_api_flags["EmailTemplates__Enabled"] == "true", false)
    error_message = "The API accepts templated messages when templates are switched on."
  }
}

run "reject_missing_roles" {
  command = plan
  variables {
    database_capabilities = ["Postgres","PostgresTenant"]
    email_api_application = {
      image_digest = "sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
      dns_resolver = "10.42.3.4"
      pfx_secret_name = "synthetic-api-pfx"
      pfx_secret_version = "11111111111111111111111111111111"
      password_secret_name = "synthetic-api-password"
      password_secret_version = "22222222222222222222222222222222"
    }
  }
  expect_failures = [terraform_data.email_api_gate]
}
