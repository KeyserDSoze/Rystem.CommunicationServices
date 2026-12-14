mock_provider "azurerm" {}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
  blob_storage    = { name = "rystemlabstorage", replication = "ZRS" }
  vault = {
    name              = "rystem-lab-vault"
    tenant_id         = "22222222-2222-4222-8222-222222222222"
    operator_group_id = "33333333-3333-4333-8333-333333333333"
  }
}

run "default_absent" {
  command = plan
  assert {
    condition     = length(azurerm_user_assigned_identity.data_protection) == 0 && length(azurerm_role_assignment.data_protection_key) == 0
    error_message = "Key ring is opt-in."
  }
}

run "separate_ring_and_wrap_grants" {
  command = plan
  variables {
    shared_data_protection = {
      container_name   = "private-keys"
      application_name = "rystem-synthetic"
      key_name         = "wrapping-key"
      key_version      = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
    artifact_container_name = "opaque-artifacts"
  }
  assert {
    condition     = azurerm_storage_container.data_protection[0].container_access_type == "private" && azurerm_storage_container.data_protection[0].name != azurerm_storage_container.artifact[0].name
    error_message = "A dedicated private key-ring container is required."
  }
  assert {
    condition     = azurerm_role_assignment.data_protection_key[0].role_definition_name == "Key Vault Crypto Service Encryption User" && length(azurerm_role_assignment.data_protection_blob) == 1
    error_message = "Separate wrap/unwrap and blob grants required."
  }
  assert {
    condition = toset(one(azurerm_role_definition.data_protection_blob[0].permissions).data_actions) == toset([
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read",
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write"
    ])
    error_message = "No delete or account permissions for the ring."
  }
}

run "reject_shared_container" {
  command = plan
  variables {
    shared_data_protection = {
      container_name = "opaque-artifacts"
      application_name = "rystem-synthetic"
      key_name = "wrapping-key"
      key_version = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
    artifact_container_name = "opaque-artifacts"
  }
  expect_failures = [terraform_data.dp_gate]
}

run "reject_missing_vault" {
  command = plan
  variables {
    vault = null
    shared_data_protection = {
      container_name = "private-keys"
      application_name = "rystem-synthetic"
      key_name = "wrapping-key"
      key_version = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
  }
  expect_failures = [terraform_data.dp_gate]
}
