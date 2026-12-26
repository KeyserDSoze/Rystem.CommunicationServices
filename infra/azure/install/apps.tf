locals {
  portal_name = "${var.name}-portal"
  api_name    = "${var.name}-api"
  portal_host = "${local.portal_name}.${azurerm_container_app_environment.this.default_domain}"
  # The page of mail users is published apart from the portal, which only operators may open (009).
  user_name = "${var.name}-user"
  user_host = "${local.user_name}.${azurerm_container_app_environment.this.default_domain}"
  # Managed certificates are refused behind IP restrictions, so only the open API takes a custom name.
  api_platform_host = "${local.api_name}.${azurerm_container_app_environment.this.default_domain}"
  api_host          = coalesce(var.api_hostname, local.api_platform_host)
  # Zones listed for the platform identity also switch Azure DNS on.
  dns_zones     = length(var.dns_provisioning_zone_ids) > 0
  dns_providers = setunion(var.dns_providers, local.dns_zones ? ["azure_dns"] : [])
  dns_apply     = length(local.dns_providers) > 0
  dns_switches = {
    azure_dns        = "EmailDns__Provisioning__AzureDns__Enabled"
    cloudflare       = "EmailDns__Provisioning__Cloudflare__Enabled"
    route53          = "EmailDns__Provisioning__Route53__Enabled"
    google_cloud_dns = "EmailDns__Provisioning__GoogleCloudDns__Enabled"
  }
  secret_uri = "${azurerm_key_vault.this.vault_uri}secrets/"
  # Loopback TLS between the edge sidecar and the application; the certificate carries this name.
  backend_tls_name = "application.internal"

  production = {
    ASPNETCORE_ENVIRONMENT = "Production"
    DOTNET_ENVIRONMENT     = "Production"
  }

  # Edge sidecars run the reviewed NGINX files, adapted for TLS termination at the platform ingress.
  edge_sources = {
    portal = {
      main    = file("${path.module}/../../../deploy/nginx/admin-nginx.conf")
      proxy   = file("${path.module}/../../../deploy/nginx/admin-proxy.conf")
      include = "include /etc/nginx/admin-proxy.conf;"
      name    = "admin.example.test"
      host    = local.portal_host
    }
    api = {
      main    = file("${path.module}/../../../deploy/nginx/nginx.conf")
      proxy   = file("${path.module}/../../../deploy/nginx/email-proxy.conf")
      include = "include /etc/nginx/email-proxy.conf;"
      name    = "mail.example.test"
      host    = local.api_host
    }
    user = {
      main    = file("${path.module}/../../../deploy/nginx/user-nginx.conf")
      proxy   = file("${path.module}/../../../deploy/nginx/user-proxy.conf")
      include = "include /etc/nginx/user-proxy.conf;"
      name    = "user.example.test"
      host    = local.user_host
    }
  }

  # The platform appends the client address as the last X-Forwarded-For entry. Port 8081 serves only the probe.
  edge_prelude = { for edge, source in local.edge_sources : edge => <<-EOT
    http {
        set_real_ip_from 10.0.0.0/8;
        set_real_ip_from 100.64.0.0/10;
        set_real_ip_from 172.16.0.0/12;
        set_real_ip_from 192.168.0.0/16;
        set_real_ip_from 127.0.0.0/8;
        real_ip_header X-Forwarded-For;
        server {
            listen 8081;
            location = /api/ready {
                proxy_http_version 1.1;
                proxy_set_header Connection "";
                proxy_set_header Host ${source.host};
                proxy_ssl_server_name on;
                proxy_ssl_name ${local.backend_tls_name};
                proxy_ssl_verify on;
                proxy_ssl_verify_depth 3;
                proxy_ssl_trusted_certificate /tmp/upstream-ca.crt;
                proxy_pass https://127.0.0.1:8443;
            }
            location / { return 404; }
        }
  EOT
  }

  nginx = { for edge, source in local.edge_sources : edge => replace(replace(replace(replace(
    replace(
      replace(replace(replace(replace(replace(source.main,
        "listen 8443 ssl default_server;", "listen 8080 default_server;"),
        "ssl_certificate /tls/edge.crt;", ""),
        "ssl_certificate_key /tls/edge.key;", ""),
        "ssl_protocols TLSv1.2 TLSv1.3;", ""),
      "ssl_session_tickets off;", ""),
    source.include, source.proxy),
    source.name, source.host),
    "proxy_pass https://application:8443;", "proxy_pass https://127.0.0.1:8443;"),
    "/tls/upstream-ca.crt", "/tmp/upstream-ca.crt"),
    "http {", local.edge_prelude[edge])
  }

  api_capabilities = concat(["Postgres", "PostgresTenant"], [
    "PostgresApiKeyIngress", "PostgresApiKeyAuthentication", "PostgresApiKeySendAuthorization",
    "PostgresEmailOutbox", "PostgresOutboxStatus",
  ])

  # The switch travels with the release, so running applications change only after the grant job.
  template_settings = try(var.app_release.email_templates, false) ? { EmailTemplates__Enabled = "true" } : {}

  # Mail features appear with the release too: they need the grants and the content key.
  shared_content   = { for key, value in local.content_settings : key => value if local.mail_release }
  content_secret   = { for key, value in { ContentStorage__Encryption__Keys__k1 = "content-encryption-key" } : key => value if local.mail_release }
  content_identity = local.mail_release ? [azurerm_user_assigned_identity.mail["content"].id] : []
  # Mailboxes are administered, and cleaned up, by the portal.
  portal_mail = { for key, value in {
    Mail__Enabled                    = "true"
    Mail__MaintenanceEnabled         = "true"
    MailPlatform__MxHostName         = try(local.mail_hosts.mx, "")
    MailPlatform__ImapHostName       = try(local.mail_hosts.imap, "")
    MailPlatform__SubmissionHostName = try(local.mail_hosts.submission, "")
    # Invitations and Outlook discovery name the page of mail users.
    MailUser__PublicUrl = "https://${local.user_host}"
  } : key => value if local.mail_release }

  # Public, with its own database capability only; it keeps no administrative route and no key of sending or DNS.
  user_workload = { for name, app in {
    user = {
      profile      = "MailUser"
      capabilities = ["PostgresMailUser"]
      cpu          = 0.4
      memory       = "0.8Gi"
      resolver     = null
      edge = {
        image       = "portal_edge"
        public_host = local.user_host
        cpu         = 0.1
        memory      = "0.2Gi"
        secret_env  = { UPSTREAM_CA_PEM = "backend-ca" }
      }
      settings = merge({
        Administration__Enabled          = "false"
        MailUser__Enabled                = "true"
        MailUser__PublicUrl              = "https://${local.user_host}"
        MailUser__TrustedProxyAddress    = "127.0.0.1"
        MailPlatform__ImapHostName       = try(local.mail_hosts.imap, "")
        MailPlatform__SubmissionHostName = try(local.mail_hosts.submission, "")
      }, local.shared_content)
      secret_env = merge({
        BackendTls__PfxBase64 = "backend-pfx"
        BackendTls__Password  = "backend-pfx-password"
      }, local.content_secret)
      secrets_identity = "user"
      identity_ids     = local.content_identity
      max_replicas     = 1
    }
  } : name => app if local.mail_release }

  workloads = merge({
    portal = {
      profile = "Administration"
      capabilities = concat(["Postgres", "PostgresTenant"], local.dns_apply ? ["PostgresDnsProvisioning"] : [],
      local.mail_release ? ["PostgresMailMaintenance"] : [])
      cpu      = 0.3
      memory   = "0.6Gi"
      resolver = { cpu = 0.1, memory = "0.2Gi" }
      edge = {
        image       = "portal_edge"
        public_host = local.portal_host
        cpu         = 0.1
        memory      = "0.2Gi"
        secret_env  = { UPSTREAM_CA_PEM = "backend-ca" }
      }
      settings = merge(
        {
          Administration__TrustedProxyAddress            = "127.0.0.1"
          EmailDkim__Enabled                             = "true"
          EmailDkim__WrappingKeyId                       = "azure-1"
          EmailDelivery__CredentialKeyId                 = "azure-1"
          Portal__PublicApiBaseUrl                       = "https://${local.api_host}"
          DataProtection__Mode                           = "AzureBlobKeyVault"
          DataProtection__ApplicationName                = "rystem-communication-services"
          DataProtection__VerifyOnStartup                = "true"
          DataProtection__Azure__Account                 = azurerm_storage_account.this.name
          DataProtection__Azure__Container               = azurerm_storage_container.data_protection.name
          DataProtection__Azure__VaultName               = azurerm_key_vault.this.name
          DataProtection__Azure__KeyName                 = "data-protection"
          DataProtection__Azure__KeyVersion              = local.data_protection_key_version
          DataProtection__Azure__ManagedIdentityClientId = azurerm_user_assigned_identity.secrets["keyring"].client_id
        },
        var.spf_include == null ? {} : { MailPlatform__SpfInclude = var.spf_include },
        local.template_settings,
        local.portal_mail,
        local.shared_content,
        { for provider in local.dns_providers : local.dns_switches[provider] => "true" },
        local.dns_apply ? {
          EmailDns__Provisioning__Enabled       = "true"
          EmailDns__Provisioning__WrappingKeyId = "azure-1"
        } : {},
        local.dns_zones ? {
          EmailDns__Provisioning__AzureDns__ManagedIdentityClientId = azurerm_user_assigned_identity.dns[0].client_id
        } : {}
      )
      secret_env = merge(
        {
          EmailDkim__WrappingKeyBase64 = "dkim-wrapping-key"
          EmailDelivery__CredentialKey = "relay-credential-key"
          BackendTls__PfxBase64        = "backend-pfx"
          BackendTls__Password         = "backend-pfx-password"
        },
        local.dns_apply ? { EmailDns__Provisioning__WrappingKeyBase64 = "dns-credential-key" } : {},
        local.content_secret
      )
      secrets_identity = "portal"
      identity_ids = concat(
        [azurerm_user_assigned_identity.secrets["keyring"].id],
        azurerm_user_assigned_identity.dns[*].id,
        local.content_identity
      )
      max_replicas = 1
    }
    api = {
      profile      = "EmailApi"
      capabilities = local.api_capabilities
      cpu          = 0.4
      memory       = "0.8Gi"
      resolver     = null
      edge = {
        image       = "api_edge"
        public_host = local.api_host
        cpu         = 0.1
        memory      = "0.2Gi"
        secret_env  = { UPSTREAM_CA_PEM = "backend-ca" }
      }
      settings = merge({
        EmailPublicApi__Enabled             = "true"
        EmailPublicApi__TrustedProxyAddress = "127.0.0.1"
      }, local.template_settings)
      secret_env = {
        BackendTls__PfxBase64 = "backend-pfx"
        BackendTls__Password  = "backend-pfx-password"
      }
      secrets_identity = "api"
      identity_ids     = []
      max_replicas     = var.api_max_replicas
    }
    dispatch = {
      profile      = "Dispatch"
      capabilities = ["Postgres", "PostgresTenant", "PostgresOutboxWorker", "PostgresDkimSigning"]
      cpu          = 0.25
      memory       = "0.5Gi"
      resolver     = null
      edge         = null
      # The relay itself is entered in the portal; its password is encrypted with the credential key.
      # With a mail server it also sends what mail programs submitted, read from the shared content.
      settings = merge({
        EmailOutbox__DispatchEnabled   = "true"
        EmailDkim__Enabled             = "true"
        EmailDkim__WrappingKeyId       = "azure-1"
        EmailDelivery__CredentialKeyId = "azure-1"
      }, local.shared_content)
      secret_env = merge({
        EmailDkim__WrappingKeyBase64 = "dkim-wrapping-key"
        EmailDelivery__CredentialKey = "relay-credential-key"
      }, local.content_secret)
      secrets_identity = "dispatch"
      identity_ids     = local.content_identity
      max_replicas     = 1
    }
    dns = {
      profile      = "DnsRefresh"
      capabilities = ["Postgres", "PostgresTenant", "PostgresDnsWorker"]
      cpu          = 0.15
      memory       = "0.4Gi"
      resolver     = { cpu = 0.1, memory = "0.1Gi" }
      edge         = null
      settings = {
        EmailDns__RefreshEnabled = "true"
        EmailDns__RefreshDkim    = "true"
      }
      secret_env       = {}
      secrets_identity = null
      identity_ids     = []
      max_replicas     = 1
    }
    retention = {
      profile          = "Retention"
      capabilities     = ["Postgres", "PostgresTenant", "PostgresOutboxRetention"]
      cpu              = 0.25
      memory           = "0.5Gi"
      resolver         = null
      edge             = null
      settings         = { EmailOutbox__RetentionEnabled = "true" }
      secret_env       = {}
      secrets_identity = null
      identity_ids     = []
      max_replicas     = 1
    }
  }, local.user_workload)

  apps = { for name, app in local.workloads : name => merge(app, {
    env = merge(
      local.production,
      {
        HostRuntime__Profile               = app.profile
        DatabaseAuthentication__Mode       = "AzureManagedIdentity"
        EmailDns__ResolverAddress          = "127.0.0.1"
        EmailDns__ResolverPort             = "5353"
        EmailDns__RequireAuthenticatedData = "false"
      },
      app.edge == null ? {} : {
        ASPNETCORE_HTTP_PORTS = ""
        BackendTls__Mode      = "ExplicitPfx"
        BackendTls__Host      = local.backend_tls_name
      },
      { for capability in app.capabilities : "ConnectionStrings__${capability}" => "Host=${azurerm_postgresql_flexible_server.this.fqdn};Database=rystem;Username=${local.capabilities[capability]};Search Path=rystem;SSL Mode=VerifyFull;Maximum Pool Size=3" },
      { for capability in app.capabilities : "DatabaseAuthentication__ManagedIdentityClientIds__${capability}" => azurerm_user_assigned_identity.capability[capability].client_id },
      app.settings
    )
  }) }

  # Secrets of each workload, including the ones only its edge sidecar reads.
  app_secrets = { for name, app in local.workloads : name => toset(concat(
    values(app.secret_env),
    app.edge == null ? [] : values(app.edge.secret_env)
  )) }

  app_secret_grants = var.app_release == null ? {} : merge([
    for name, secrets in local.app_secrets : {
      for secret in secrets : "${name}/${secret}" => { app = name, secret = secret }
    }
  ]...)
}

resource "azurerm_user_assigned_identity" "dns" {
  count               = local.dns_zones ? 1 : 0
  name                = "${var.name}-dns-apply"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_role_assignment" "dns_zone" {
  for_each                         = var.dns_provisioning_zone_ids
  scope                            = each.value
  role_definition_name             = "DNS Zone Contributor"
  principal_id                     = azurerm_user_assigned_identity.dns[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "app_secret" {
  for_each                         = local.app_secret_grants
  scope                            = "${azurerm_key_vault.this.id}/secrets/${each.value.secret}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.secrets[local.workloads[each.value.app].secrets_identity].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_container_app" "app" {
  for_each                     = { for name, app in local.apps : name => app if var.app_release != null }
  name                         = "${var.name}-${each.key}"
  resource_group_name          = azurerm_resource_group.this.name
  container_app_environment_id = azurerm_container_app_environment.this.id
  revision_mode                = "Single"
  workload_profile_name        = "Consumption"

  identity {
    type = "UserAssigned"
    identity_ids = concat(
      [azurerm_user_assigned_identity.job["pull"].id],
      [for capability in each.value.capabilities : azurerm_user_assigned_identity.capability[capability].id],
      each.value.secrets_identity == null ? [] : [azurerm_user_assigned_identity.secrets[each.value.secrets_identity].id],
      each.value.identity_ids
    )
  }

  registry {
    server   = azurerm_container_registry.this.login_server
    identity = azurerm_user_assigned_identity.job["pull"].id
  }

  dynamic "secret" {
    for_each = local.app_secrets[each.key]
    content {
      name                = secret.value
      identity            = azurerm_user_assigned_identity.secrets[each.value.secrets_identity].id
      key_vault_secret_id = "${local.secret_uri}${secret.value}/${var.app_release.secret_versions[secret.value]}"
    }
  }

  dynamic "ingress" {
    for_each = each.value.edge == null ? [] : [each.value.edge]
    content {
      external_enabled           = true
      target_port                = 8080
      transport                  = "http"
      allow_insecure_connections = false

      dynamic "ip_security_restriction" {
        for_each = each.key == "portal" ? var.operator_ip_ranges : []
        content {
          name             = "operator-${ip_security_restriction.key}"
          ip_address_range = ip_security_restriction.value
          action           = "Allow"
        }
      }

      traffic_weight {
        latest_revision = true
        percentage      = 100
      }
    }
  }

  template {
    min_replicas = 1
    max_replicas = each.value.max_replicas

    container {
      name   = "application"
      image  = "${azurerm_container_registry.this.login_server}/rystem/application@${var.app_release.images.application}"
      cpu    = each.value.cpu
      memory = each.value.memory

      dynamic "env" {
        for_each = each.value.env
        content {
          name  = env.key
          value = env.value
        }
      }

      dynamic "env" {
        for_each = each.value.secret_env
        content {
          name        = env.key
          secret_name = env.value
        }
      }

      startup_probe {
        transport               = "TCP"
        port                    = each.value.edge == null ? 8080 : 8443
        interval_seconds        = 10
        timeout                 = 3
        failure_count_threshold = 30
      }

      liveness_probe {
        transport               = "TCP"
        port                    = each.value.edge == null ? 8080 : 8443
        interval_seconds        = 10
        timeout                 = 3
        failure_count_threshold = 6
      }

      dynamic "readiness_probe" {
        for_each = each.value.edge == null ? [8080] : []
        content {
          transport               = "HTTP"
          port                    = readiness_probe.value
          path                    = "/api/ready"
          interval_seconds        = 10
          timeout                 = 5
          failure_count_threshold = 6
        }
      }
    }

    dynamic "container" {
      for_each = each.value.edge == null ? [] : [each.value.edge]
      content {
        name   = "edge"
        image  = "${azurerm_container_registry.this.login_server}/rystem/${replace(container.value.image, "_", "-")}@${var.app_release.images[container.value.image]}"
        cpu    = container.value.cpu
        memory = container.value.memory

        env {
          name  = "NGINX_CONF"
          value = local.nginx[each.key]
        }

        dynamic "env" {
          for_each = container.value.secret_env
          content {
            name        = env.key
            secret_name = env.value
          }
        }

        # Ready only when the edge reaches the application over verified TLS and the database answers.
        readiness_probe {
          transport               = "HTTP"
          port                    = 8081
          path                    = "/api/ready"
          interval_seconds        = 10
          timeout                 = 5
          failure_count_threshold = 6
        }

        liveness_probe {
          transport               = "TCP"
          port                    = 8080
          interval_seconds        = 10
          timeout                 = 3
          failure_count_threshold = 6
        }
      }
    }

    dynamic "container" {
      for_each = each.value.resolver == null ? [] : [each.value.resolver]
      content {
        name   = "resolver"
        image  = "${azurerm_container_registry.this.login_server}/rystem/resolver@${var.app_release.images.resolver}"
        cpu    = container.value.cpu
        memory = container.value.memory
      }
    }
  }

  tags = local.tags

  depends_on = [
    azurerm_role_assignment.pull,
    azurerm_role_assignment.app_secret,
    azurerm_role_assignment.keyring_blob,
    azurerm_role_assignment.keyring_key,
    azurerm_private_endpoint.data,
    azurerm_private_dns_zone_virtual_network_link.this,
    azurerm_postgresql_flexible_server_configuration.connections,
  ]
}

# Records for the free managed certificate, when the domain is hosted in Azure DNS.
resource "azurerm_dns_cname_record" "api" {
  count               = var.dns_zone_id != null && var.api_hostname != null && var.app_release != null ? 1 : 0
  name                = trimsuffix(var.api_hostname, ".${split("/", var.dns_zone_id)[8]}")
  zone_name           = split("/", var.dns_zone_id)[8]
  resource_group_name = split("/", var.dns_zone_id)[4]
  ttl                 = 300
  record              = local.api_platform_host
  tags                = local.tags
}

resource "azurerm_dns_txt_record" "api" {
  count               = var.dns_zone_id != null && var.api_hostname != null && var.app_release != null ? 1 : 0
  name                = "asuid.${trimsuffix(var.api_hostname, ".${split("/", var.dns_zone_id)[8]}")}"
  zone_name           = split("/", var.dns_zone_id)[8]
  resource_group_name = split("/", var.dns_zone_id)[4]
  ttl                 = 300
  tags                = local.tags

  record {
    value = azurerm_container_app.app["api"].custom_domain_verification_id
  }
}
