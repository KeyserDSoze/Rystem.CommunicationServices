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
  database_capabilities = ["Postgres", "PostgresTenant", "PostgresApiKeyIngress", "PostgresApiKeyAuthentication", "PostgresApiKeySendAuthorization", "PostgresEmailOutbox", "PostgresOutboxStatus", "PostgresDnsWorker", "PostgresOutboxRetention", "PostgresOutboxWorker", "PostgresDkimSigning", "PostgresFeedbackCorrelation", "PostgresRecipientBounce", "PostgresDnsProvisioning"]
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

# The managed identity of one-click DNS apply (specification 005): off by default, scoped to listed zones only.

override_resource {
  target          = azurerm_user_assigned_identity.dns_provisioning[0]
  override_during = plan
  values = {
    id           = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/dns-provisioning"
    client_id    = "cccccccc-0000-4000-8000-000000000001"
    principal_id = "cccccccc-0000-4000-8000-000000000002"
  }
}

override_resource {
  target          = azurerm_user_assigned_identity.database["PostgresDnsProvisioning"]
  override_during = plan
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresDnsProvisioning"
    client_id = "aaaaaaaa-0000-4000-8000-000000000099"
  }
}

override_resource {
  target          = azurerm_postgresql_flexible_server.this[0]
  override_during = plan
  values = {
    id   = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.DBforPostgreSQL/flexibleServers/rystem-lab-postgres"
    fqdn = "rystem-lab-postgres.postgres.database.azure.com"
  }
}

run "default_absent" {
  command = plan
  assert {
    condition     = length(azurerm_user_assigned_identity.dns_provisioning) == 0 && length(azurerm_role_assignment.dns_zone) == 0
    error_message = "DNS provisioning must be opt-in."
  }
}

run "zone_scoped_identity_on_the_administration" {
  command = plan
  variables {
    database_application = {
      image_digest   = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      dns_resolver   = "10.42.3.4"
      require_dns_ad = true
    }
    dns_provisioning = {
      zone_ids = [
        "/subscriptions/99999999-9999-4999-8999-999999999999/resourceGroups/dns-rg/providers/Microsoft.Network/dnsZones/example.org",
        "/subscriptions/99999999-9999-4999-8999-999999999999/resourceGroups/dns-rg/providers/Microsoft.Network/dnsZones/example.net"
      ]
    }
  }
  assert {
    condition = (length(azurerm_role_assignment.dns_zone) == 2 && alltrue([for scope, item in azurerm_role_assignment.dns_zone :
      item.scope == scope && item.role_definition_name == "DNS Zone Contributor" && item.principal_type == "ServicePrincipal"]))
    error_message = "Exactly one DNS Zone Contributor assignment per listed zone, never a wider scope."
  }
  assert {
    condition     = contains(azurerm_container_app.database[0].identity[0].identity_ids, azurerm_user_assigned_identity.dns_provisioning[0].id)
    error_message = "The identity is attached to the administration workload."
  }
  assert {
    condition = (local.db_app_flags["EmailDns__Provisioning__Enabled"] == "true" &&
      local.db_app_flags["EmailDns__Provisioning__AzureDns__Enabled"] == "true" &&
      local.db_app_flags["EmailDns__Provisioning__AzureDns__ManagedIdentityClientId"] == azurerm_user_assigned_identity.dns_provisioning[0].client_id &&
      strcontains(local.db_app_flags["ConnectionStrings__PostgresDnsProvisioning"], "Username=rystem_dns_provisioning;") &&
      local.db_app_flags["DatabaseAuthentication__ManagedIdentityClientIds__PostgresDnsProvisioning"] == azurerm_user_assigned_identity.database["PostgresDnsProvisioning"].client_id)
    error_message = "The administration needs the switches, the identity and the restricted database login."
  }
}

run "nothing_without_the_administration_workload" {
  command = plan
  variables {
    dns_provisioning = { zone_ids = [] }
  }
  expect_failures = [terraform_data.dns_provisioning_gate]
}

run "reject_a_scope_wider_than_a_zone" {
  command = plan
  variables {
    dns_provisioning = { zone_ids = ["/subscriptions/99999999-9999-4999-8999-999999999999/resourceGroups/dns-rg"] }
  }
  expect_failures = [var.dns_provisioning]
}
