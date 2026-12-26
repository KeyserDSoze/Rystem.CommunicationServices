# One fixed address out: direct delivery and the allow lists of relays and providers name it.
resource "azurerm_public_ip" "egress" {
  name                = "${var.name}-egress"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  allocation_method   = "Static"
  sku                 = "Standard"
  zones               = var.zones
  reverse_fqdn        = var.reverse_dns && var.direct_delivery ? "${var.hostnames.egress}." : null
  tags                = local.tags
}

resource "azurerm_nat_gateway" "egress" {
  name                    = "${var.name}-nat"
  location                = azurerm_resource_group.this.location
  resource_group_name     = azurerm_resource_group.this.name
  sku_name                = "Standard"
  idle_timeout_in_minutes = 4
  tags                    = local.tags
}

resource "azurerm_nat_gateway_public_ip_association" "egress" {
  nat_gateway_id       = azurerm_nat_gateway.egress.id
  public_ip_address_id = azurerm_public_ip.egress.id
}

resource "azurerm_subnet_nat_gateway_association" "nodes" {
  subnet_id      = azurerm_subnet.nodes.id
  nat_gateway_id = azurerm_nat_gateway.egress.id
}

locals {
  # One address per web name (all on 443); the mail names share one, on their own ports.
  inbound = toset(concat(["portal", "api"], var.mail ? ["user", "mail"] : []))

  zone_name  = element(split("/", var.dns_zone_id), 8)
  zone_group = element(split("/", var.dns_zone_id), 4)
  record_ips = merge(
    { portal = "portal", api = "api" },
    var.mail ? { user = "user", mx = "mail", imap = "mail", submission = "mail" } : {}
  )
  records = merge(
    { for name, ip in local.record_ips : var.hostnames[name] => azurerm_public_ip.inbound[ip].ip_address... },
    var.direct_delivery ? { (var.hostnames.egress) = [azurerm_public_ip.egress.ip_address] } : {}
  )
}

resource "azurerm_public_ip" "inbound" {
  for_each            = local.inbound
  name                = "${var.name}-${each.key}"
  location            = azurerm_resource_group.addresses.location
  resource_group_name = azurerm_resource_group.addresses.name
  allocation_method   = "Static"
  sku                 = "Standard"
  zones               = var.zones
  tags                = local.tags
}

# Address records of the names inside the DNS zone; others are printed for the operator.
resource "azurerm_dns_a_record" "public" {
  for_each            = { for host, ips in local.records : host => ips if endswith(host, ".${local.zone_name}") }
  name                = trimsuffix(each.key, ".${local.zone_name}")
  zone_name           = local.zone_name
  resource_group_name = local.zone_group
  ttl                 = 300
  records             = distinct(each.value)
  tags                = local.tags
}
