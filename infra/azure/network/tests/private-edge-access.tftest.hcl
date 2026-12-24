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

run "no_implicit_vnet_access" {
  command = plan
  assert {
    condition = length(azurerm_private_dns_zone.edge_client) == 0 && length(output.private_edge_client_urls) == 0
    error_message = "VNet access and client DNS remain opt-in."
  }
}

run "explicit_vnet_email_edge" {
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
    private_edge_access = ["email"]
  }

  override_resource {
    target = azurerm_container_app_environment.internal[0]
    override_during = plan
    values = {
      id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.App/managedEnvironments/rystem-lab-environment"
      static_ip_address = "10.42.0.10"
    }
  }

  assert {
    condition = azurerm_container_app_environment.internal[0].internal_load_balancer_enabled && azurerm_container_app_environment.internal[0].public_network_access == "Disabled"
    error_message = "The environment remains private even with selected VNet ingress."
  }
  assert {
    condition = one(azurerm_container_app.email_edge[0].ingress).external_enabled && !one(azurerm_container_app.email_api[0].ingress).external_enabled && length(azurerm_container_app.portal) == 0
    error_message = "Only selected edge is VNet reachable; backend remains environment-only."
  }
  assert {
    condition = length(azurerm_private_dns_zone.edge_client) == 1 && azurerm_private_dns_zone.edge_client["email"].name == "mail.example.org" && toset(azurerm_private_dns_a_record.edge_client["email"].records) == toset(["10.42.0.10"])
    error_message = "Exact-host client DNS uses the internal load balancer only."
  }
  assert {
    condition = output.private_edge_client_urls["email"] == "https://mail.example.org:11443" && !contains(keys(output.private_edge_client_urls),"admin")
    error_message = "Report only the explicitly selected private URL."
  }
}

run "reject_absent_edge" {
  command = plan
  variables {
    private_edge_access = ["admin"]
  }
  expect_failures = [terraform_data.private_edge_access_gate]
}
