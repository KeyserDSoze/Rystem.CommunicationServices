mock_provider "azurerm" {
  source          = "./tests/mocks"
  override_during = plan
}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
  vault = {
    name              = "rystem-lab-vault"
    tenant_id         = "22222222-2222-4222-8222-222222222222"
    operator_group_id = "33333333-3333-4333-8333-333333333333"
  }
}

run "default_no_reader" {
  command = plan
  assert {
    condition     = length(azurerm_user_assigned_identity.secret_reader) == 0 && length(azurerm_role_assignment.runtime_secret) == 0
    error_message = "No implicit runtime secret grants."
  }
}

run "only_explicit_secret_scopes" {
  command = plan

  variables {
    runtime_secret_names = { DkimWrappingKey = "synthetic-dkim", SmtpPassword = "synthetic-smtp" }
  }

  override_resource {
    target = azurerm_key_vault.this[0]
    override_during = plan
    values = {
      id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.KeyVault/vaults/rystem-lab-vault"
    }
  }

  assert {
    condition     = length(azurerm_user_assigned_identity.secret_reader) == 1 && length(azurerm_role_assignment.runtime_secret) == 2
    error_message = "Only selected slots receive grants."
  }

  assert {
    condition     = alltrue([for slot, grant in azurerm_role_assignment.runtime_secret : grant.role_definition_name == "Key Vault Secrets User" && endswith(grant.scope, "/secrets/${var.runtime_secret_names[slot]}")])
    error_message = "Grants must be scoped to individual secret names, never the vault."
  }
}

run "reject_unknown_slot" {
  command = plan
  variables {
    runtime_secret_names = { InitialPassword = "synthetic-bootstrap" }
  }
  expect_failures = [var.runtime_secret_names]
}

run "reject_duplicate_names" {
  command = plan
  variables {
    runtime_secret_names = { DkimWrappingKey = "same", SmtpPassword = "SAME" }
  }
  expect_failures = [var.runtime_secret_names]
}
