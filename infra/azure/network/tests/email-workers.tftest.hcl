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
    condition = length(azurerm_container_app.email_worker) == 0
    error_message = "No implicit workers."
  }
}

run "explicit_separate_workers" {
  command = plan
  variables {
    runtime_secret_names = { DkimWrappingKey = "synthetic-dkim", SmtpPassword = "synthetic-smtp" }
    email_worker_applications = {
      dispatch = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
      dns-refresh = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
      retention = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
    }
    dispatch_relay = {
      host = "smtp.example.test"
      port = 587
      tls = "StartTls"
      username = "synthetic"
      dsn_return_path = "feedback@example.test"
      wrapping_key_id = "synthetic-v1"
      dkim_secret_version = "11111111111111111111111111111111"
      smtp_secret_version = "22222222222222222222222222222222"
    }
  }
  assert {
    condition = length(azurerm_container_app.email_worker) == 3 && alltrue([for app in azurerm_container_app.email_worker : length(app.ingress) == 0 && length(app.secret) == 0 && one(app.template).min_replicas == 1 && one(app.template).max_replicas == 1])
    error_message = "Three isolated bounded worker apps with no ingress or secret payloads."
  }
  assert {
    condition = length(one(azurerm_container_app.email_worker["dispatch"].identity).identity_ids) == 6 && length(one(azurerm_container_app.email_worker["retention"].identity).identity_ids) == 4 && length(one(azurerm_container_app.email_worker["dns-refresh"].identity).identity_ids) == 4
    error_message = "Only dispatch attaches the exact two-slot secret reader."
  }
  assert {
    condition = alltrue([for profile,flags in local.worker_flags : flags["EmailPublicApi__Enabled"] == "false" && flags["EmailDsn__IntakeEnabled"] == "false" && flags["EmailOutbox__DispatchEnabled"] == tostring(profile == "dispatch") && flags["EmailDns__RefreshEnabled"] == tostring(profile == "dns-refresh") && flags["EmailOutbox__RetentionEnabled"] == tostring(profile == "retention") && !contains(keys(flags),"DataProtection__Mode")])
    error_message = "Exactly one worker per app; no public API or admin key ring."
  }
  assert {
    condition = local.worker_flags["dns-refresh"]["EmailDns__RefreshDkim"] == "true" && local.worker_flags["dns-refresh"]["EmailDkim__Enabled"] == "false" && local.worker_flags["dns-refresh"]["KeyVaultSecrets__Mode"] == "Disabled"
    error_message = "DNS publication checks never require the private wrapping key."
  }
  assert {
    condition = local.worker_flags["dispatch"]["KeyVaultSecrets__Mode"] == "VersionPinned" && local.worker_flags["retention"]["KeyVaultSecrets__Mode"] == "Disabled" && !contains(keys(local.worker_flags["dispatch"]),"EmailSmtp__Password") && !contains(keys(local.worker_flags["dispatch"]),"EmailDkim__WrappingKeyBase64")
    error_message = "Only dispatch reads pinned runtime secrets; values never in Terraform config."
  }
}

run "reject_unconfirmed_activation" {
  command = plan
  variables {
    email_worker_applications = {
      retention = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = false }
    }
  }
  expect_failures = [var.email_worker_applications]
}

run "reject_dispatch_without_relay" {
  command = plan
  variables {
    email_worker_applications = {
      dispatch = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
    }
  }
  expect_failures = [terraform_data.worker_gate["dispatch"]]
}
