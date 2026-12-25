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
    condition     = length(azurerm_container_app.database) == 0
    error_message = "Database acceptance requires explicit activation."
  }
}

run "private_database_acceptance" {
  command = plan
  variables {
    database_application = {
      image_digest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      dns_resolver = "10.42.3.4"
      require_dns_ad = true
    }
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
    condition     = length(azurerm_container_app.database[0].ingress) == 0 && length(azurerm_container_app.database[0].secret) == 0
    error_message = "No ingress or secret payloads."
  }

  assert {
    condition     = length(one(azurerm_container_app.database[0].identity).identity_ids) == 4
    error_message = "Only pull, auth, tenant and Data Protection identities."
  }

  assert {
    condition     = local.db_app_flags["Administration__Enabled"] == "true" && local.db_app_flags["Administration__InitializeOnly"] == "false" && local.db_app_flags["EmailPublicApi__Enabled"] == "false" && local.db_app_flags["EmailOutbox__DispatchEnabled"] == "false" && local.db_app_flags["EmailDsn__IntakeEnabled"] == "false"
    error_message = "No migrations, public email or dispatch."
  }

  assert {
    condition     = strcontains(local.db_app_flags["ConnectionStrings__Postgres"],"Username=rystem_auth;Search Path=rystem;SSL Mode=VerifyFull") && strcontains(local.db_app_flags["ConnectionStrings__PostgresTenant"],"Username=rystem_tenant;Search Path=rystem;SSL Mode=VerifyFull")
    error_message = "Fixed role aliases and verified TLS are mandatory."
  }

  assert {
    condition     = local.db_app_flags["DataProtection__Mode"] == "AzureBlobKeyVault" && local.db_app_flags["DataProtection__VerifyOnStartup"] == "true" && local.db_app_flags["KeyVaultSecrets__Mode"] == "Disabled"
    error_message = "Shared key ring only, no runtime secret snapshot."
  }

  assert {
    condition     = one(one(one(azurerm_container_app.database[0].template).container).readiness_probe).path == "/api/ready"
    error_message = "Database readiness, not just liveness."
  }

  assert {
    condition     = !contains(keys(local.db_app_flags), "EmailTemplates__Enabled")
    error_message = "Templates are off by default."
  }
}

run "templates_switched_on" {
  command = plan
  variables {
    database_application = {
      image_digest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      dns_resolver = "10.42.3.4"
      require_dns_ad = true
    }
    email_templates = true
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
    condition     = try(local.db_app_flags["EmailTemplates__Enabled"] == "true", false)
    error_message = "The portal offers templates when they are switched on."
  }
}

run "reject_missing_key_ring" {
  command = plan
  variables {
    shared_data_protection = null
    database_application = {
      image_digest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      dns_resolver = "10.42.3.4"
      require_dns_ad = true
    }
  }
  expect_failures = [terraform_data.db_app_gate]
}

run "reject_no_dnssec" {
  command = plan
  variables {
    database_application = {
      image_digest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      dns_resolver = "10.42.3.4"
      require_dns_ad = false
    }
  }
  expect_failures = [terraform_data.db_app_gate]
}


run "internal_tcp_tls_acceptance" {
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
  }

  assert {
    condition = one(azurerm_container_app.database[0].ingress).transport == "tcp" && !one(azurerm_container_app.database[0].ingress).external_enabled && one(azurerm_container_app.database[0].ingress).target_port == 8443
    error_message = "Only environment-internal TCP to Kestrel TLS."
  }

  assert {
    condition = length(one(azurerm_container_app.database[0].identity).identity_ids) == 5 && length(azurerm_role_assignment.backend_tls) == 2 && length(azurerm_container_app.database[0].secret) == 2
    error_message = "Use an additional dedicated certificate reader and only two versioned references."
  }

  assert {
    condition = local.db_app_flags["BackendTls__Mode"] == "ExplicitPfx" && local.db_app_flags["BackendTls__Host"] == "application.internal" && local.db_app_flags["EmailPublicApi__Enabled"] == "false" && local.db_app_flags["EmailOutbox__DispatchEnabled"] == "false"
    error_message = "TLS mode does not activate the mail service."
  }
}
