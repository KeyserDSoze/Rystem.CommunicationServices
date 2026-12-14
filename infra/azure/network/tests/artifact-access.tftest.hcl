mock_provider "azurerm" {}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
  blob_storage = {
    name        = "rystemlabstorage"
    replication = "ZRS"
  }
}

run "default_absent" {
  command = plan
  assert {
    condition     = length(azurerm_storage_container.artifact) == 0 && length(azurerm_role_assignment.artifact) == 0
    error_message = "Artifact access is opt-in."
  }
}

run "private_scoped_container" {
  command = plan
  variables {
    artifact_container_name = "opaque-artifacts"
  }
  assert {
    condition     = azurerm_storage_container.artifact[0].container_access_type == "private" && length(azurerm_user_assigned_identity.artifact) == 1
    error_message = "Dedicated identity and private container required."
  }
  assert {
    condition = toset(one(azurerm_role_definition.artifact[0].permissions).data_actions) == toset([
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read",
      "Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write"
    ]) && length(one(azurerm_role_definition.artifact[0].permissions).actions) == 0
    error_message = "Only explicit blob data actions; no delete or management grants."
  }
}

run "invalid_container_name" {
  command = plan
  variables {
    artifact_container_name = "bad--name"
  }
  expect_failures = [var.artifact_container_name]
}
