mock_provider "azurerm" {
  source          = "./tests/mocks"
  override_during = plan
}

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
  assert {
    condition = output.app_service_proxy_acceptance == null
    error_message = "No implicit proxy inventory."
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
  assert {
    condition = output.app_service_proxy_acceptance == null
    error_message = "HealthOnly must not export proxy metadata."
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

run "private_database_acceptance" {
  command = plan
  variables {
    registry_name = "rystemlabregistry"
    enable_workload_identities = true
    postgres = {
      name = "rystem-lab-postgres"
      tenant_id = "22222222-2222-4222-8222-222222222222"
      admin_group_id = "33333333-3333-4333-8333-333333333333"
      admin_group_name = "Synthetic DB operators"
      sku_name = "GP_Standard_D2ds_v5"
      storage_mb = 65536
    }
    database_capabilities = ["Postgres","PostgresTenant"]
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
      database_check = true
    }
  }
  override_resource {
    target = azurerm_postgresql_flexible_server.this[0]
    override_during = plan
    values = {
      id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.DBforPostgreSQL/flexibleServers/rystem-lab-postgres"
      fqdn = "rystem-lab-postgres.postgres.database.azure.com"
    }
  }
  assert {
    condition = local.app_service_database_create && length(one(azurerm_linux_web_app.health[0].identity).identity_ids) == 3 && length(azurerm_container_app_environment.internal) == 0
    error_message = "Independent App Service, only pull/auth/tenant identity attachments."
  }
  assert {
    condition = azurerm_linux_web_app.health[0].app_settings["HostRuntime__Profile"] == "DatabaseCheck" && azurerm_linux_web_app.health[0].app_settings["DatabaseAuthentication__Mode"] == "AzureManagedIdentity" && azurerm_linux_web_app.health[0].app_settings["ConnectionStrings__Postgres"] == "Host=rystem-lab-postgres.postgres.database.azure.com;Database=rystem;Username=rystem_auth;Search Path=rystem;SSL Mode=VerifyFull" && azurerm_linux_web_app.health[0].app_settings["ConnectionStrings__PostgresTenant"] == "Host=rystem-lab-postgres.postgres.database.azure.com;Database=rystem;Username=rystem_tenant;Search Path=rystem;SSL Mode=VerifyFull"
    error_message = "Fixed aliases and TLS verified connection configuration."
  }
  assert {
    condition = azurerm_linux_web_app.health[0].app_settings["Administration__Enabled"] == "false" && azurerm_linux_web_app.health[0].app_settings["EmailOutbox__DispatchEnabled"] == "false" && azurerm_linux_web_app.health[0].app_settings["Telemetry__MetricsEnabled"] == "false" && !contains(keys(azurerm_linux_web_app.health[0].app_settings),"DataProtection__Mode") && length(azurerm_user_assigned_identity.data_protection) == 0
    error_message = "No administrative key ring, operations or workers."
  }
  assert {
    condition = output.app_service_health_acceptance.runtime_profile == "DatabaseCheck" && !azurerm_linux_web_app.health[0].public_network_access_enabled
    error_message = "Explicit candidate mode and private ingress."
  }
  assert {
    condition = output.app_service_proxy_acceptance == null
    error_message = "DatabaseCheck must not export proxy metadata."
  }
}

run "reject_database_acceptance_without_database" {
  command = plan
  variables {
    registry_name = "rystemlabregistry"
    enable_workload_identities = true
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
      database_check = true
    }
  }
  expect_failures = [terraform_data.app_service_health_gate]
}
