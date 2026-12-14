mock_provider "azurerm" {}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
}

run "private_network_layout" {
  command = plan

  assert {
    condition     = output.subnet_prefixes == { apps = "10.42.0.0/24", postgres = "10.42.1.0/24", endpoints = "10.42.2.0/24" }
    error_message = "The workload subnets must be deterministic and disjoint."
  }

  assert {
    condition     = one(one(azurerm_subnet.apps.delegation).service_delegation).name == "Microsoft.App/environments"
    error_message = "Container Apps workload profiles require the dedicated delegation."
  }

  assert {
    condition     = one(one(azurerm_subnet.postgres.delegation).service_delegation).name == "Microsoft.DBforPostgreSQL/flexibleServers"
    error_message = "PostgreSQL flexible server requires the dedicated delegation."
  }

  assert {
    condition     = length(azurerm_subnet.endpoints.delegation) == 0
    error_message = "The private endpoint subnet must remain nondelegated."
  }

  assert {
    condition     = azurerm_private_dns_zone.postgres.name == "rystem-lab.private.postgres.database.azure.com" && !azurerm_private_dns_zone_virtual_network_link.postgres.registration_enabled
    error_message = "PostgreSQL DNS must remain private without VM auto-registration."
  }
}

run "reject_public_address_space" {
  command = plan

  variables {
    vnet_cidr = "8.8.0.0/20"
  }

  expect_failures = [var.vnet_cidr]
}

run "reject_noncanonical_address_space" {
  command = plan

  variables {
    vnet_cidr = "10.42.1.0/20"
  }

  expect_failures = [var.vnet_cidr]
}
