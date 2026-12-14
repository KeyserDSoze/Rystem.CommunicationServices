mock_provider "azurerm" {}

variables {
  subscription_id = "11111111-1111-4111-8111-111111111111"
  prefix          = "rystem-lab"
  location        = "westeurope"
  vnet_cidr       = "10.42.0.0/20"
}

run "default_database_absent" {
  command = plan
  assert {
    condition     = length(azurerm_postgresql_flexible_server.this) == 0
    error_message = "Database provisioning must be explicit."
  }
}

run "private_entra_database" {
  command = plan
  variables {
    postgres = {
      name             = "rystem-lab-postgres"
      tenant_id        = "22222222-2222-4222-8222-222222222222"
      admin_group_id   = "33333333-3333-4333-8333-333333333333"
      admin_group_name = "Synthetic DB operators"
      sku_name         = "GP_Standard_D2ds_v5"
      storage_mb       = 65536
    }
  }

  assert {
    condition     = !azurerm_postgresql_flexible_server.this[0].public_network_access_enabled && azurerm_postgresql_flexible_server.this[0].version == "17"
    error_message = "Database must be private and use PostgreSQL 17."
  }
  assert {
    condition     = one(azurerm_postgresql_flexible_server.this[0].authentication).active_directory_auth_enabled && !one(azurerm_postgresql_flexible_server.this[0].authentication).password_auth_enabled
    error_message = "Password authentication must remain disabled."
  }
  assert {
    condition     = azurerm_postgresql_flexible_server.this[0].backup_retention_days == 35 && azurerm_postgresql_flexible_server_active_directory_administrator.group[0].principal_type == "Group"
    error_message = "Backup retention and group-based administrator must be explicit."
  }
}
