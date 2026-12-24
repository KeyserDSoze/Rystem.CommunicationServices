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
  blob_storage = { name = "rystemlabstorage", replication = "ZRS" }
  vault = {
    name = "rystem-lab-vault"
    tenant_id = "22222222-2222-4222-8222-222222222222"
    operator_group_id = "33333333-3333-4333-8333-333333333333"
  }
}

run "default_absent" {
  command = plan
  assert {
    condition = length(azurerm_storage_container.app_service_keyring) == 0 && length(azurerm_user_assigned_identity.app_service_keyring) == 0
    error_message = "No acceptance ring without explicit selection."
  }
}

run "isolated_keyring" {
  command = plan
  variables {
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
      keyring_check = { suffix = "lab", key_version = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
    }
    shared_data_protection = {
      container_name = "private-keys"
      application_name = "rystem-production"
      key_name = "production-wrap"
      key_version = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
    }
  }
  assert {
    condition = local.app_service_keyring_create && !local.app_service_database_create && length(one(azurerm_linux_web_app.health[0].identity).identity_ids) == 2 && length(azurerm_user_assigned_identity.database) == 0
    error_message = "Only pull and acceptance-ring identity attachments."
  }
  assert {
    condition = azurerm_storage_container.app_service_keyring[0].name == "acceptance-lab-keys" && azurerm_storage_container.app_service_keyring[0].container_access_type == "private" && azurerm_storage_container.app_service_keyring[0].name != azurerm_storage_container.data_protection[0].name
    error_message = "Separate private acceptance container."
  }
  assert {
    condition = toset(one(azurerm_role_definition.app_service_keyring_blob[0].permissions).data_actions) == toset(["Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read","Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write"]) && azurerm_role_assignment.app_service_keyring_key[0].role_definition_name == "Key Vault Crypto Service Encryption User"
    error_message = "No delete or account grants; dedicated key crypto role."
  }
  assert {
    condition = output.app_service_health_acceptance.runtime_profile == "KeyRingCheck" && azurerm_linux_web_app.health[0].app_settings["DataProtection__Azure__KeyName"] == "acceptance-lab-wrap" && azurerm_linux_web_app.health[0].app_settings["Administration__Enabled"] == "false" && !contains(keys(azurerm_linux_web_app.health[0].app_settings),"ConnectionStrings__Postgres")
    error_message = "Explicit minimal key ring mode; no database or operational settings."
  }
}

run "reject_operational_ring_collision" {
  command = plan
  variables {
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
      keyring_check = { suffix = "lab", key_version = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
    }
    shared_data_protection = {
      container_name = "private-keys"
      application_name = "rystem-production"
      key_name = "ACCEPTANCE-LAB-WRAP"
      key_version = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
    }
  }
  expect_failures = [terraform_data.app_service_health_gate]
}

run "reject_artifact_container_collision" {
  command = plan
  variables {
    artifact_container_name = "acceptance-lab-keys"
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
      keyring_check = { suffix = "lab", key_version = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
    }
  }
  expect_failures = [terraform_data.app_service_health_gate]
}

run "reject_missing_vault" {
  command = plan
  variables {
    vault = null
    app_service_health = {
      name = "rystem-lab-health-acceptance"
      image_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      sku_name = "P0v3"
      keyring_check = { suffix = "lab", key_version = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
    }
  }
  expect_failures = [terraform_data.app_service_health_gate]
}
