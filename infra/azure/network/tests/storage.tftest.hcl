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
    condition     = length(azurerm_storage_account.blob) == 0
    error_message = "Blob account provisioning must be explicit."
  }
}

run "private_blob_account" {
  command = plan
  variables {
    blob_storage = {
      name        = "rystemlabstorage"
      replication = "ZRS"
    }
  }
  assert {
    condition     = !azurerm_storage_account.blob[0].public_network_access_enabled && !azurerm_storage_account.blob[0].allow_nested_items_to_be_public && !azurerm_storage_account.blob[0].shared_access_key_enabled
    error_message = "No public, anonymous or shared-key access."
  }
  assert {
    condition     = azurerm_storage_account.blob[0].https_traffic_only_enabled && azurerm_storage_account.blob[0].min_tls_version == "TLS1_2" && azurerm_storage_account.blob[0].default_to_oauth_authentication && !azurerm_storage_account.blob[0].cross_tenant_replication_enabled
    error_message = "TLS, OAuth and tenant replication restrictions are required."
  }
  assert {
    condition     = one(azurerm_storage_account.blob[0].blob_properties).versioning_enabled && one(one(azurerm_storage_account.blob[0].blob_properties).delete_retention_policy).days == 30 && one(one(azurerm_storage_account.blob[0].blob_properties).container_delete_retention_policy).days == 30
    error_message = "Blob versioning and 30-day soft delete are required."
  }
  assert {
    condition     = azurerm_private_dns_zone.blob[0].name == "privatelink.blob.core.windows.net" && !azurerm_private_dns_zone_virtual_network_link.blob[0].registration_enabled
    error_message = "Blob private DNS must not autoregister VMs."
  }
}

run "reject_unknown_replication" {
  command = plan
  variables {
    blob_storage = {
      name        = "rystemlabstorage"
      replication = "invalid"
    }
  }
  expect_failures = [var.blob_storage]
}
