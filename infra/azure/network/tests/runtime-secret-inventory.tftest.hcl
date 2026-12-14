mock_provider "azurerm" {}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix = "rystem-lab"
  location = "westeurope"
  vnet_cidr = "10.42.0.0/20"
}

run "default_empty" {
  command = plan
  assert {
    condition = length(output.runtime_secret_reference_inventory.pinned) == 0 && length(output.runtime_secret_reference_inventory.unbound_grants) == 0 && output.runtime_secret_reference_inventory.distinct_names
    error_message = "No implicit references."
  }
}

run "unbound_grants_are_not_pinned" {
  command = plan
  variables {
    vault = {
      name = "rystem-lab-vault"
      tenant_id = "22222222-2222-4222-8222-222222222222"
      operator_group_id = "44444444-4444-4444-8444-444444444444"
    }
    runtime_secret_names = { DkimWrappingKey = "synthetic-dkim", SmtpPassword = "synthetic-smtp" }
  }
  assert {
    condition = length(output.runtime_secret_reference_inventory.pinned) == 0 && length(output.runtime_secret_reference_inventory.unbound_grants) == 2 && output.runtime_secret_reference_inventory.distinct_names
    error_message = "Name-scoped grants do not imply configured runtime version or activation."
  }
}

run "reject_zero_collector_secret_version" {
  command = plan
  variables {
    enable_workload_identities = true
    enable_container_apps_environment = true
    registry_name = "rystemlabregistry"
    vault = {
      name = "rystem-lab-vault"
      tenant_id = "22222222-2222-4222-8222-222222222222"
      operator_group_id = "44444444-4444-4444-8444-444444444444"
    }
    metrics_collector = {
      image_digest = "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
      tls_secrets = {
        server-crt = { name = "synthetic-metrics-cert", version = "00000000000000000000000000000000" }
        server-key = { name = "synthetic-metrics-key", version = "22222222222222222222222222222222" }
      }
    }
  }
  expect_failures = [var.metrics_collector]
}
