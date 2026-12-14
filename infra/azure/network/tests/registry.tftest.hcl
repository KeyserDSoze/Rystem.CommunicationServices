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
    condition     = length(azurerm_container_registry.this) == 0
    error_message = "Registry must be opt-in."
  }
}

run "private_registry" {
  command = plan
  variables {
    registry_name = "rystemlabregistry"
    enable_workload_identities = true
  }
  assert {
    condition     = azurerm_container_registry.this[0].sku == "Premium" && !azurerm_container_registry.this[0].public_network_access_enabled && !azurerm_container_registry.this[0].admin_enabled && !azurerm_container_registry.this[0].anonymous_pull_enabled
    error_message = "No public, anonymous or local administrator access."
  }
  assert {
    condition     = azurerm_container_registry.this[0].network_rule_bypass_option == "None" && !azurerm_container_registry.this[0].network_rule_bypass_for_tasks_enabled
    error_message = "No trusted services or tasks bypass."
  }
  assert {
    condition     = azurerm_role_assignment.registry_pull[0].role_definition_name == "AcrPull" && azurerm_container_registry.this[0].role_assignment_mode == "LegacyRegistryPermissions"
    error_message = "The dedicated registry pull grant must use registry RBAC."
  }
  assert {
    condition     = azurerm_private_dns_zone.registry[0].name == "privatelink.azurecr.io" && !azurerm_private_dns_zone_virtual_network_link.registry[0].registration_enabled
    error_message = "Registry private DNS must not autoregister VMs."
  }
}

run "reject_missing_identities" {
  command = plan
  variables {
    registry_name = "rystemlabregistry"
  }
  expect_failures = [azurerm_container_registry.this]
}
