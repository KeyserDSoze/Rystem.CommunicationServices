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
    condition = length(azurerm_container_app.metrics) == 0 && length(azurerm_user_assigned_identity.metrics_tls) == 0
    error_message = "Collector is opt-in."
  }
}

run "collector_without_publishers" {
  command = plan
  variables {
    metrics_collector = {
      image_digest = "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
      tls_secrets = {
        server-crt = { name = "synthetic-metrics-cert", version = "11111111111111111111111111111111" }
        server-key = { name = "synthetic-metrics-key", version = "22222222222222222222222222222222" }
      }
    }
  }
  assert {
    condition = length(one(azurerm_container_app.metrics[0].identity).identity_ids) == 2 && length(azurerm_role_assignment.metrics_tls) == 2 && length(azurerm_container_app.metrics[0].secret) == 2
    error_message = "Only pull and dedicated certificate identity."
  }
  assert {
    condition = !one(azurerm_container_app.metrics[0].ingress).external_enabled && one(azurerm_container_app.metrics[0].ingress).exposed_port == 4318 && length(local.telemetry_flags) == 0
    error_message = "Environment-only OTLP, no implicit publishers."
  }
  assert {
    condition = length(one(one(azurerm_container_app.metrics[0].template).container).env) == 0 && output.metrics_collector_acceptance.endpoint == "https://rystem-lab-metrics:4318/v1/metrics"
    error_message = "No secret env or extra endpoint."
  }
}

run "selected_managed_publisher" {
  command = plan
  variables {
    metrics_collector = {
      image_digest = "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
      tls_secrets = {
        server-crt = { name = "synthetic-metrics-cert", version = "11111111111111111111111111111111" }
        server-key = { name = "synthetic-metrics-key", version = "22222222222222222222222222222222" }
      }
    }
    email_worker_applications = {
      retention = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
    }
    # Synthetic base64 shape only; actual CA validation belongs to the host.
    aggregate_telemetry = { collector_host = "rystem-lab-metrics", profiles = ["retention"], collector_ca_base64 = "Y2VydA==" }
  }
  assert {
    condition = local.worker_flags["retention"]["Telemetry__MetricsEnabled"] == "true" && local.worker_flags["retention"]["Telemetry__MetricsEndpoint"] == "https://rystem-lab-metrics:4318/v1/metrics" && local.worker_flags["retention"]["Telemetry__MetricsCaBase64"] == "Y2VydA=="
    error_message = "Explicit publisher and private CA configuration."
  }
}

run "reject_managed_collector_without_ca" {
  command = plan
  variables {
    metrics_collector = {
      image_digest = "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
      tls_secrets = {
        server-crt = { name = "synthetic-metrics-cert", version = "11111111111111111111111111111111" }
        server-key = { name = "synthetic-metrics-key", version = "22222222222222222222222222222222" }
      }
    }
    email_worker_applications = {
      retention = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
    }
    aggregate_telemetry = { collector_host = "rystem-lab-metrics", profiles = ["retention"] }
  }
  expect_failures = [terraform_data.telemetry_gate]
}
