mock_provider "azurerm" {}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
}

run "default_empty" {
  command = plan
  assert {
    condition = length(output.runtime_workload_inventory.workloads) == 0
    error_message = "Inventory does not select any app."
  }
}

run "truncate_without_double_hyphen" {
  command = plan
  variables {
    prefix = "abcdefghijklmnopqrstuv-x"
  }
  assert {
    condition = local.runtime_app_names["health"] == "abcdefghijklmnopqrstuv-health" && alltrue([for name in values(local.runtime_app_names) : length(name) < 32 && !strcontains(name,"--")])
    error_message = "Trim trailing hyphen at truncation boundary."
  }
}

run "worker_truncation_boundary" {
  command = plan
  variables {
    prefix = "abcdefghijklmnopqr-abc"
  }
  assert {
    condition = local.runtime_app_names["dns-refresh"] == "abcdefghijklmnopqr-dns-refresh"
    error_message = "Worker truncation is independently safe."
  }
}

run "reject_consecutive_hyphens" {
  command = plan
  variables {
    prefix = "rystem--lab"
  }
  expect_failures = [var.prefix]
}

run "reject_zero_image_digest" {
  command = plan
  variables {
    enable_workload_identities = true
    enable_container_apps_environment = true
    registry_name = "rystemlabregistry"
    health_application_digest = "sha256:0000000000000000000000000000000000000000000000000000000000000000"
  }
  expect_failures = [terraform_data.runtime_image_gate["health"]]
}
