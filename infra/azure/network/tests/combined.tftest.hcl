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
}

run "combined_private_foundation" {
  command = plan

  assert {
    condition     = output.subnet_prefixes == { apps = "10.42.0.0/24", postgres = "10.42.1.0/24", endpoints = "10.42.2.0/24" }
    error_message = "All services must share the deterministic disjoint network layout."
  }

  assert {
    condition     = length(azurerm_private_endpoint.vault) == 1 && length(azurerm_private_endpoint.registry) == 1 && length(azurerm_private_endpoint.blob) == 1 && length(azurerm_container_app_environment.internal) == 1 && length(azurerm_postgresql_flexible_server.this) == 1
    error_message = "All explicitly enabled foundations must be represented."
  }

  assert {
    condition     = !azurerm_postgresql_flexible_server.this[0].public_network_access_enabled && !azurerm_key_vault.this[0].public_network_access_enabled && !azurerm_container_registry.this[0].public_network_access_enabled && !azurerm_storage_account.blob[0].public_network_access_enabled && azurerm_container_app_environment.internal[0].public_network_access == "Disabled"
    error_message = "No enabled data or workload service may expose a public endpoint."
  }

  assert {
    condition     = toset(keys(azurerm_user_assigned_identity.workload)) == toset(["pull", "runtime"]) && azurerm_role_assignment.registry_pull[0].role_definition_name == "AcrPull" && azurerm_role_assignment.vault_operator[0].role_definition_name == "Key Vault Secrets Officer"
    error_message = "Retain separate workload identities and explicit limited role assignments."
  }

  assert {
    condition     = azurerm_container_app_environment.internal[0].logs_destination == "none" && !azurerm_application_insights.this[0].internet_ingestion_enabled && !azurerm_log_analytics_workspace.this[0].internet_ingestion_enabled
    error_message = "Telemetry remains disconnected and public ingestion disabled."
  }
}

run "reject_mismatched_entra_tenants" {
  command = plan
  variables {
    vault = {
      name              = "rystem-lab-vault"
      tenant_id         = "55555555-5555-4555-8555-555555555555"
      operator_group_id = "44444444-4444-4444-8444-444444444444"
    }
  }
  expect_failures = [azurerm_resource_group.this]
}
