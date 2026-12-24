mock_provider "azurerm" {
  source          = "./tests/mocks"
  override_during = plan
}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix = "rystem-lab"
  location = "westeurope"
  vnet_cidr = "10.42.0.0/20"
  registry_name = "rystemlabregistry"
  enable_workload_identities = true
}

run "explicit_private_proxy_candidate" {
  command = plan
  variables {
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
      proxy_check = {
        host = "rystem-lab-health-acceptance.azurewebsites.net"
        peers = ["172.16.0.4","10.1.2.3"]
      }
    }
  }
  override_resource {
    target = azurerm_linux_web_app.health[0]
    override_during = plan
    values = {
      id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.Web/sites/rystem-lab-health-acceptance"
      default_hostname = "rystem-lab-health-acceptance.azurewebsites.net"
    }
  }
  assert {
    condition = output.app_service_health_acceptance.runtime_profile == "ProxyCheck" && length(one(azurerm_linux_web_app.health[0].identity).identity_ids) == 1 && !azurerm_linux_web_app.health[0].public_network_access_enabled
    error_message = "Proxy acceptance remains private and pull-only."
  }
  assert {
    condition = azurerm_linux_web_app.health[0].app_settings["HostRuntime__ProxyPeers"] == "10.1.2.3,172.16.0.4" && azurerm_linux_web_app.health[0].app_settings["HostRuntime__ProxyHost"] == "rystem-lab-health-acceptance.azurewebsites.net" && azurerm_linux_web_app.health[0].app_settings["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] == "false"
    error_message = "Explicit reviewed peers and no ambient forwarding."
  }
  assert {
    condition = output.app_service_proxy_acceptance.review_only && output.app_service_proxy_acceptance.name == "rystem-lab-health-acceptance" && output.app_service_proxy_acceptance.hostname == "rystem-lab-health-acceptance.azurewebsites.net" && output.app_service_proxy_acceptance.digest == "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" && output.app_service_proxy_acceptance.runtime_profile == "ProxyCheck" && output.app_service_proxy_acceptance.proxy_host == output.app_service_proxy_acceptance.hostname && join(",",output.app_service_proxy_acceptance.peers) == "10.1.2.3,172.16.0.4" && output.app_service_proxy_acceptance.ambient_forwarding == "false"
    error_message = "Private transport inventory binds the exact configured peer set, resolved host, profile and image."
  }
  assert {
    condition = azurerm_linux_web_app.health[0].app_settings["Administration__Enabled"] == "false" && azurerm_linux_web_app.health[0].app_settings["EmailPublicApi__Enabled"] == "false" && !contains(keys(azurerm_linux_web_app.health[0].app_settings),"ConnectionStrings__Postgres") && length(azurerm_user_assigned_identity.app_service_keyring) == 0
    error_message = "No operational services or credentials."
  }
}

run "reject_cidr_peer" {
  command = plan
  variables {
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
      proxy_check = { host = "rystem-lab-health-acceptance.azurewebsites.net", peers = ["10.0.0.0/8"] }
    }
  }
  expect_failures = [var.app_service_health]
}

run "reject_unrelated_hostname" {
  command = plan
  variables {
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
      proxy_check = { host = "other.azurewebsites.net", peers = ["10.1.2.3"] }
    }
  }
  expect_failures = [var.app_service_health]
}

run "reject_combined_database_proxy" {
  command = plan
  variables {
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
      database_check = true
      proxy_check = { host = "rystem-lab-health-acceptance.azurewebsites.net", peers = ["10.1.2.3"] }
    }
  }
  expect_failures = [var.app_service_health]
}
