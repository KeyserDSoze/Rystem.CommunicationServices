mock_provider "azurerm" {}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix = "rystem-lab"
  location = "westeurope"
  vnet_cidr = "10.42.0.0/20"
}

run "default_absent" {
  command = plan
  assert {
    condition = length(azurerm_linux_web_app.health) == 0 && length(azurerm_service_plan.health) == 0 && length(azurerm_subnet.app_service) == 0
    error_message = "No implicit App Service resources or cost."
  }
}

run "private_health_only_independent_of_aca" {
  command = plan
  variables {
    registry_name = "rystemlabregistry"
    enable_workload_identities = true
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
    }
  }
  assert {
    condition = length(azurerm_container_app_environment.internal) == 0 && length(azurerm_container_app.health) == 0 && length(azurerm_linux_web_app.health) == 1
    error_message = "No dependency on ACA or automatic activation of other workloads."
  }
  assert {
    condition = !azurerm_linux_web_app.health[0].public_network_access_enabled && azurerm_linux_web_app.health[0].https_only && azurerm_linux_web_app.health[0].vnet_image_pull_enabled && !azurerm_linux_web_app.health[0].ftp_publish_basic_authentication_enabled && !azurerm_linux_web_app.health[0].webdeploy_publish_basic_authentication_enabled
    error_message = "Private HTTPS and managed registry pull; publishing basic auth disabled."
  }
  assert {
    condition = toset(azurerm_subnet.app_service[0].address_prefixes) == toset(["10.42.3.0/24"]) && one(one(azurerm_subnet.app_service[0].delegation).service_delegation).name == "Microsoft.Web/serverFarms"
    error_message = "Dedicated nonoverlapping integration subnet."
  }
  assert {
    condition = length(one(azurerm_linux_web_app.health[0].identity).identity_ids) == 1 && azurerm_role_assignment.app_service_pull[0].role_definition_name == "AcrPull" && one(azurerm_linux_web_app.health[0].site_config).container_registry_use_managed_identity
    error_message = "Separate pull-only identity."
  }
  assert {
    condition = azurerm_linux_web_app.health[0].app_settings["HostRuntime__Profile"] == "HealthOnly" && azurerm_linux_web_app.health[0].app_settings["Administration__Enabled"] == "false" && azurerm_linux_web_app.health[0].app_settings["EmailPublicApi__Enabled"] == "false" && azurerm_linux_web_app.health[0].app_settings["EmailOutbox__DispatchEnabled"] == "false" && azurerm_linux_web_app.health[0].app_settings["Telemetry__MetricsEnabled"] == "false" && azurerm_linux_web_app.health[0].app_settings["KeyVaultSecrets__Mode"] == "Disabled"
    error_message = "Health-only flags; no secret values, mail or admin."
  }
  assert {
    condition = azurerm_private_dns_zone.app_service[0].name == "privatelink.azurewebsites.net" && toset(one(azurerm_private_endpoint.app_service[0].private_service_connection).subresource_names) == toset(["sites"])
    error_message = "Private incoming site connection and standard DNS zone."
  }
}

run "reject_missing_foundation" {
  command = plan
  variables {
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
    }
  }
  expect_failures = [terraform_data.app_service_health_gate]
}
