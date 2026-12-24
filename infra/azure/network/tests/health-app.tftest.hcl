mock_provider "azurerm" {
  source          = "./tests/mocks"
  override_during = plan
}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
}

run "default_absent" {
  command = plan
  assert {
    condition     = length(azurerm_container_app.health) == 0
    error_message = "No workload without explicit digest."
  }
}

run "reject_missing_foundation" {
  command = plan
  variables {
    health_application_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  }
  expect_failures = [terraform_data.health_app_gate]
}

run "reject_tag" {
  command = plan
  variables {
    health_application_digest = "latest"
  }
  expect_failures = [var.health_application_digest]
}

run "private_health_only" {
  command = plan
  variables {
    enable_container_apps_environment = true
    enable_workload_identities         = true
    registry_name                     = "rystemlabregistry"
    health_application_digest          = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  }

  override_resource {
    target = azurerm_container_registry.this[0]
    override_during = plan
    values = {
      id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ContainerRegistry/registries/rystemlabregistry"
      login_server = "rystemlabregistry.azurecr.io"
    }
  }

  assert {
    condition     = length(azurerm_container_app.health[0].ingress) == 0 && length(azurerm_container_app.health[0].secret) == 0
    error_message = "Health-only workload has no ingress or secrets."
  }

  assert {
    condition     = one(one(azurerm_container_app.health[0].template).container).image == "rystemlabregistry.azurecr.io/rystem/application@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    error_message = "Use only the dedicated registry and reviewed digest."
  }

  assert {
    condition     = one(azurerm_container_app.health[0].template).min_replicas == 1 && one(azurerm_container_app.health[0].template).max_replicas == 1
    error_message = "Keep the isolated acceptance workload bounded."
  }

  assert {
    condition     = length(one(azurerm_container_app.health[0].identity).identity_ids) == 1 && alltrue([for setting in one(one(azurerm_container_app.health[0].template).container).env : !startswith(setting.name,"ConnectionStrings") && !startswith(setting.name,"DatabaseAuthentication")])
    error_message = "Only pull identity, no database configuration."
  }
  assert {
    condition = local.health_app_flags["HostRuntime__Profile"] == "HealthOnly"
    error_message = "Health-only app selects the explicit minimal host."
  }
}
