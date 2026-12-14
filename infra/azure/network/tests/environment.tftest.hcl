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
    condition     = length(azurerm_container_app_environment.internal) == 0 && length(azurerm_log_analytics_workspace.this) == 0 && length(azurerm_application_insights.this) == 0
    error_message = "Environment and monitoring are opt-in."
  }
}

run "private_environment_and_disconnected_monitoring" {
  command = plan
  variables {
    enable_container_apps_environment = true
    monitoring = { daily_quota_gb = 1 }
  }
  assert {
    condition     = azurerm_container_app_environment.internal[0].internal_load_balancer_enabled && azurerm_container_app_environment.internal[0].public_network_access == "Disabled"
    error_message = "The workload environment must be internal."
  }
  assert {
    condition     = azurerm_container_app_environment.internal[0].logs_destination == "none" && one(azurerm_container_app_environment.internal[0].workload_profile).workload_profile_type == "Consumption"
    error_message = "No automatic log export; explicitly use workload profiles."
  }
  assert {
    condition     = toset(keys(azurerm_private_dns_a_record.apps)) == toset(["@", "*"]) && !azurerm_private_dns_zone_virtual_network_link.apps[0].registration_enabled
    error_message = "Private environment DNS must cover apex and app hostnames."
  }
  assert {
    condition     = !azurerm_log_analytics_workspace.this[0].internet_ingestion_enabled && !azurerm_log_analytics_workspace.this[0].internet_query_enabled && !azurerm_log_analytics_workspace.this[0].local_authentication_enabled
    error_message = "No public ingestion or queries, and no local authentication."
  }
  assert {
    condition     = !azurerm_application_insights.this[0].internet_ingestion_enabled && !azurerm_application_insights.this[0].internet_query_enabled && azurerm_application_insights.this[0].local_authentication_disabled
    error_message = "Insights must also reject internet ingestion/query and local auth."
  }
  assert {
    condition     = azurerm_log_analytics_workspace.this[0].retention_in_days == 30 && azurerm_log_analytics_workspace.this[0].daily_quota_gb == 1
    error_message = "Retention and quota must be bounded."
  }
}
