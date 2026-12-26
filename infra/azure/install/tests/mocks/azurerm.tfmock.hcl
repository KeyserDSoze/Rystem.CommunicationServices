mock_data "azurerm_client_config" {
  defaults = {
    tenant_id = "22222222-2222-4222-8222-222222222222"
  }
}

mock_resource "azurerm_user_assigned_identity" {
  defaults = {
    client_id    = "aaaaaaaa-0000-4000-8000-000000000001"
    principal_id = "bbbbbbbb-0000-4000-8000-000000000001"
    id           = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/shared"
  }
}

mock_resource "azurerm_key_vault" {
  defaults = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.KeyVault/vaults/vault"
    vault_uri = "https://vault.vault.azure.net/"
  }
}

mock_resource "azurerm_container_app_environment" {
  defaults = {
    id             = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.App/managedEnvironments/environment"
    default_domain = "calm-sea-00000000.westeurope.azurecontainerapps.io"
  }
}

mock_resource "azurerm_postgresql_flexible_server" {
  defaults = {
    id   = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.DBforPostgreSQL/flexibleServers/server"
    fqdn = "server.postgres.database.azure.com"
  }
}

mock_resource "azurerm_container_registry" {
  defaults = {
    id           = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.ContainerRegistry/registries/registry"
    login_server = "registry.azurecr.io"
  }
}

mock_resource "azurerm_resource_group_template_deployment" {
  defaults = {
    output_content = "{\"keyUriWithVersion\":{\"type\":\"String\",\"value\":\"https://vault.vault.azure.net/keys/data-protection/cccccccccccccccccccccccccccccccc\"}}"
  }
}

mock_resource "azurerm_resource_group" {
  defaults = {
    id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg"
  }
}

mock_resource "azurerm_virtual_network" {
  defaults = {
    id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.Network/virtualNetworks/network"
  }
}

mock_resource "azurerm_subnet" {
  defaults = {
    id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.Network/virtualNetworks/network/subnets/subnet"
  }
}

mock_resource "azurerm_private_dns_zone" {
  defaults = {
    id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.Network/privateDnsZones/zone.example"
  }
}

mock_resource "azurerm_storage_account" {
  defaults = {
    id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.Storage/storageAccounts/storage"
  }
}

mock_resource "azurerm_storage_container" {
  defaults = {
    id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.Storage/storageAccounts/storage/blobServices/default/containers/container"
  }
}

mock_resource "azurerm_log_analytics_workspace" {
  defaults = {
    id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.OperationalInsights/workspaces/logs"
  }
}

mock_resource "azurerm_container_app" {
  defaults = {
    custom_domain_verification_id = "VERIFICATIONID"
  }
}

mock_resource "azurerm_public_ip" {
  defaults = {
    id         = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.Network/publicIPAddresses/mail"
    ip_address = "203.0.113.50"
  }
}

mock_resource "azurerm_network_interface" {
  defaults = {
    id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.Network/networkInterfaces/mail"
  }
}

mock_resource "azurerm_network_security_group" {
  defaults = {
    id = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/mail-rg/providers/Microsoft.Network/networkSecurityGroups/mail"
  }
}
