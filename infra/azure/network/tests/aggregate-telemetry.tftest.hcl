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
  shared_data_protection = {
    container_name = "private-keys"
    application_name = "rystem-synthetic"
    key_name = "wrapping-key"
    key_version = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  }
}

run "no_implicit_export" {
  command = plan
  assert {
    condition = length(local.telemetry_flags) == 0
    error_message = "No implicit telemetry."
  }
}

run "selected_worker_only" {
  command = plan
  variables {
    email_worker_applications = {
      retention = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
      dns-refresh = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
    }
    aggregate_telemetry = { collector_host = "metrics.internal", profiles = ["retention"] }
  }
  assert {
    condition = local.worker_flags["retention"]["Telemetry__MetricsEnabled"] == "true" && local.worker_flags["retention"]["Telemetry__MetricsEndpoint"] == "https://metrics.internal:4318/v1/metrics"
    error_message = "Explicit selected worker endpoint."
  }
  assert {
    condition = local.worker_flags["dns-refresh"]["Telemetry__MetricsEnabled"] == "false" && !contains(keys(local.worker_flags["dns-refresh"]),"Telemetry__MetricsEndpoint") && length(azurerm_container_app.email_api) == 0
    error_message = "Unselected workloads remain disabled."
  }
}

run "reject_absent_profile" {
  command = plan
  variables {
    aggregate_telemetry = { collector_host = "metrics.internal", profiles = ["api"] }
  }
  expect_failures = [terraform_data.telemetry_gate]
}

run "reject_public_dns" {
  command = plan
  variables {
    aggregate_telemetry = { collector_host = "metrics.example.org", profiles = ["api"] }
  }
  expect_failures = [var.aggregate_telemetry]
}
