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
    condition     = length(azurerm_user_assigned_identity.capability) == 21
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
    condition     = length(split(" ", local.jobs["db-prepare"].env["PRINCIPALS"])) == 22 && strcontains(local.jobs["db-prepare"].env["PRINCIPALS"], "rystem_owner=")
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

run "a_relay_only_installation_has_no_mail_server" {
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
    condition     = length(azurerm_linux_virtual_machine.mail) == 0 && length(azurerm_public_ip.mail) == 0 && length(azurerm_subnet.mail) == 0 && length(azurerm_network_security_group.mail) == 0 && length(azurerm_user_assigned_identity.mail) == 0 && length(azurerm_role_assignment.mail_secret) == 0 && length(azurerm_dns_a_record.mail) == 0
    error_message = "Without mail_server nothing billable or reachable is added."
  }

  assert {
    condition     = alltrue([for app in local.apps : !anytrue([for key in keys(app.env) : startswith(key, "Mail__") || startswith(key, "ContentStorage__") || startswith(key, "MailPlatform__")])]) && !contains(local.apps["portal"].capabilities, "PostgresMailMaintenance")
    error_message = "The applications are unchanged."
  }

  assert {
    condition     = !strcontains(local.grant_sql, file("${path.module}/../../../deploy/database/optional/mx_mailboxes.sql")) && !contains(keys(local.jobs["seed"].env), "CONTENT_ENCRYPTION_KEY")
    error_message = "No mailbox delivery grant and no content key."
  }

  assert {
    condition     = azurerm_storage_container.content.container_access_type == "private" && azurerm_storage_container.content.name == "mail-content" && azurerm_postgresql_flexible_server_configuration.extensions.value == "PG_TRGM" && azurerm_postgresql_flexible_server_configuration.extensions.name == "azure.extensions"
    error_message = "The empty content container costs nothing, and the search extension is allowed for every installation."
  }

  assert {
    condition     = output.mail_server == null && output.mail_deployment == null
    error_message = "Nothing to deploy on a mail server."
  }
}

run "mail_server_infrastructure" {
  command = plan
  variables {
    mail_server = {
      hostname       = "mail.example.com"
      acme_email     = "operations@example.com"
      ssh_public_key = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl operator"
    }
  }

  assert {
    condition     = azurerm_linux_virtual_machine.mail[0].size == "Standard_B2as_v2" && azurerm_linux_virtual_machine.mail[0].disable_password_authentication && azurerm_linux_virtual_machine.mail[0].source_image_reference[0].publisher == "Canonical" && azurerm_linux_virtual_machine.mail[0].source_image_reference[0].offer == "ubuntu-24_04-lts" && azurerm_linux_virtual_machine.mail[0].os_disk[0].disk_size_gb == 64
    error_message = "One Ubuntu 24.04 server with 8 GB and no password sign-in."
  }

  assert {
    condition     = azurerm_public_ip.mail[0].allocation_method == "Static" && azurerm_public_ip.mail[0].sku == "Standard" && azurerm_public_ip.mail[0].reverse_fqdn == null && azurerm_subnet.mail[0].address_prefixes[0] == "10.60.3.0/24" && azurerm_network_interface.mail[0].ip_configuration[0].private_ip_address == "10.60.3.4"
    error_message = "Fixed public and private address; reverse DNS waits until the name resolves."
  }

  assert {
    condition     = toset([for rule in azurerm_network_security_group.mail[0].security_rule : "${rule.priority} ${rule.access} ${rule.protocol} ${rule.source_address_prefix} ${join(",", sort(tolist(rule.destination_port_ranges != null ? rule.destination_port_ranges : [rule.destination_port_range])))}" if rule.direction == "Inbound"]) == toset(["100 Allow Tcp Internet 25,465,587,993", "110 Allow Tcp Internet 80", "4096 Deny * * *"])
    error_message = "Only the mail ports and the certificate challenge are open; no SSH."
  }

  assert {
    condition     = toset(local.mail_capabilities) == toset(["PostgresMx", "PostgresMailAuth", "PostgresMailAccess", "PostgresMailSubmit"]) && length(azurerm_user_assigned_identity.mail) == 2 && azurerm_linux_virtual_machine.mail[0].identity[0].type == "UserAssigned"
    error_message = "The server holds only the identities its hosts need."
  }

  assert {
    condition     = length(azurerm_role_assignment.content) == 1 && azurerm_role_assignment.content[0].role_definition_name == "Storage Blob Data Contributor" && azurerm_role_assignment.content[0].scope == azurerm_storage_container.content.id && length(azurerm_role_assignment.mail_secret) == 0
    error_message = "Content access on one container; secrets only after they exist."
  }

  assert {
    condition     = output.mail_server.hostnames == tolist(["mail.example.com"]) && output.mail_server.private_ip == "10.60.3.4" && output.mail_server.public_ip == "203.0.113.50" && output.mail_server.vm_name == "acme-mail-mail" && !output.mail_server.direct_delivery
    error_message = "What the installer needs before the first release."
  }

  assert {
    condition     = strcontains(local.grant_sql, file("${path.module}/../../../deploy/database/optional/mx_mailboxes.sql"))
    error_message = "A Full listener needs the mailbox delivery functions."
  }
}

run "mail_server_release" {
  command = plan
  variables {
    mail_server = {
      hostname            = "mail.example.com"
      acme_email          = "operations@example.com"
      ssh_public_key      = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl operator"
      imap_hostname       = "imap.example.com"
      submission_hostname = "smtp.example.com"
    }
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      mailhost    = "sha256:7777777777777777777777777777777777777777777777777777777777777777"
      clamav      = "sha256:8888888888888888888888888888888888888888888888888888888888888888"
    }
    app_release = {
      images = {
        application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
        api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
        resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
        database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
        seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
        mailhost    = "sha256:7777777777777777777777777777777777777777777777777777777777777777"
        clamav      = "sha256:8888888888888888888888888888888888888888888888888888888888888888"
      }
      secret_versions = {
        dkim-wrapping-key      = "00000000000000000000000000000001"
        relay-credential-key   = "00000000000000000000000000000002"
        dns-credential-key     = "00000000000000000000000000000003"
        backend-ca             = "00000000000000000000000000000004"
        backend-pfx            = "00000000000000000000000000000005"
        backend-pfx-password   = "00000000000000000000000000000006"
        content-encryption-key = "00000000000000000000000000000007"
      }
      mail = true
    }
  }

  assert {
    condition     = local.apps["portal"].env["Mail__Enabled"] == "true" && local.apps["portal"].env["Mail__MaintenanceEnabled"] == "true" && local.apps["portal"].env["MailPlatform__MxHostName"] == "mail.example.com" && local.apps["portal"].env["MailPlatform__ImapHostName"] == "imap.example.com" && local.apps["portal"].env["MailPlatform__SubmissionHostName"] == "smtp.example.com" && contains(local.apps["portal"].capabilities, "PostgresMailMaintenance") && strcontains(local.apps["portal"].env["ConnectionStrings__PostgresMailMaintenance"], "Username=rystem_mail_maintenance;")
    error_message = "The portal offers mailboxes, runs maintenance and shows the server names."
  }

  assert {
    condition     = alltrue([for name in ["portal", "dispatch"] : local.apps[name].env["ContentStorage__Mode"] == "AzureManagedIdentity" && local.apps[name].env["ContentStorage__Azure__ContainerUri"] == "https://${azurerm_storage_account.this.name}.blob.core.windows.net/mail-content" && local.apps[name].env["ContentStorage__Azure__ManagedIdentityClientId"] != "" && local.apps[name].env["ContentStorage__Encryption__ActiveKeyId"] == "k1" && local.apps[name].secret_env["ContentStorage__Encryption__Keys__k1"] == "content-encryption-key" && contains(keys(azurerm_role_assignment.app_secret), "${name}/content-encryption-key")])
    error_message = "The portal and the dispatcher read the same encrypted content as the mail server."
  }

  assert {
    condition     = alltrue([for name in ["api", "dns", "retention"] : !anytrue([for key in keys(local.apps[name].env) : startswith(key, "Mail__") || startswith(key, "ContentStorage__")])])
    error_message = "Other workloads are unchanged."
  }

  # Mail users are not administrators: their page is public, and nothing else is served there.
  assert {
    condition     = toset(keys(azurerm_container_app.app)) == toset(["portal", "api", "dispatch", "dns", "retention", "user"]) && azurerm_container_app.app["user"].ingress[0].external_enabled && length(azurerm_container_app.app["user"].ingress[0].ip_security_restriction) == 0 && !azurerm_container_app.app["user"].ingress[0].allow_insecure_connections && azurerm_container_app.app["user"].ingress[0].target_port == 8080 && length(azurerm_container_app.app["portal"].ingress[0].ip_security_restriction) == 2
    error_message = "The page of mail users is public while the portal admits only the operator addresses."
  }

  assert {
    condition     = local.apps["user"].env["HostRuntime__Profile"] == "MailUser" && local.apps["user"].env["Administration__Enabled"] == "false" && jsonencode(local.apps["user"].capabilities) == jsonencode(["PostgresMailUser"]) && strcontains(local.apps["user"].env["ConnectionStrings__PostgresMailUser"], "Username=rystem_mail_user;") && length([for key in keys(local.apps["user"].env) : key if startswith(key, "ConnectionStrings__")]) == 1
    error_message = "The public page connects with its own database capability and no other."
  }

  assert {
    condition     = local.apps["user"].env["MailUser__Enabled"] == "true" && local.apps["user"].env["MailUser__PublicUrl"] == "https://acme-mail-user.calm-sea-00000000.westeurope.azurecontainerapps.io" && local.apps["user"].env["MailUser__TrustedProxyAddress"] == "127.0.0.1" && local.apps["user"].env["MailPlatform__ImapHostName"] == "imap.example.com" && local.apps["user"].env["MailPlatform__SubmissionHostName"] == "smtp.example.com" && local.apps["user"].env["ContentStorage__Mode"] == "AzureManagedIdentity" && toset(values(local.apps["user"].secret_env)) == toset(["backend-pfx", "backend-pfx-password", "content-encryption-key"]) && contains(keys(azurerm_role_assignment.app_secret), "user/content-encryption-key") && !contains(keys(azurerm_role_assignment.app_secret), "user/dkim-wrapping-key") && contains(keys(azurerm_role_assignment.app_secret), "user/backend-ca")
    error_message = "The page reads the content key and its certificate, and no key of sending or DNS."
  }

  assert {
    condition     = local.apps["portal"].env["MailUser__PublicUrl"] == local.apps["user"].env["MailUser__PublicUrl"] && !contains(keys(local.apps["portal"].env), "MailUser__Enabled") && output.user_url == local.apps["user"].env["MailUser__PublicUrl"]
    error_message = "Invitations of the portal point to the public page, which the portal does not serve."
  }

  assert {
    condition     = strcontains(local.nginx["user"], "server_name ${local.apps["user"].edge.public_host};") && strcontains(local.nginx["user"], "if ($host != ${local.apps["user"].edge.public_host}) { return 421; }") && strcontains(local.nginx["user"], "proxy_set_header Host ${local.apps["user"].edge.public_host};") && strcontains(local.nginx["user"], "if ($user_route = denied) { return 404; }") && strcontains(local.nginx["user"], "location / { return 404; }") && strcontains(local.nginx["user"], "listen 8080 default_server;") && strcontains(local.nginx["user"], "listen 8081;") && strcontains(local.nginx["user"], "proxy_pass https://127.0.0.1:8443;") && strcontains(local.nginx["user"], "proxy_ssl_verify on;") && strcontains(local.nginx["user"], "real_ip_header X-Forwarded-For;") && !strcontains(local.nginx["user"], "example.test") && !strcontains(local.nginx["user"], "/tls/") && !strcontains(local.nginx["user"], "-proxy.conf") && !strcontains(local.nginx["user"], "application:8443") && !strcontains(local.nginx["user"], "/api/admin") && !strcontains(local.nginx["portal"], "/api/user") && !strcontains(local.nginx["api"], "/api/user") && local.apps["user"].edge.image == "portal_edge"
    error_message = "The user edge forwards only the routes of mail users; the other edges forward none of them."
  }

  assert {
    condition     = strcontains(local.grant_sql, file("${path.module}/../../../deploy/database/roles/rystem_mail_user.sql")) && strcontains(local.principals, "rystem_mail_user=")
    error_message = "The page's role is created and granted."
  }

  assert {
    condition     = toset(keys(local.mail_compose.services)) == toset(["unbound", "clamav", "mx", "imap", "submission"])
    error_message = "Without direct delivery there is no delivery host."
  }

  assert {
    condition     = jsonencode(local.mail_compose.services.mx.ports) == jsonencode(["25:2525"]) && jsonencode(local.mail_compose.services.imap.ports) == jsonencode(["993:9930"]) && jsonencode(local.mail_compose.services.submission.ports) == jsonencode(["465:4650", "587:5870"])
    error_message = "Each listener on its public port."
  }

  assert {
    condition     = alltrue([for name in ["mx", "imap", "submission"] : local.mail_compose.services[name].image == "${azurerm_container_registry.this.login_server}/rystem/mailhost@sha256:7777777777777777777777777777777777777777777777777777777777777777" && local.mail_compose.services[name].read_only && local.mail_compose.services[name].environment["DatabaseAuthentication__Mode"] == "AzureManagedIdentity" && local.mail_compose.services[name].environment["ContentStorage__Azure__ContainerUri"] == local.apps["portal"].env["ContentStorage__Azure__ContainerUri"] && local.mail_compose.services[name].environment["ContentScanner__Clamd__Host"] == "clamav" && !strcontains(jsonencode(local.mail_compose.services[name].environment), "Password") && local.mail_compose.services[name].environment["ASPNETCORE_ENVIRONMENT"] == "Production"])
    error_message = "Digest-pinned hosts with tokens, shared content and a scanner, without any password."
  }

  assert {
    condition     = local.mail_compose.services.mx.environment["Mx__Mode"] == "Full" && local.mail_compose.services.mx.environment["MailPlatform__MxHostName"] == "mail.example.com" && local.mail_compose.services.imap.environment["Certificates__Hosts__0__HostName"] == "imap.example.com" && local.mail_compose.services.submission.environment["MailPlatform__SubmissionHostName"] == "smtp.example.com" && strcontains(local.mail_compose.services.imap.environment["ConnectionStrings__PostgresMailAccess"], "Username=rystem_mail_access;Search Path=rystem;SSL Mode=VerifyFull;Maximum Pool Size=")
    error_message = "Each role with its own name, certificate and database capability."
  }

  assert {
    condition     = local.mail_compose.services.clamav.image == "${azurerm_container_registry.this.login_server}/rystem/clamav@sha256:8888888888888888888888888888888888888888888888888888888888888888" && local.mail_compose.services.unbound.image == "${azurerm_container_registry.this.login_server}/rystem/resolver@sha256:4444444444444444444444444444444444444444444444444444444444444444" && !contains(keys(local.mail_compose.services.clamav), "ports")
    error_message = "Scanner and resolver are private."
  }

  assert {
    condition     = jsonencode(sort(keys(azurerm_role_assignment.mail_secret))) == jsonencode(["content-encryption-key"]) && local.mail_env["MAIL_SECRETS"] == "content-encryption-key" && local.mail_env["CERTIFICATE_NAMES"] == "mail.example.com imap.example.com smtp.example.com" && local.mail_env["ACME_EMAIL"] == "operations@example.com"
    error_message = "The server reads only the secrets its hosts use."
  }

  assert {
    condition     = local.jobs["seed"].env["CONTENT_ENCRYPTION_KEY"] == "create"
    error_message = "The seed job creates the content key."
  }
}

run "mail_release_waits_for_the_installer" {
  command = plan
  variables {
    mail_server = {
      hostname       = "mail.example.com"
      acme_email     = "operations@example.com"
      ssh_public_key = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl operator"
    }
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
    condition     = output.mail_deployment == null && alltrue([for app in local.apps : !anytrue([for key in keys(app.env) : startswith(key, "Mail__") || startswith(key, "ContentStorage__")])]) && length(azurerm_role_assignment.app_secret) == 10
    error_message = "Running applications change only after the content key and the grants exist."
  }
}

run "mail_server_direct_delivery" {
  command = plan
  variables {
    mail_server = {
      hostname         = "mail.example.com"
      acme_email       = "operations@example.com"
      ssh_public_key   = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl operator"
      direct_delivery  = true
      egress_check_url = "https://address.example.net/"
    }
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      mailhost    = "sha256:7777777777777777777777777777777777777777777777777777777777777777"
      clamav      = "sha256:8888888888888888888888888888888888888888888888888888888888888888"
    }
    app_release = {
      images = {
        application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
        api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
        resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
        database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
        seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
        mailhost    = "sha256:7777777777777777777777777777777777777777777777777777777777777777"
        clamav      = "sha256:8888888888888888888888888888888888888888888888888888888888888888"
      }
      secret_versions = {
        dkim-wrapping-key      = "00000000000000000000000000000001"
        relay-credential-key   = "00000000000000000000000000000002"
        dns-credential-key     = "00000000000000000000000000000003"
        backend-ca             = "00000000000000000000000000000004"
        backend-pfx            = "00000000000000000000000000000005"
        backend-pfx-password   = "00000000000000000000000000000006"
        content-encryption-key = "00000000000000000000000000000007"
      }
      mail = true
    }
  }

  assert {
    condition     = local.mail_compose.services.delivery.network_mode == "host" && local.mail_compose.services.delivery.environment["EmailDelivery__Kinds"] == "direct" && local.mail_compose.services.delivery.environment["EmailDelivery__LocalAddresses"] == "10.60.3.4" && local.mail_compose.services.delivery.environment["EmailDelivery__EgressCheckUrl"] == "https://address.example.net/" && local.mail_compose.services.delivery.environment["EmailDns__ResolverAddress"] == "127.0.0.1" && local.mail_compose.services.delivery.environment["ASPNETCORE_URLS"] == "http://127.0.0.1:8081"
    error_message = "Mail leaves from the server's own address."
  }

  assert {
    condition     = toset(local.mail_capabilities) == toset(["PostgresMx", "PostgresMailAuth", "PostgresMailAccess", "PostgresMailSubmit", "PostgresDelivery", "PostgresDkimSigning"]) && jsonencode(sort(keys(azurerm_role_assignment.mail_secret))) == jsonencode(["content-encryption-key", "dkim-wrapping-key"])
    error_message = "Signing needs its database identity and the DKIM wrapping key."
  }

  assert {
    condition     = output.mail_server.direct_delivery
    error_message = "The installer prints the sending address."
  }
}

run "mail_server_ssh_reverse_dns_and_azure_zone" {
  command = plan
  variables {
    dns_zone_id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/dns/providers/Microsoft.Network/dnsZones/example.com"
    mail_server = {
      hostname          = "mail.example.com"
      acme_email        = "operations@example.com"
      ssh_public_key    = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl operator"
      imap_hostname     = "imap.example.com"
      ssh_source_ranges = ["203.0.113.10/32"]
    }
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      mailhost    = "sha256:7777777777777777777777777777777777777777777777777777777777777777"
      clamav      = "sha256:8888888888888888888888888888888888888888888888888888888888888888"
    }
    app_release = {
      images = {
        application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
        portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
        api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
        resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
        database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
        seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
        mailhost    = "sha256:7777777777777777777777777777777777777777777777777777777777777777"
        clamav      = "sha256:8888888888888888888888888888888888888888888888888888888888888888"
      }
      secret_versions = {
        dkim-wrapping-key      = "00000000000000000000000000000001"
        relay-credential-key   = "00000000000000000000000000000002"
        dns-credential-key     = "00000000000000000000000000000003"
        backend-ca             = "00000000000000000000000000000004"
        backend-pfx            = "00000000000000000000000000000005"
        backend-pfx-password   = "00000000000000000000000000000006"
        content-encryption-key = "00000000000000000000000000000007"
      }
      mail         = true
      reverse_fqdn = "mail.example.com"
    }
  }

  assert {
    condition     = one([for rule in azurerm_network_security_group.mail[0].security_rule : "${rule.destination_port_range} ${join(",", rule.source_address_prefixes)}" if rule.name == "operator-ssh"]) == "22 203.0.113.10/32"
    error_message = "SSH only from the listed addresses."
  }

  assert {
    condition     = azurerm_public_ip.mail[0].reverse_fqdn == "mail.example.com."
    error_message = "Reverse DNS once the installer has seen the name resolve."
  }

  assert {
    condition     = toset(keys(azurerm_dns_a_record.mail)) == toset(["mail.example.com", "imap.example.com"]) && azurerm_dns_a_record.mail["imap.example.com"].name == "imap" && azurerm_dns_a_record.mail["mail.example.com"].records == toset(["203.0.113.50"]) && length(azurerm_dns_cname_record.api) == 0
    error_message = "Address records of the mail names, without a custom API name."
  }
}

run "reject_direct_delivery_without_an_address_check" {
  command = plan
  variables {
    mail_server = {
      hostname        = "mail.example.com"
      acme_email      = "operations@example.com"
      ssh_public_key  = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl operator"
      direct_delivery = true
    }
  }
  expect_failures = [var.mail_server]
}

run "reject_ssh_from_everywhere" {
  command = plan
  variables {
    mail_server = {
      hostname          = "mail.example.com"
      acme_email        = "operations@example.com"
      ssh_public_key    = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl operator"
      ssh_source_ranges = ["0.0.0.0/0"]
    }
  }
  expect_failures = [var.mail_server]
}

run "reject_mail_name_outside_the_zone" {
  command = plan
  variables {
    dns_zone_id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/dns/providers/Microsoft.Network/dnsZones/other.example"
    mail_server = {
      hostname       = "mail.example.com"
      acme_email     = "operations@example.com"
      ssh_public_key = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl operator"
    }
  }
  expect_failures = [var.dns_zone_id]
}

run "reject_mail_release_without_mail_images" {
  command = plan
  variables {
    mail_server = {
      hostname       = "mail.example.com"
      acme_email     = "operations@example.com"
      ssh_public_key = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl operator"
    }
    images = {
      application = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
      portal_edge = "sha256:2222222222222222222222222222222222222222222222222222222222222222"
      api_edge    = "sha256:3333333333333333333333333333333333333333333333333333333333333333"
      resolver    = "sha256:4444444444444444444444444444444444444444444444444444444444444444"
      database    = "sha256:5555555555555555555555555555555555555555555555555555555555555555"
      seed        = "sha256:6666666666666666666666666666666666666666666666666666666666666666"
      mailhost    = "sha256:7777777777777777777777777777777777777777777777777777777777777777"
      clamav      = "sha256:8888888888888888888888888888888888888888888888888888888888888888"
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
        dkim-wrapping-key      = "00000000000000000000000000000001"
        relay-credential-key   = "00000000000000000000000000000002"
        dns-credential-key     = "00000000000000000000000000000003"
        backend-ca             = "00000000000000000000000000000004"
        backend-pfx            = "00000000000000000000000000000005"
        backend-pfx-password   = "00000000000000000000000000000006"
        content-encryption-key = "00000000000000000000000000000007"
      }
      mail = true
    }
  }
  expect_failures = [var.app_release]
}
