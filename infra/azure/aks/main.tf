data "azurerm_client_config" "current" {}

locals {
  tags    = merge(var.tags, { workload = "rystem-communication-services", managed_by = "terraform" })
  unique  = substr(sha256("${var.subscription_id}/${var.name}"), 0, 6)
  compact = replace(var.name, "-", "")

  vnet     = "10.60.0.0/20"
  nodes    = cidrsubnet(local.vnet, 2, 0)
  postgres = cidrsubnet(local.vnet, 4, 4)
  # Vault and storage.
  endpoints   = cidrsubnet(local.vnet, 4, 5)
  pod_cidr    = "10.244.0.0/16"
  service_ips = "10.61.0.0/16"

  private_zones = {
    postgres = "${var.name}.private.postgres.database.azure.com"
    vault    = "privatelink.vaultcore.azure.net"
    blob     = "privatelink.blob.core.windows.net"
  }
}

resource "azurerm_resource_group" "this" {
  name     = "${var.name}-rg"
  location = var.location
  tags     = local.tags
}

# The public addresses of the services; the cluster may manage this group only.
resource "azurerm_resource_group" "addresses" {
  name     = "${var.name}-addresses-rg"
  location = var.location
  tags     = local.tags
}

resource "azurerm_virtual_network" "this" {
  name                = "${var.name}-vnet"
  resource_group_name = azurerm_resource_group.this.name
  location            = azurerm_resource_group.this.location
  address_space       = [local.vnet]
  tags                = local.tags
}

resource "azurerm_subnet" "nodes" {
  name                 = "aks-nodes"
  resource_group_name  = azurerm_resource_group.this.name
  virtual_network_name = azurerm_virtual_network.this.name
  address_prefixes     = [local.nodes]
}

resource "azurerm_subnet" "postgres" {
  name                 = "postgres-flexible"
  resource_group_name  = azurerm_resource_group.this.name
  virtual_network_name = azurerm_virtual_network.this.name
  address_prefixes     = [local.postgres]
  service_endpoints    = ["Microsoft.Storage"]

  delegation {
    name = "postgres-flexible"

    service_delegation {
      name    = "Microsoft.DBforPostgreSQL/flexibleServers"
      actions = ["Microsoft.Network/virtualNetworks/subnets/join/action"]
    }
  }
}

resource "azurerm_subnet" "endpoints" {
  name                 = "private-endpoints"
  resource_group_name  = azurerm_resource_group.this.name
  virtual_network_name = azurerm_virtual_network.this.name
  address_prefixes     = [local.endpoints]
}

resource "azurerm_private_dns_zone" "this" {
  for_each            = local.private_zones
  name                = each.value
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_private_dns_zone_virtual_network_link" "this" {
  for_each              = local.private_zones
  name                  = "${var.name}-${each.key}"
  resource_group_name   = azurerm_resource_group.this.name
  private_dns_zone_name = azurerm_private_dns_zone.this[each.key].name
  virtual_network_id    = azurerm_virtual_network.this.id
  registration_enabled  = false
  tags                  = local.tags
}
