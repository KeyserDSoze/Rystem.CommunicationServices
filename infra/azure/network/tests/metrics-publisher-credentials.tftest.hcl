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

run "private_mtls_collector_without_publishers" {
  command = plan
  variables {
    metrics_collector = {
      image_digest = "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
      tls_secrets = {
        server-crt = { name = "synthetic-metrics-cert", version = "11111111111111111111111111111111" }
        server-key = { name = "synthetic-metrics-key", version = "22222222222222222222222222222222" }
      }
      client_ca = { name = "synthetic-metrics-client-ca", version = "33333333333333333333333333333333" }
    }
  }
  assert {
    condition = length(azurerm_container_app.metrics[0].secret) == 3 && length(azurerm_role_assignment.metrics_tls) == 3 && length(azurerm_user_assigned_identity.metrics_publisher) == 0 && output.metrics_collector_acceptance.client_certificate_required
    error_message = "Client CA mount is separate from any publisher credential."
  }
}

run "explicit_retention_publisher" {
  command = plan
  variables {
    metrics_collector = {
      image_digest = "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
      tls_secrets = {
        server-crt = { name = "synthetic-metrics-cert", version = "11111111111111111111111111111111" }
        server-key = { name = "synthetic-metrics-key", version = "22222222222222222222222222222222" }
      }
      client_ca = { name = "synthetic-metrics-client-ca", version = "33333333333333333333333333333333" }
    }
    email_worker_applications = {
      retention = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
    }
    aggregate_telemetry = { collector_host = "rystem-lab-metrics", profiles = ["retention"], collector_ca_base64 = "Y2VydA==" }
    metrics_publisher_credentials = {
      retention = {
        pfx = { name = "synthetic-retention-pfx", version = "44444444444444444444444444444444" }
        password = { name = "synthetic-retention-password", version = "55555555555555555555555555555555" }
      }
    }
  }
  assert {
    condition = toset(keys(azurerm_user_assigned_identity.metrics_publisher)) == toset(["retention"]) && length(azurerm_role_assignment.metrics_publisher) == 2 && length(one(azurerm_container_app.email_worker["retention"].identity).identity_ids) == 5
    error_message = "Only selected publisher receives dedicated two-secret identity."
  }
  assert {
    condition = toset([for item in azurerm_container_app.email_worker["retention"].secret : item.name]) == toset(["metrics-client-pfx","metrics-client-password"])
    error_message = "Only two pinned references injected into worker."
  }
  assert {
    condition = alltrue([for item in one(one(azurerm_container_app.email_worker["retention"].template).container).env : !startswith(item.name,"Telemetry__ClientPfx") || contains(["metrics-client-pfx","metrics-client-password"],item.secret_name)])
    error_message = "Publisher private key/password are secret references, not plain values."
  }
}

run "reject_missing_credentials" {
  command = plan
  variables {
    metrics_collector = {
      image_digest = "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
      tls_secrets = {
        server-crt = { name = "synthetic-metrics-cert", version = "11111111111111111111111111111111" }
        server-key = { name = "synthetic-metrics-key", version = "22222222222222222222222222222222" }
      }
      client_ca = { name = "synthetic-metrics-client-ca", version = "33333333333333333333333333333333" }
    }
    email_worker_applications = {
      retention = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
    }
    aggregate_telemetry = { collector_host = "rystem-lab-metrics", profiles = ["retention"], collector_ca_base64 = "Y2VydA==" }
  }
  expect_failures = [terraform_data.metrics_publisher_gate]
}

run "reject_overlapping_secret_name" {
  command = plan
  variables {
    metrics_collector = {
      image_digest = "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
      tls_secrets = {
        server-crt = { name = "synthetic-metrics-cert", version = "11111111111111111111111111111111" }
        server-key = { name = "synthetic-metrics-key", version = "22222222222222222222222222222222" }
      }
      client_ca = { name = "synthetic-metrics-client-ca", version = "33333333333333333333333333333333" }
    }
    email_worker_applications = {
      retention = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
    }
    aggregate_telemetry = { collector_host = "rystem-lab-metrics", profiles = ["retention"], collector_ca_base64 = "Y2VydA==" }
    metrics_publisher_credentials = {
      retention = {
        pfx = { name = "SYNTHETIC-METRICS-KEY", version = "44444444444444444444444444444444" }
        password = { name = "synthetic-retention-password", version = "55555555555555555555555555555555" }
      }
    }
  }
  expect_failures = [terraform_data.metrics_publisher_gate]
}
