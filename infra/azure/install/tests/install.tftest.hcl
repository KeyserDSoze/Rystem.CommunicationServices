mock_provider "azurerm" {
  source          = "./tests/mocks"
  override_during = plan
}

variables {
  subscription_id    = "11111111-1111-4111-8111-111111111111"
  location           = "westeurope"
  name               = "acme-mail"
  operator_ip_ranges = ["203.0.113.10/32", "198.51.100.0/24"]
}

run "foundation_only" {
  command = plan

  assert {
    condition     = length(azurerm_container_app.app) == 0 && length(azurerm_container_app_job.job) == 0
    error_message = "Without images only the foundation exists."
  }

  assert {
    condition     = !azurerm_postgresql_flexible_server.this.public_network_access_enabled && !azurerm_postgresql_flexible_server.this.authentication[0].password_auth_enabled && azurerm_postgresql_flexible_server.this.authentication[0].active_directory_auth_enabled
    error_message = "The database is private and accepts Entra tokens only."
  }

  assert {
    condition     = azurerm_postgresql_flexible_server.this.sku_name == "B_Standard_B1ms" && azurerm_postgresql_flexible_server.this.backup_retention_days == 35
    error_message = "Economy database with full point-in-time retention."
  }

  assert {
    condition     = !azurerm_key_vault.this.public_network_access_enabled && azurerm_key_vault.this.purge_protection_enabled && azurerm_key_vault.this.rbac_authorization_enabled
    error_message = "The vault is private, purge protected and uses RBAC."
  }

  assert {
    condition     = !azurerm_storage_account.this.public_network_access_enabled && !azurerm_storage_account.this.shared_access_key_enabled && azurerm_storage_account.this.blob_properties[0].versioning_enabled
    error_message = "Key ring storage is private, keyless and versioned."
  }

  assert {
    condition     = azurerm_container_registry.this.sku == "Basic" && !azurerm_container_registry.this.admin_enabled && !azurerm_container_registry.this.anonymous_pull_enabled
    error_message = "The registry only allows Entra authenticated access."
  }

  assert {
    condition     = !azurerm_container_app_environment.this.internal_load_balancer_enabled && azurerm_container_app_environment.this.infrastructure_subnet_id == azurerm_subnet.apps.id
    error_message = "Public ingress from an environment inside the VNet, without a gateway or VPN."
  }

  assert {
    condition     = length(azurerm_private_endpoint.data) == 2 && length(azurerm_private_dns_zone.this) == 3
    error_message = "Private endpoints for vault and blob, private DNS for them and PostgreSQL."
  }

  assert {
    condition     = length(azurerm_user_assigned_identity.capability) == 14
    error_message = "One identity per database capability, so the shared grant files apply unchanged."
  }

  assert {
    condition     = azurerm_postgresql_flexible_server_active_directory_administrator.provisioner.principal_type == "ServicePrincipal"
    error_message = "The provisioning identity administers the database."
  }

  assert {
    condition     = jsondecode(azurerm_resource_group_template_deployment.data_protection_key.template_content).resources[0].type == "Microsoft.KeyVault/vaults/keys" && local.data_protection_key_version == "cccccccccccccccccccccccccccccccc"
    error_message = "The wrapping key is created through the management plane and pinned."
  }

  assert {
    condition     = output.resource_group_name == "acme-mail-rg" && output.deployment.images == null && output.deployment.app_release == null
    error_message = "Outputs describe an empty installation."
  }
}

run "jobs_after_images" {
  command = plan
  variables {
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
    }
  }

  assert {
    condition     = length(azurerm_container_app.app) == 0 && toset(keys(azurerm_container_app_job.job)) == toset(["seed", "db-prepare", "db-migrate", "db-grant"])
    error_message = "Jobs run before any serving workload exists."
  }

  assert {
    condition     = alltrue([for job in azurerm_container_app_job.job : length(job.manual_trigger_config) == 1 && job.template[0].container[0].image == "${azurerm_container_registry.this.login_server}/rystem/${local.jobs[job.name == "acme-mail-seed" ? "seed" : trimprefix(job.name, "acme-mail-")].repository}@${local.jobs[job.name == "acme-mail-seed" ? "seed" : trimprefix(job.name, "acme-mail-")].digest}"])
    error_message = "Manual one-shot jobs from digest-pinned private images."
  }

  assert {
    condition     = toset(local.jobs["db-migrate"].identities) == toset(["pull", "owner"]) && toset(local.jobs["db-grant"].identities) == toset(["pull", "owner"]) && toset(local.jobs["db-prepare"].identities) == toset(["pull", "owner", "admin"]) && toset(local.jobs["seed"].identities) == toset(["pull", "seed"])
    error_message = "Privileged identities are attached only to the job that needs them."
  }

  assert {
    condition     = local.jobs["db-migrate"].env["Administration__InitializeOnly"] == "true" && strcontains(local.jobs["db-migrate"].env["ConnectionStrings__Postgres"], "Username=rystem_owner;") && strcontains(local.jobs["db-migrate"].env["ConnectionStrings__Postgres"], "SSL Mode=VerifyFull") && !strcontains(local.jobs["db-migrate"].env["ConnectionStrings__Postgres"], "Password")
    error_message = "Migration runs as the schema owner with a token over verified TLS."
  }

  assert {
    condition     = one([for item in azurerm_container_app_job.job["db-migrate"].secret : item.key_vault_secret_id]) == "https://vault.vault.azure.net/secrets/initial-admin-password" && one([for item in azurerm_container_app_job.job["db-migrate"].secret : item.value]) == null
    error_message = "The initial password comes from the vault, never from Terraform."
  }

  assert {
    condition     = length(split(" ", local.jobs["db-prepare"].env["PRINCIPALS"])) == 15 && strcontains(local.jobs["db-prepare"].env["PRINCIPALS"], "rystem_owner=")
    error_message = "Owner and every capability role are mapped to their identity."
  }

  assert {
    condition     = length(azurerm_role_assignment.app_secret) == 0
    error_message = "Workload secret access is granted only once the secrets exist."
  }
}

run "public_applications" {
  command = plan
  variables {
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
    }
    app_release = {
      images = {
        application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
        api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
        resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
        database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
        seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      }
      secret_versions = {
        dkim-wrapping-key    = "00000000000000000000000000000001"
        relay-credential-key = "00000000000000000000000000000002"
        dns-credential-key   = "00000000000000000000000000000003"
        backend-ca           = "00000000000000000000000000000004"
        backend-pfx          = "00000000000000000000000000000005"
        backend-pfx-password = "00000000000000000000000000000006"
      }
    }
  }

  assert {
    condition     = toset(keys(azurerm_container_app.app)) == toset(["portal", "api", "dispatch", "dns", "retention"])
    error_message = "Portal, API and three workers."
  }

  assert {
    condition     = azurerm_container_app.app["portal"].ingress[0].external_enabled && toset([for rule in azurerm_container_app.app["portal"].ingress[0].ip_security_restriction : rule.ip_address_range]) == toset(["203.0.113.10/32", "198.51.100.0/24"]) && alltrue([for rule in azurerm_container_app.app["portal"].ingress[0].ip_security_restriction : rule.action == "Allow"])
    error_message = "The portal admits only the operator addresses."
  }

  assert {
    condition     = azurerm_container_app.app["api"].ingress[0].external_enabled && length(azurerm_container_app.app["api"].ingress[0].ip_security_restriction) == 0
    error_message = "The API is public."
  }

  assert {
    condition     = alltrue([for name in ["portal", "api"] : azurerm_container_app.app[name].ingress[0].target_port == 8080 && !azurerm_container_app.app[name].ingress[0].allow_insecure_connections && azurerm_container_app.app[name].ingress[0].transport == "http"])
    error_message = "HTTPS only, terminated by the platform in front of the edge sidecar."
  }

  assert {
    condition     = alltrue([for name in ["dispatch", "dns", "retention"] : length(azurerm_container_app.app[name].ingress) == 0])
    error_message = "Workers have no ingress."
  }

  assert {
    condition     = [for c in azurerm_container_app.app["portal"].template[0].container : c.name] == ["application", "edge", "resolver"] && [for c in azurerm_container_app.app["api"].template[0].container : c.name] == ["application", "edge"] && [for c in azurerm_container_app.app["dns"].template[0].container : c.name] == ["application", "resolver"]
    error_message = "Edge sidecars for public apps and a validating resolver where DNS is checked."
  }

  assert {
    condition = alltrue([for app in azurerm_container_app.app :
      contains(["0.25/0.5Gi", "0.5/1Gi"], "${sum([for c in app.template[0].container : c.cpu])}/${sum([for c in app.template[0].container : tonumber(trimsuffix(c.memory, "Gi"))])}Gi")
    ])
    error_message = "Each app uses a valid Consumption CPU and memory combination."
  }

  assert {
    condition = alltrue([for app in local.apps : alltrue([for capability in app.capabilities :
      strcontains(app.env["ConnectionStrings__${capability}"], "Host=server.postgres.database.azure.com;Database=rystem;Username=${local.capabilities[capability]};Search Path=rystem;SSL Mode=VerifyFull;") &&
      !strcontains(app.env["ConnectionStrings__${capability}"], "Password") &&
      app.env["DatabaseAuthentication__ManagedIdentityClientIds__${capability}"] != ""
    ])])
    error_message = "Every capability connects with its role, a token and verified TLS."
  }

  assert {
    condition     = local.apps["portal"].env["HostRuntime__Profile"] == "Administration" && local.apps["api"].env["HostRuntime__Profile"] == "EmailApi" && local.apps["dispatch"].env["HostRuntime__Profile"] == "Dispatch" && local.apps["dns"].env["HostRuntime__Profile"] == "DnsRefresh" && local.apps["retention"].env["HostRuntime__Profile"] == "Retention"
    error_message = "Each workload keeps its isolated runtime profile."
  }

  assert {
    condition     = jsonencode(local.apps["portal"].capabilities) == jsonencode(["Postgres", "PostgresTenant"]) && !contains(local.apps["api"].capabilities, "PostgresOutboxWorker") && !contains(local.apps["api"].capabilities, "PostgresDkimSigning") && toset(local.apps["dispatch"].capabilities) == toset(["Postgres", "PostgresTenant", "PostgresOutboxWorker", "PostgresDkimSigning"])
    error_message = "Least-privilege capabilities."
  }

  assert {
    condition     = jsonencode(local.apps["api"].secret_env) == jsonencode({ BackendTls__PfxBase64 = "backend-pfx", BackendTls__Password = "backend-pfx-password" }) && jsonencode(local.apps["api"].edge.secret_env) == jsonencode({ UPSTREAM_CA_PEM = "backend-ca" }) && length(local.apps["retention"].secret_env) == 0
    error_message = "The public API never receives signing or relay keys."
  }

  assert {
    condition = alltrue([for app in azurerm_container_app.app : alltrue([for item in app.secret :
      item.value == null && item.identity != null && can(regex("^https://vault\\.vault\\.azure\\.net/secrets/[a-z-]+/[0-9a-f]{32}$", item.key_vault_secret_id))
    ])])
    error_message = "Secrets are pinned vault references read by a managed identity."
  }

  assert {
    condition     = length(azurerm_role_assignment.app_secret) == 10 && alltrue([for grant in azurerm_role_assignment.app_secret : grant.role_definition_name == "Key Vault Secrets User" && strcontains(grant.scope, "/vaults/vault/secrets/")])
    error_message = "One scoped grant per workload and secret."
  }

  assert {
    condition     = local.apps["portal"].env["Administration__TrustedProxyAddress"] == "127.0.0.1" && local.apps["api"].env["EmailPublicApi__TrustedProxyAddress"] == "127.0.0.1" && local.apps["portal"].env["EmailDns__ResolverAddress"] == "127.0.0.1"
    error_message = "Only the sidecar is trusted for the client address; DNS is checked by the local resolver."
  }

  assert {
    condition     = local.apps["portal"].edge.public_host == "acme-mail-portal.calm-sea-00000000.westeurope.azurecontainerapps.io" && local.apps["portal"].env["Portal__PublicApiBaseUrl"] == "https://acme-mail-api.calm-sea-00000000.westeurope.azurecontainerapps.io"
    error_message = "Without a custom domain the platform host names are used."
  }

  assert {
    condition     = local.apps["portal"].env["DataProtection__Azure__KeyVersion"] == "cccccccccccccccccccccccccccccccc" && local.apps["portal"].env["DataProtection__Mode"] == "AzureBlobKeyVault" && local.apps["api"].env["DatabaseAuthentication__Mode"] == "AzureManagedIdentity" && !contains(keys(local.apps["api"].env), "DataProtection__Mode")
    error_message = "Only the portal uses the shared key ring."
  }

  assert {
    condition     = !contains(keys(local.apps["portal"].env), "EmailDns__Provisioning__Enabled") && length(azurerm_role_assignment.dns_zone) == 0
    error_message = "DNS provisioning is off unless zones are listed."
  }

  assert {
    condition = alltrue([for name in ["portal", "api"] :
      strcontains(local.nginx[name], "listen 8080 default_server;") &&
      strcontains(local.nginx[name], "server_name ${local.apps[name].edge.public_host};") &&
      strcontains(local.nginx[name], "if ($host != ${local.apps[name].edge.public_host}) { return 421; }") &&
      strcontains(local.nginx[name], "proxy_set_header Host ${local.apps[name].edge.public_host};") &&
      strcontains(local.nginx[name], "proxy_pass https://127.0.0.1:8443;") &&
      strcontains(local.nginx[name], "proxy_ssl_name application.internal;") &&
      strcontains(local.nginx[name], "proxy_ssl_verify on;") &&
      strcontains(local.nginx[name], "proxy_ssl_trusted_certificate /tmp/upstream-ca.crt;") &&
      strcontains(local.nginx[name], "real_ip_header X-Forwarded-For;") &&
      strcontains(local.nginx[name], "limit_req zone=") &&
      strcontains(local.nginx[name], "listen 8081;") &&
      !strcontains(local.nginx[name], "example.test") &&
      !strcontains(local.nginx[name], "/tls/") &&
      !strcontains(local.nginx[name], "ssl_certificate ") &&
      !strcontains(local.nginx[name], "-proxy.conf") &&
      !strcontains(local.nginx[name], "application:8443")
    ])
    error_message = "The reviewed edge configurations serve behind the platform ingress and verify the backend."
  }

  assert {
    condition     = strcontains(local.nginx["portal"], "if ($admin_route = denied) { return 404; }") && strcontains(local.nginx["portal"], "root /portal;") && !strcontains(local.nginx["api"], "/api/admin")
    error_message = "Admin routes stay allow-listed and never reach the public API edge."
  }

  assert {
    condition     = output.portal_url == "https://acme-mail-portal.calm-sea-00000000.westeurope.azurecontainerapps.io" && output.api_url == "https://acme-mail-api.calm-sea-00000000.westeurope.azurecontainerapps.io"
    error_message = "Operator URLs."
  }
}

run "templates_are_off_by_default" {
  command = plan
  variables {
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
    }
    app_release = {
      images = {
        application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
        api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
        resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
        database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
        seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      }
      secret_versions = {
        dkim-wrapping-key    = "00000000000000000000000000000001"
        relay-credential-key = "00000000000000000000000000000002"
        dns-credential-key   = "00000000000000000000000000000003"
        backend-ca           = "00000000000000000000000000000004"
        backend-pfx          = "00000000000000000000000000000005"
        backend-pfx-password = "00000000000000000000000000000006"
      }
    }
  }

  assert {
    condition     = alltrue([for app in local.apps : !contains(keys(app.env), "EmailTemplates__Enabled")])
    error_message = "No application switches templates on by itself."
  }

  assert {
    condition     = !strcontains(local.grant_sql, "rystem_api_key_outbox_template_enqueue")
    error_message = "The template send functions are not granted while templates are off."
  }
}

run "templates_switched_on" {
  command = plan
  variables {
    email_templates = true
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
    }
    app_release = {
      images = {
        application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
        api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
        resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
        database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
        seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      }
      secret_versions = {
        dkim-wrapping-key    = "00000000000000000000000000000001"
        relay-credential-key = "00000000000000000000000000000002"
        dns-credential-key   = "00000000000000000000000000000003"
        backend-ca           = "00000000000000000000000000000004"
        backend-pfx          = "00000000000000000000000000000005"
        backend-pfx-password = "00000000000000000000000000000006"
      }
      email_templates = true
    }
  }

  assert {
    condition     = alltrue([for name, app in local.apps : contains(["portal", "api"], name) ? try(app.env["EmailTemplates__Enabled"] == "true", false) : !contains(keys(app.env), "EmailTemplates__Enabled")])
    error_message = "The portal and the API, and only they, offer templates."
  }

  assert {
    condition     = strcontains(split("REVOKE ALL ON SCHEMA rystem FROM rystem_outbox_enqueue;", local.grant_sql)[1], "rystem.rystem_api_key_outbox_template_enqueue(")
    error_message = "The template send functions are granted after the revoke of their role."
  }

  assert {
    condition     = local.jobs["db-grant"].env["GRANT_SQL"] == local.grant_sql
    error_message = "The grant job applies these statements."
  }
}

run "templates_wait_for_the_release" {
  command = plan
  variables {
    email_templates = true
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
    }
    app_release = {
      images = {
        application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
        api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
        resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
        database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
        seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      }
      secret_versions = {
        dkim-wrapping-key    = "00000000000000000000000000000001"
        relay-credential-key = "00000000000000000000000000000002"
        dns-credential-key   = "00000000000000000000000000000003"
        backend-ca           = "00000000000000000000000000000004"
        backend-pfx          = "00000000000000000000000000000005"
        backend-pfx-password = "00000000000000000000000000000006"
      }
    }
  }

  assert {
    condition     = alltrue([for app in local.apps : !contains(keys(app.env), "EmailTemplates__Enabled")])
    error_message = "Running applications change only after the database grants: a release without templates stays as it is."
  }

  assert {
    condition     = strcontains(local.jobs["db-grant"].env["GRANT_SQL"], "rystem.rystem_api_key_outbox_template_enqueue(")
    error_message = "The grant job runs before the new release."
  }
}

run "custom_api_domain_and_azure_dns" {
  command = plan
  variables {
    api_hostname              = "api.example.com"
    dns_zone_id               = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/dns/providers/Microsoft.Network/dnsZones/example.com"
    spf_include               = "spf.relay.example"
    dns_provisioning_zone_ids = ["/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/dns/providers/Microsoft.Network/dnsZones/example.com"]
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
    }
    app_release = {
      images = {
        application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
        api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
        resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
        database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
        seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      }
      secret_versions = {
        dkim-wrapping-key    = "00000000000000000000000000000001"
        relay-credential-key = "00000000000000000000000000000002"
        dns-credential-key   = "00000000000000000000000000000003"
        backend-ca           = "00000000000000000000000000000004"
        backend-pfx          = "00000000000000000000000000000005"
        backend-pfx-password = "00000000000000000000000000000006"
      }
    }
  }

  assert {
    condition     = local.apps["api"].edge.public_host == "api.example.com" && local.apps["portal"].env["Portal__PublicApiBaseUrl"] == "https://api.example.com" && output.api_url == "https://api.example.com" && local.apps["portal"].env["MailPlatform__SpfInclude"] == "spf.relay.example"
    error_message = "The custom API name is used everywhere."
  }

  assert {
    condition     = azurerm_dns_cname_record.api[0].name == "api" && azurerm_dns_cname_record.api[0].record == "acme-mail-api.calm-sea-00000000.westeurope.azurecontainerapps.io" && azurerm_dns_txt_record.api[0].name == "asuid.api"
    error_message = "The records needed by the managed certificate."
  }

  assert {
    condition     = jsonencode(local.apps["portal"].capabilities) == jsonencode(["Postgres", "PostgresTenant", "PostgresDnsProvisioning"]) && local.apps["portal"].env["EmailDns__Provisioning__Enabled"] == "true" && local.apps["portal"].secret_env["EmailDns__Provisioning__WrappingKeyBase64"] == "dns-credential-key" && length(azurerm_role_assignment.dns_zone) == 1
    error_message = "Azure DNS apply for the listed zones only."
  }
}

run "dns_providers_without_azure_zones" {
  command = plan
  variables {
    dns_providers = ["cloudflare", "route53", "google_cloud_dns"]
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
    }
    app_release = {
      images = {
        application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
        api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
        resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
        database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
        seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      }
      secret_versions = {
        dkim-wrapping-key    = "00000000000000000000000000000001"
        relay-credential-key = "00000000000000000000000000000002"
        dns-credential-key   = "00000000000000000000000000000003"
        backend-ca           = "00000000000000000000000000000004"
        backend-pfx          = "00000000000000000000000000000005"
        backend-pfx-password = "00000000000000000000000000000006"
      }
    }
  }

  assert {
    condition     = local.apps["portal"].env["EmailDns__Provisioning__Enabled"] == "true" && local.apps["portal"].env["EmailDns__Provisioning__Cloudflare__Enabled"] == "true" && local.apps["portal"].env["EmailDns__Provisioning__Route53__Enabled"] == "true" && local.apps["portal"].env["EmailDns__Provisioning__GoogleCloudDns__Enabled"] == "true" && local.apps["portal"].env["EmailDns__Provisioning__WrappingKeyId"] == "azure-1"
    error_message = "Each listed provider is switched on."
  }

  assert {
    condition     = jsonencode(local.apps["portal"].capabilities) == jsonencode(["Postgres", "PostgresTenant", "PostgresDnsProvisioning"]) && strcontains(local.apps["portal"].env["ConnectionStrings__PostgresDnsProvisioning"], "Username=rystem_dns_provisioning;") && local.apps["portal"].secret_env["EmailDns__Provisioning__WrappingKeyBase64"] == "dns-credential-key" && contains(keys(azurerm_role_assignment.app_secret), "portal/dns-credential-key")
    error_message = "Applying needs the provisioning login and the wrapping key from the vault."
  }

  assert {
    condition     = length(azurerm_user_assigned_identity.dns) == 0 && length(azurerm_role_assignment.dns_zone) == 0 && !contains(keys(local.apps["portal"].env), "EmailDns__Provisioning__AzureDns__Enabled") && !contains(keys(local.apps["portal"].env), "EmailDns__Provisioning__AzureDns__ManagedIdentityClientId")
    error_message = "No Azure identity or zone role without Azure zones."
  }

  assert {
    condition     = alltrue([for name in ["api", "dispatch", "dns", "retention"] : !anytrue([for key in keys(local.apps[name].env) : startswith(key, "EmailDns__Provisioning__")])])
    error_message = "Only the portal applies DNS records."
  }
}

run "azure_dns_with_application_secrets_only" {
  command = plan
  variables {
    dns_providers = ["azure_dns"]
  }

  assert {
    condition     = local.apps["portal"].env["EmailDns__Provisioning__AzureDns__Enabled"] == "true" && !contains(keys(local.apps["portal"].env), "EmailDns__Provisioning__AzureDns__ManagedIdentityClientId") && !contains(keys(local.apps["portal"].env), "EmailDns__Provisioning__Cloudflare__Enabled") && length(azurerm_user_assigned_identity.dns) == 0
    error_message = "Azure connections with their own application need no platform identity."
  }
}

run "azure_zones_and_other_providers" {
  command = plan
  variables {
    dns_providers             = ["cloudflare"]
    dns_provisioning_zone_ids = ["/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/dns/providers/Microsoft.Network/dnsZones/example.com"]
  }

  assert {
    condition     = local.apps["portal"].env["EmailDns__Provisioning__AzureDns__Enabled"] == "true" && local.apps["portal"].env["EmailDns__Provisioning__Cloudflare__Enabled"] == "true" && local.apps["portal"].env["EmailDns__Provisioning__AzureDns__ManagedIdentityClientId"] != "" && !contains(keys(local.apps["portal"].env), "EmailDns__Provisioning__Route53__Enabled") && length(azurerm_role_assignment.dns_zone) == 1
    error_message = "Listed zones switch Azure DNS on beside the chosen providers."
  }
}

run "reject_unknown_dns_provider" {
  command = plan
  variables {
    dns_providers = ["route-53"]
  }
  expect_failures = [var.dns_providers]
}

run "reject_open_portal" {
  command = plan
  variables {
    operator_ip_ranges = ["0.0.0.0/0"]
  }
  expect_failures = [var.operator_ip_ranges]
}

run "reject_no_operator" {
  command = plan
  variables {
    operator_ip_ranges = []
  }
  expect_failures = [var.operator_ip_ranges]
}

run "reject_broad_or_private_ranges" {
  command = plan
  variables {
    operator_ip_ranges = ["10.0.0.0/24"]
  }
  expect_failures = [var.operator_ip_ranges]
}

run "reject_zero_digest" {
  command = plan
  variables {
    images = {
      application = "sha256:0000000000000000000000000000000000000000000000000000000000000000"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
    }
  }
  expect_failures = [var.images]
}

run "reject_missing_secret_version" {
  command = plan
  variables {
    app_release = {
      images = {
        application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
        api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
        resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
        database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
        seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      }
      secret_versions = {
        dkim-wrapping-key = "00000000000000000000000000000001"
      }
    }
  }
  expect_failures = [var.app_release]
}

run "reject_hostname_outside_zone" {
  command = plan
  variables {
    api_hostname = "api.other.example"
    dns_zone_id  = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/dns/providers/Microsoft.Network/dnsZones/example.com"
  }
  expect_failures = [var.dns_zone_id]
}

run "without_log_export" {
  command = plan
  variables {
    log_daily_quota_gb = null
  }

  assert {
    condition     = length(azurerm_log_analytics_workspace.this) == 0 && azurerm_container_app_environment.this.log_analytics_workspace_id == null
    error_message = "Log export can be switched off."
  }
}
