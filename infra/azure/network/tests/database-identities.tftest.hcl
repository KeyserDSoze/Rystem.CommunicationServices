mock_provider "azurerm" {}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
  postgres = {
    name             = "rystem-lab-postgres"
    tenant_id        = "22222222-2222-4222-8222-222222222222"
    admin_group_id   = "33333333-3333-4333-8333-333333333333"
    admin_group_name = "Synthetic DB operators"
    sku_name         = "GP_Standard_D2ds_v5"
    storage_mb       = 65536
  }
}

run "default_absent" {
  command = plan
  assert {
    condition     = length(azurerm_user_assigned_identity.database) == 0
    error_message = "Per-capability identities must be explicitly selected."
  }
}

run "separate_capability_identities" {
  command = plan
  variables {
    database_capabilities = ["Postgres", "PostgresTenant", "PostgresDnsWorker", "PostgresDkimSigning"]
    enable_workload_identities = true
  }
  assert {
    condition     = toset(keys(azurerm_user_assigned_identity.database)) == toset(["Postgres", "PostgresTenant", "PostgresDnsWorker", "PostgresDkimSigning"])
    error_message = "Create exactly the explicitly selected database identities."
  }
  assert {
    condition     = length(toset([for identity in azurerm_user_assigned_identity.database : identity.name])) == 4 && azurerm_user_assigned_identity.database["Postgres"].name == "rystem-lab-db-auth"
    error_message = "Database identity resource names must be distinct."
  }
  assert {
    condition     = length(azurerm_user_assigned_identity.workload) == 2 && length(azurerm_role_assignment.registry_pull) == 0 && length(azurerm_role_assignment.vault_operator) == 0
    error_message = "Database identity provisioning must not grant registry or vault access."
  }
}

run "reject_unknown_capability" {
  command = plan
  variables {
    database_capabilities = ["Postgres", "PostgresTenant", "PostgresOwner"]
  }
  expect_failures = [var.database_capabilities]
}

run "reject_missing_tenant" {
  command = plan
  variables {
    database_capabilities = ["Postgres"]
  }
  expect_failures = [var.database_capabilities]
}
