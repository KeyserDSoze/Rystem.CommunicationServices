mock_provider "azurerm" {}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
}

run "default_absent" {
  command = plan
  assert {
    condition     = length(azurerm_key_vault.this) == 0 && length(azurerm_user_assigned_identity.workload) == 0
    error_message = "Vault and identities require explicit configuration."
  }
}

run "private_vault" {
  command = plan
  variables {
    enable_workload_identities = true
    vault = {
      name              = "rystem-lab-vault"
      tenant_id         = "22222222-2222-4222-8222-222222222222"
      operator_group_id = "33333333-3333-4333-8333-333333333333"
    }
  }
  assert {
    condition     = !azurerm_key_vault.this[0].public_network_access_enabled && azurerm_key_vault.this[0].rbac_authorization_enabled && azurerm_key_vault.this[0].purge_protection_enabled
    error_message = "Vault access and deletion controls are required."
  }
  assert {
    condition     = one(azurerm_key_vault.this[0].network_acls).bypass == "None" && one(azurerm_key_vault.this[0].network_acls).default_action == "Deny"
    error_message = "No trusted service network bypass."
  }
  assert {
    condition     = toset(keys(azurerm_user_assigned_identity.workload)) == toset(["pull", "runtime"]) && azurerm_role_assignment.vault_operator[0].role_definition_name == "Key Vault Secrets Officer"
    error_message = "Distinct identities and scoped operator role are required."
  }
  assert {
    condition     = azurerm_private_dns_zone.vault[0].name == "privatelink.vaultcore.azure.net" && !azurerm_private_dns_zone_virtual_network_link.vault[0].registration_enabled
    error_message = "Vault private DNS must be linked without autoregistration."
  }
}
