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
    condition = length(azurerm_monitor_private_link_scope.this) == 0 && length(azurerm_private_dns_zone.monitor) == 0 && length(azurerm_private_dns_zone.blob) == 0
    error_message = "Private monitoring is explicitly opt-in."
  }
}

run "private_only_with_shared_blob_dns" {
  command = plan
  variables {
    monitoring = { daily_quota_gb = 1 }
    enable_monitor_private_link = true
    blob_storage = { name = "rystemlabstorage", replication = "LRS" }
  }
  assert {
    condition = azurerm_monitor_private_link_scope.this[0].ingestion_access_mode == "PrivateOnly" && azurerm_monitor_private_link_scope.this[0].query_access_mode == "PrivateOnly"
    error_message = "Both Monitor access modes must remain private."
  }
  assert {
    condition = length(azurerm_monitor_private_link_scoped_service.workspace) == 1 && length(azurerm_monitor_private_link_scoped_service.insights) == 1
    error_message = "Only the dedicated workspace and Insights are scoped."
  }
  assert {
    condition = length(azurerm_private_dns_zone.monitor) == 4 && length(azurerm_private_dns_zone.blob) == 1 && azurerm_private_dns_zone.blob[0].name == "privatelink.blob.core.windows.net"
    error_message = "Five distinct DNS zones; reuse Blob zone."
  }
  assert {
    condition = toset(one(azurerm_private_endpoint.monitor[0].private_service_connection).subresource_names) == toset(["azuremonitor"]) && length(one(azurerm_private_endpoint.monitor[0].private_dns_zone_group).private_dns_zone_ids) == 5
    error_message = "Monitor endpoint uses all five private DNS zones."
  }
}

run "monitor_without_storage_account" {
  command = plan
  variables {
    monitoring = { daily_quota_gb = 1 }
    enable_monitor_private_link = true
  }
  assert {
    condition = length(azurerm_private_dns_zone.blob) == 1 && length(azurerm_private_dns_zone_virtual_network_link.blob) == 1 && length(azurerm_storage_account.blob) == 0 && length(azurerm_private_endpoint.blob) == 0
    error_message = "Share the Blob DNS zone without creating an unnecessary storage account."
  }
}

run "reject_missing_monitoring" {
  command = plan
  variables {
    enable_monitor_private_link = true
  }
  expect_failures = [terraform_data.monitor_link_gate]
}
