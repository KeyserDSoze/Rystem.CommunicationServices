mock_provider "azurerm" {
  source          = "./tests/mocks"
  override_during = plan
}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
  enable_workload_identities         = true
  enable_container_apps_environment = true
  registry_name                    = "rystemlabregistry"
  postgres = {
    name             = "rystem-lab-postgres"
    tenant_id        = "22222222-2222-4222-8222-222222222222"
    admin_group_id   = "33333333-3333-4333-8333-333333333333"
    admin_group_name = "Synthetic DB operators"
    sku_name         = "GP_Standard_D2ds_v5"
    storage_mb       = 65536
  }
  vault = {
    name              = "rystem-lab-vault"
    tenant_id         = "22222222-2222-4222-8222-222222222222"
    operator_group_id = "44444444-4444-4444-8444-444444444444"
  }
  blob_storage = {
    name        = "rystemlabstorage"
    replication = "ZRS"
  }
  monitoring = { daily_quota_gb = 1 }
  database_capabilities = ["Postgres", "PostgresTenant", "PostgresApiKeyIngress", "PostgresApiKeyAuthentication", "PostgresApiKeySendAuthorization", "PostgresEmailOutbox", "PostgresOutboxStatus", "PostgresDnsWorker", "PostgresOutboxRetention", "PostgresOutboxWorker", "PostgresDkimSigning", "PostgresFeedbackCorrelation", "PostgresRecipientBounce"]
  runtime_secret_names = {
    DkimWrappingKey = "synthetic-dkim"
    SmtpPassword = "synthetic-smtp"
    DataProtectionCertificatePassword = "synthetic-dp"
  }
  artifact_container_name = "opaque-artifacts"
  health_application_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  shared_data_protection = {
    container_name   = "private-keys"
    application_name = "rystem-synthetic"
    key_name         = "wrapping-key"
    key_version      = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  }
  database_application = {
    image_digest   = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
    dns_resolver   = "10.42.3.4"
    require_dns_ad = true
  }
}

run "all_optional_runtime_foundations" {
  command = plan

  assert {
    condition     = length(azurerm_user_assigned_identity.database) == 13 && length(azurerm_user_assigned_identity.secret_reader) == 1 && length(azurerm_user_assigned_identity.artifact) == 1
    error_message = "Database, artifact and secret identities must remain independently provisioned."
  }

  assert {
    condition = length(distinct(concat(
      [for identity in azurerm_user_assigned_identity.database : identity.name],
      [for identity in azurerm_user_assigned_identity.workload : identity.name],
      [azurerm_user_assigned_identity.secret_reader[0].name, azurerm_user_assigned_identity.artifact[0].name, azurerm_user_assigned_identity.data_protection[0].name]
    ))) == 18
    error_message = "Every identity name must be distinct."
  }

  assert {
    condition     = length(azurerm_role_assignment.runtime_secret) == 3 && length(azurerm_role_assignment.artifact) == 1 && length(azurerm_role_assignment.registry_pull) == 1 && length(azurerm_role_assignment.vault_operator) == 1
    error_message = "All grants must remain explicit and separated."
  }

  assert {
    condition     = length(azurerm_container_app.health) == 1 && length(one(azurerm_container_app.health[0].identity).identity_ids) == 1 && length(azurerm_container_app.health[0].ingress) == 0
    error_message = "Even with all data services selected, the acceptance app must retain only its pull identity and no ingress."
  }

  assert {
    condition = alltrue([for setting in one(one(azurerm_container_app.health[0].template).container).env :
      !startswith(setting.name,"ConnectionStrings") &&
      !startswith(setting.name,"DatabaseAuthentication") &&
      !startswith(setting.name,"ArtifactStorage") &&
      !startswith(setting.name,"KeyVaultSecrets__References") &&
      !startswith(setting.name,"DataProtection__")
    ])
    error_message = "Provisioning identities must not automatically activate data access."
  }

  assert {
    condition     = length(azurerm_container_app.database) == 1 && length(one(azurerm_container_app.database[0].identity).identity_ids) == 4 && length(azurerm_container_app.database[0].ingress) == 0
    error_message = "Database acceptance workload uses only four required identities and no ingress."
  }

  assert {
    condition     = azurerm_storage_container.data_protection[0].name != azurerm_storage_container.artifact[0].name && length(azurerm_role_assignment.data_protection_blob) == 1 && length(azurerm_role_assignment.data_protection_key) == 1
    error_message = "Key ring and artifact access remain separate."
  }

  assert {
    condition     = local.db_app_flags["EmailPublicApi__Enabled"] == "false" && local.db_app_flags["EmailDkim__Enabled"] == "false" && local.db_app_flags["Telemetry__MetricsEnabled"] == "false" && local.db_app_flags["KeyVaultSecrets__Mode"] == "Disabled"
    error_message = "Selecting all foundations never automatically enables dispatch, secret loading or telemetry."
  }

  assert {
    condition     = !azurerm_storage_account.blob[0].public_network_access_enabled && !azurerm_storage_account.blob[0].shared_access_key_enabled && !azurerm_key_vault.this[0].public_network_access_enabled && !azurerm_postgresql_flexible_server.this[0].public_network_access_enabled && !azurerm_container_registry.this[0].public_network_access_enabled
    error_message = "All backing services remain private."
  }
}


run "tls_portal_and_email_review_remain_isolated" {
  command = plan
  variables {
    database_application = {
      image_digest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      dns_resolver = "10.42.3.4"
      require_dns_ad = true
      tls = {
        pfx_secret_name = "synthetic-backend-pfx"
        pfx_secret_version = "11111111111111111111111111111111"
        password_secret_name = "synthetic-backend-password"
        password_secret_version = "22222222222222222222222222222222"
      }
    }
    admin_portal = {
      image_digest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      host = "admin.example.org"
      tls_secrets = {
        edge-crt = { name = "synthetic-edge-crt", version = "33333333333333333333333333333333" }
        edge-key = { name = "synthetic-edge-key", version = "44444444444444444444444444444444" }
        upstream-ca = { name = "synthetic-upstream-ca", version = "55555555555555555555555555555555" }
      }
    }
    email_candidate_profiles = ["api", "dispatch", "dns-refresh", "retention"]
  }

  assert {
    condition = length(distinct(concat(
      [for identity in azurerm_user_assigned_identity.database : identity.name],
      [for identity in azurerm_user_assigned_identity.workload : identity.name],
      [azurerm_user_assigned_identity.secret_reader[0].name, azurerm_user_assigned_identity.artifact[0].name, azurerm_user_assigned_identity.data_protection[0].name, azurerm_user_assigned_identity.backend_tls[0].name, azurerm_user_assigned_identity.portal_tls[0].name]
    ))) == 20
    error_message = "All 20 identity names, including both certificate readers, remain distinct."
  }

  assert {
    condition = length(azurerm_container_app.health[0].ingress) == 0 && !one(azurerm_container_app.database[0].ingress).external_enabled && !one(azurerm_container_app.portal[0].ingress).external_enabled
    error_message = "No public or VNet-wide app ingress in the combined acceptance scenario."
  }

  assert {
    condition = one(azurerm_container_app.database[0].ingress).exposed_port == 8443 && one(azurerm_container_app.portal[0].ingress).exposed_port == 9443
    error_message = "Backend and portal have separate TCP ingress ports."
  }

  assert {
    condition = length(one(azurerm_container_app.health[0].identity).identity_ids) == 1 && length(one(azurerm_container_app.database[0].identity).identity_ids) == 5 && length(one(azurerm_container_app.portal[0].identity).identity_ids) == 2
    error_message = "Provisioning all optional roles does not attach them to acceptance apps."
  }

  assert {
    condition = length(azurerm_role_assignment.backend_tls) == 2 && length(azurerm_role_assignment.portal_tls) == 3 && length(azurerm_container_app.database[0].secret) == 2 && length(azurerm_container_app.portal[0].secret) == 3
    error_message = "Both certificate readers use only their explicitly selected secret references."
  }

  assert {
    condition = length(local.email_candidate_required) == 11 && output.email_candidate_database_contract.review_only && alltrue([for value in values(output.email_candidate_database_contract.disabled_features) : value == "false"])
    error_message = "All candidate email profiles are review-only and disabled."
  }

  assert {
    condition = alltrue([for name, value in output.email_candidate_database_contract.disabled_features : local.db_app_flags[name] == value])
    error_message = "The database acceptance app never activates candidate email features."
  }
}


run "explicit_split_workloads" {
  command = plan
  variables {
    database_application = {
      image_digest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
      dns_resolver = "10.42.3.4"
      require_dns_ad = true
      tls = {
        pfx_secret_name = "synthetic-backend-pfx"
        pfx_secret_version = "11111111111111111111111111111111"
        password_secret_name = "synthetic-backend-password"
        password_secret_version = "22222222222222222222222222222222"
      }
    }
    admin_portal = {
      image_digest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
      host = "admin.example.org"
      tls_secrets = {
        edge-crt = { name = "synthetic-edge-crt", version = "33333333333333333333333333333333" }
        edge-key = { name = "synthetic-edge-key", version = "44444444444444444444444444444444" }
        upstream-ca = { name = "synthetic-upstream-ca", version = "55555555555555555555555555555555" }
      }
    }
    email_candidate_profiles = ["api", "dispatch", "dns-refresh", "retention"]

    runtime_secret_names = { DkimWrappingKey = "synthetic-dkim", SmtpPassword = "synthetic-smtp" }
    email_api_application = {
      image_digest = "sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
      dns_resolver = "10.42.3.4"
      pfx_secret_name = "synthetic-api-pfx"
      pfx_secret_version = "66666666666666666666666666666666"
      password_secret_name = "synthetic-api-password"
      password_secret_version = "77777777777777777777777777777777"
    }
    email_worker_applications = {
      dispatch = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
      dns-refresh = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
      retention = { image_digest = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", dns_resolver = "10.42.3.4", activate = true }
    }
    email_edge = {
      image_digest = "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
      host = "mail.example.org"
      tls_secrets = {
        edge-crt = { name = "synthetic-mail-crt", version = "33333333333333333333333333333333" }
        edge-key = { name = "synthetic-mail-key", version = "44444444444444444444444444444444" }
        upstream-ca = { name = "synthetic-mail-upstream", version = "55555555555555555555555555555555" }
      }
    }
    metrics_collector = {
      image_digest = "sha256:abababababababababababababababababababababababababababababababab"
      tls_secrets = {
        server-crt = { name = "synthetic-metrics-cert", version = "11111111111111111111111111111111" }
        server-key = { name = "synthetic-metrics-key", version = "22222222222222222222222222222222" }
      }
      client_ca = { name = "synthetic-metrics-client-ca", version = "33333333333333333333333333333333" }
    }
    metrics_publisher_credentials = {
      api = {
        pfx = { name = "synthetic-api-metrics-pfx", version = "44444444444444444444444444444444" }
        password = { name = "synthetic-api-metrics-password", version = "55555555555555555555555555555555" }
      }
      dispatch = {
        pfx = { name = "synthetic-dispatch-metrics-pfx", version = "66666666666666666666666666666666" }
        password = { name = "synthetic-dispatch-metrics-password", version = "77777777777777777777777777777777" }
      }
    }
    # Synthetic base64 shape only; the application must validate a real CA.
    aggregate_telemetry = { collector_host = "rystem-lab-metrics", profiles = ["api", "dispatch"], collector_ca_base64 = "Y2VydA==" }
    dispatch_relay = {
      host = "smtp.example.test"
      port = 587
      tls = "StartTls"
      username = "synthetic"
      dsn_return_path = "feedback@example.test"
      wrapping_key_id = "synthetic-v1"
      dkim_secret_version = "11111111111111111111111111111111"
      smtp_secret_version = "22222222222222222222222222222222"
    }
  }

  assert {
    condition = length(distinct(concat(
      [for identity in azurerm_user_assigned_identity.database : identity.name],
      [for identity in azurerm_user_assigned_identity.workload : identity.name],
      [azurerm_user_assigned_identity.secret_reader[0].name, azurerm_user_assigned_identity.artifact[0].name, azurerm_user_assigned_identity.data_protection[0].name, azurerm_user_assigned_identity.backend_tls[0].name, azurerm_user_assigned_identity.portal_tls[0].name, azurerm_user_assigned_identity.email_api_tls[0].name, azurerm_user_assigned_identity.email_edge_tls[0].name, azurerm_user_assigned_identity.metrics_tls[0].name],
      [for identity in azurerm_user_assigned_identity.metrics_publisher : identity.name]
    ))) == 25
    error_message = "All 25 identity resource names are distinct."
  }

  assert {
    condition = length(azurerm_container_app.health) == 1 && length(azurerm_container_app.database) == 1 && length(azurerm_container_app.portal) == 1 && length(azurerm_container_app.email_api) == 1 && length(azurerm_container_app.email_worker) == 3 && length(azurerm_container_app.email_edge) == 1 && length(azurerm_container_app.metrics) == 1
    error_message = "Nine independent acceptance workloads only under explicit configuration."
  }

  assert {
    condition = !one(azurerm_container_app.database[0].ingress).external_enabled && !one(azurerm_container_app.portal[0].ingress).external_enabled && !one(azurerm_container_app.email_api[0].ingress).external_enabled && !one(azurerm_container_app.email_edge[0].ingress).external_enabled && !one(azurerm_container_app.metrics[0].ingress).external_enabled && length(azurerm_container_app.health[0].ingress) == 0 && alltrue([for app in azurerm_container_app.email_worker : length(app.ingress) == 0])
    error_message = "No public or VNet-wide app ingress; workers have none."
  }

  assert {
    condition = length(toset([one(azurerm_container_app.database[0].ingress).exposed_port,one(azurerm_container_app.portal[0].ingress).exposed_port,one(azurerm_container_app.email_api[0].ingress).exposed_port,one(azurerm_container_app.email_edge[0].ingress).exposed_port,one(azurerm_container_app.metrics[0].ingress).exposed_port])) == 5
    error_message = "Five distinct internal TCP ports."
  }

  assert {
    condition = local.db_app_flags["HostRuntime__Profile"] == "Administration" && local.email_api_flags["HostRuntime__Profile"] == "EmailApi" && local.db_app_flags["EmailPublicApi__Enabled"] == "false" && local.email_api_flags["EmailOutbox__DispatchEnabled"] == "false" && alltrue([for flags in values(local.worker_flags) : flags["EmailPublicApi__Enabled"] == "false"])
    error_message = "Admin, API and worker feature boundaries remain explicit."
  }

  assert {
    condition = length(azurerm_role_assignment.runtime_secret) == 2 && length(azurerm_role_assignment.email_api_tls) == 2 && local.worker_flags["dispatch"]["KeyVaultSecrets__Mode"] == "VersionPinned" && local.worker_flags["dns-refresh"]["EmailDns__RefreshDkim"] == "true" && local.worker_flags["dns-refresh"]["EmailDkim__Enabled"] == "false"
    error_message = "Only dispatch loads DKIM and SMTP secret values, DNS refresh uses public key data."
  }

  assert {
    condition = length(one(azurerm_container_app.email_api[0].identity).identity_ids) == 10 && length(one(azurerm_container_app.email_worker["dispatch"].identity).identity_ids) == 7 && length(one(azurerm_container_app.email_worker["dns-refresh"].identity).identity_ids) == 4 && length(one(azurerm_container_app.email_worker["retention"].identity).identity_ids) == 4
    error_message = "Capability-specific attachments, with existing auth/tenant guards."
  }

  assert {
    condition = output.email_candidate_database_contract.review_only && alltrue([for value in values(output.email_candidate_database_contract.disabled_features) : value == "false"])
    error_message = "Review contract remains disabled independently of explicit app selection."
  }

  assert {
    condition = length(one(azurerm_container_app.email_edge[0].identity).identity_ids) == 2 && length(one(azurerm_container_app.metrics[0].identity).identity_ids) == 2 && length(azurerm_role_assignment.email_edge_tls) == 3 && length(azurerm_role_assignment.metrics_tls) == 3
    error_message = "Email edge and metrics collector attach only pull plus independent certificate identities."
  }

  assert {
    condition = local.email_api_flags["Telemetry__MetricsEnabled"] == "true" && local.worker_flags["dispatch"]["Telemetry__MetricsEnabled"] == "true" && local.worker_flags["retention"]["Telemetry__MetricsEnabled"] == "false" && local.worker_flags["dns-refresh"]["Telemetry__MetricsEnabled"] == "false" && local.db_app_flags["Telemetry__MetricsEnabled"] == "false" && local.health_app_flags["Telemetry__MetricsEnabled"] == "false"
    error_message = "Only selected existing publishers enable metrics."
  }

  assert {
    condition = output.runtime_workload_inventory.review_only && length(output.runtime_workload_inventory.workloads) == 9 && length(distinct([for item in values(output.runtime_workload_inventory.workloads) : item.app_name])) == 9 && output.runtime_workload_inventory.workloads["metrics-collector"].repository == "rystem/metrics-collector" && output.runtime_workload_inventory.workloads["email-edge"].visibility == "environment"
    error_message = "Nine distinct requested workload names and correct fixed repository/visibility metadata."
  }

  assert {
    condition = toset(keys(azurerm_user_assigned_identity.metrics_publisher)) == toset(["api","dispatch"]) && length(azurerm_role_assignment.metrics_publisher) == 4 && length(azurerm_container_app.email_api[0].secret) == 4 && length(azurerm_container_app.email_worker["dispatch"].secret) == 2 && length(azurerm_container_app.email_worker["retention"].secret) == 0 && length(azurerm_container_app.email_worker["dns-refresh"].secret) == 0 && output.metrics_collector_acceptance.client_certificate_required
    error_message = "Only selected API/dispatch publishers receive independent mTLS secret pairs; collector receives client CA."
  }

  assert {
    condition = output.runtime_secret_reference_inventory.review_only && output.runtime_secret_reference_inventory.distinct_names && length(output.runtime_secret_reference_inventory.pinned) == 19 && length(output.runtime_secret_reference_inventory.unbound_grants) == 0
    error_message = "All 19 versioned references and no unbound grants in the explicit split topology."
  }
  assert {
    condition = output.runtime_secret_reference_inventory.pinned["email-api/metrics-client-pfx"].identity == "rystem-lab-metrics-api-client" && output.runtime_secret_reference_inventory.pinned["dispatch/SmtpPassword"].identity == "rystem-lab-secret-reader" && output.runtime_secret_reference_inventory.pinned["metrics-collector/client-ca"].workload == "metrics-collector"
    error_message = "Reference ownership matches the dedicated credential boundaries."
  }
}
