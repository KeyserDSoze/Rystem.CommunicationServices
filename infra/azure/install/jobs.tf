locals {
  # The same statements as `deploy/database/provision.sh grant`, run by the schema owner.
  grant_sql = join("\n", flatten([
    [for role in sort(values(local.capabilities)) : [
      [for kind in ["TABLES", "SEQUENCES", "FUNCTIONS"] : "REVOKE ALL ON ALL ${kind} IN SCHEMA rystem FROM ${role};"],
      "REVOKE ALL ON SCHEMA rystem FROM ${role};",
      file("${path.module}/../../../deploy/database/roles/${role}.sql"),
    ]],
    var.email_templates ? [file("${path.module}/../../../deploy/database/optional/email_templates.sql")] : [],
    # A listener that delivers to mailboxes needs these, and refuses to start without them.
    local.mail_server ? [file("${path.module}/../../../deploy/database/optional/mx_mailboxes.sql")] : [],
  ]))

  principals = join(" ", concat(
    ["rystem_owner=${azurerm_user_assigned_identity.job["owner"].principal_id}"],
    [for capability, role in local.capabilities : "${role}=${azurerm_user_assigned_identity.capability[capability].principal_id}"]
  ))

  database_env = {
    PGHOST          = azurerm_postgresql_flexible_server.this.fqdn
    PGDATABASE      = "rystem"
    PGSSLMODE       = "verify-full"
    PGSSLROOTCERT   = "system"
    OWNER_CLIENT_ID = azurerm_user_assigned_identity.job["owner"].client_id
  }

  jobs = var.images == null ? {} : {
    seed = {
      repository = "seed"
      digest     = var.images.seed
      identities = ["pull", "seed"]
      env = merge({
        VAULT_URI        = azurerm_key_vault.this.vault_uri
        AZURE_CLIENT_ID  = azurerm_user_assigned_identity.job["seed"].client_id
        BACKEND_TLS_HOST = local.backend_tls_name
      }, local.mail_server ? { CONTENT_ENCRYPTION_KEY = "create" } : {})
      secrets = {}
    }
    db-prepare = {
      repository = "database"
      digest     = var.images.database
      identities = ["pull", "owner", "admin"]
      env = merge(local.database_env, {
        DATABASE_STEP   = "prepare"
        ADMIN_NAME      = azurerm_user_assigned_identity.job["admin"].name
        ADMIN_CLIENT_ID = azurerm_user_assigned_identity.job["admin"].client_id
        PRINCIPALS      = local.principals
      })
      secrets = {}
    }
    db-migrate = {
      repository = "application"
      digest     = var.images.application
      identities = ["pull", "owner"]
      env = merge(local.production, {
        Administration__InitializeOnly                             = "true"
        DatabaseAuthentication__Mode                               = "AzureManagedIdentity"
        DatabaseAuthentication__ManagedIdentityClientIds__Postgres = azurerm_user_assigned_identity.job["owner"].client_id
        ConnectionStrings__Postgres                                = "Host=${azurerm_postgresql_flexible_server.this.fqdn};Database=rystem;Username=rystem_owner;Search Path=rystem;SSL Mode=VerifyFull"
      })
      # Read once, when the database has no administrator yet.
      secrets = { Administration__InitialPassword = "initial-admin-password" }
    }
    db-grant = {
      repository = "database"
      digest     = var.images.database
      identities = ["pull", "owner"]
      env = merge(local.database_env, {
        DATABASE_STEP = "grant"
        GRANT_SQL     = local.grant_sql
      })
      secrets = {}
    }
  }
}

resource "azurerm_container_app_job" "job" {
  for_each                     = local.jobs
  name                         = "${var.name}-${each.key}"
  location                     = azurerm_resource_group.this.location
  resource_group_name          = azurerm_resource_group.this.name
  container_app_environment_id = azurerm_container_app_environment.this.id
  workload_profile_name        = "Consumption"
  replica_timeout_in_seconds   = 900
  replica_retry_limit          = 1

  manual_trigger_config {
    parallelism              = 1
    replica_completion_count = 1
  }

  identity {
    type         = "UserAssigned"
    identity_ids = [for identity in each.value.identities : azurerm_user_assigned_identity.job[identity].id]
  }

  registry {
    server   = azurerm_container_registry.this.login_server
    identity = azurerm_user_assigned_identity.job["pull"].id
  }

  dynamic "secret" {
    for_each = each.value.secrets
    content {
      name                = secret.value
      identity            = azurerm_user_assigned_identity.job["owner"].id
      key_vault_secret_id = "${local.secret_uri}${secret.value}"
    }
  }

  template {
    container {
      name   = each.key
      image  = "${azurerm_container_registry.this.login_server}/rystem/${each.value.repository}@${each.value.digest}"
      cpu    = 0.5
      memory = "1Gi"

      dynamic "env" {
        for_each = each.value.env
        content {
          name  = env.key
          value = env.value
        }
      }

      dynamic "env" {
        for_each = each.value.secrets
        content {
          name        = env.key
          secret_name = env.value
        }
      }
    }
  }

  tags = local.tags

  depends_on = [
    azurerm_role_assignment.pull,
    azurerm_role_assignment.seed,
    azurerm_role_assignment.initial_password,
    azurerm_private_endpoint.data,
    azurerm_private_dns_zone_virtual_network_link.this,
    azurerm_postgresql_flexible_server_configuration.connections,
    azurerm_postgresql_flexible_server_configuration.extensions,
    azurerm_postgresql_flexible_server_active_directory_administrator.provisioner,
  ]
}
