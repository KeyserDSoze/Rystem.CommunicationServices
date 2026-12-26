# The optional mail server (var.mail_server): the mail hosts, a virus scanner and a resolver as containers on one
# Linux VM with a fixed public address. tools/azure/install.py deploys them through the management API.
locals {
  mail_server = var.mail_server != null
  # Hosts, and the mail features of the applications, run only after the content key and the grants exist.
  mail_release = local.mail_server && try(var.app_release.mail, false)
  mail_direct  = try(var.mail_server.direct_delivery, false)

  mail_hosts = local.mail_server ? {
    mx         = var.mail_server.hostname
    imap       = coalesce(var.mail_server.imap_hostname, var.mail_server.hostname)
    submission = coalesce(var.mail_server.submission_hostname, var.mail_server.hostname)
  } : {}
  mail_names = local.mail_server ? distinct([local.mail_hosts.mx, local.mail_hosts.imap, local.mail_hosts.submission]) : []

  mail_private_ip = cidrhost(cidrsubnet(local.vnet, 4, 3), 4)

  # Database capabilities the hosts of this server connect with.
  mail_capabilities = local.mail_server ? concat(
    ["PostgresMx", "PostgresMailAuth", "PostgresMailAccess", "PostgresMailSubmit"],
    local.mail_direct ? ["PostgresDelivery", "PostgresDkimSigning"] : []
  ) : []
  mail_secrets = local.mail_server ? concat(
    ["content-encryption-key"], local.mail_direct ? ["dkim-wrapping-key"] : []
  ) : []

  # Read the same way by every process that handles mail.
  content_settings = local.mail_server ? {
    ContentStorage__Mode                           = "AzureManagedIdentity"
    ContentStorage__Azure__ContainerUri            = "https://${azurerm_storage_account.this.name}.blob.core.windows.net/${azurerm_storage_container.content.name}"
    ContentStorage__Azure__ManagedIdentityClientId = azurerm_user_assigned_identity.mail["content"].client_id
    ContentStorage__Encryption__ActiveKeyId        = "k1"
  } : {}

  # Addresses inside the server's container network.
  mail_network  = "172.30.0.0/24"
  mail_resolver = "172.30.0.10"
  mail_scanner  = "172.30.0.11"

  # Small pools: the database allows 120 connections for everything.
  mail_pools = {
    mx         = { PostgresMx = 3 }
    imap       = { PostgresMailAuth = 3, PostgresMailAccess = 5 }
    submission = { PostgresMailAuth = 3, PostgresMailSubmit = 3 }
    delivery   = { PostgresDelivery = 4, PostgresDkimSigning = 2 }
  }

  mail_base_environment = local.mail_release ? { for role, pools in local.mail_pools : role => merge(
    local.production,
    local.content_settings,
    {
      ASPNETCORE_HTTP_PORTS        = ""
      MailHost__Role               = role
      DatabaseAuthentication__Mode = "AzureManagedIdentity"
      EmailDns__ResolverAddress    = local.mail_resolver
      EmailDns__ResolverPort       = "5353"
    },
    { for capability, size in pools : "ConnectionStrings__${capability}" => "Host=${azurerm_postgresql_flexible_server.this.fqdn};Database=rystem;Username=${local.capabilities[capability]};Search Path=rystem;SSL Mode=VerifyFull;Maximum Pool Size=${size}" },
    { for capability, size in pools : "DatabaseAuthentication__ManagedIdentityClientIds__${capability}" => azurerm_user_assigned_identity.capability[capability].client_id },
  ) if role != "delivery" || local.mail_direct } : {}

  # The roles that accept connections: certificate, buffer space and scanner.
  mail_listener_environment = local.mail_release ? { for role, usage in { mx = "Mx", imap = "Imap", submission = "Submission" } : role => {
    "${usage}__Enabled"                     = "true"
    "${usage}__BufferDirectory"             = "/buffer"
    "MailPlatform__${usage}HostName"        = local.mail_hosts[role]
    ContentScanner__Clamd__Host             = "clamav"
    Certificates__Enabled                   = "true"
    Certificates__Hosts__0__HostName        = local.mail_hosts[role]
    Certificates__Hosts__0__Usages          = usage
    Certificates__Hosts__0__DefaultFor      = usage
    Certificates__Hosts__0__CertificatePath = "/certificates/fullchain.pem"
    Certificates__Hosts__0__KeyPath         = "/certificates/privkey.pem"
  } } : {}

  mail_logging = { driver = "json-file", options = { "max-size" = "10m", "max-file" = "5" } }

  mail_image = local.mail_release ? { for name in ["mailhost", "clamav", "resolver"] : name => "${azurerm_container_registry.this.login_server}/rystem/${name}@${var.app_release.images[name]}" } : {}

  mail_host_service = local.mail_release ? {
    image        = local.mail_image["mailhost"]
    restart      = "on-failure"
    read_only    = true
    cap_drop     = ["ALL"]
    security_opt = ["no-new-privileges:true"]
    tmpfs        = ["/tmp:rw,noexec,nosuid,nodev,size=64m"]
    logging      = local.mail_logging
  } : null

  # The secrets are read from a file in memory, so that they are not kept in the container configuration on disk.
  mail_entrypoint = ["/bin/sh", "-c", "set -a && . /run/secrets/env && exec dotnet MailHost.dll"]

  mail_listeners = local.mail_release ? {
    mx         = { ports = ["25:2525"], address = "172.30.0.12", memory = "1g", grace = "150s", extra = { Mx__Mode = "Full" } }
    imap       = { ports = ["993:9930"], address = "172.30.0.13", memory = "1536m", grace = "90s", extra = {} }
    submission = { ports = ["465:4650", "587:5870"], address = "172.30.0.14", memory = "1536m", grace = "90s", extra = {} }
  } : {}

  mail_compose = local.mail_release ? {
    name = "rystem"
    services = merge(
      {
        # DNSSEC-validating resolver for the checks of received mail.
        unbound = merge({
          image        = local.mail_image["resolver"]
          restart      = "on-failure"
          read_only    = true
          cap_drop     = ["ALL"]
          security_opt = ["no-new-privileges:true"]
          tmpfs        = ["/tmp:rw,noexec,nosuid,nodev,size=16m"]
          volumes      = ["/etc/rystem/unbound.conf:/etc/unbound/rystem.conf:ro"]
          networks     = { mail = { ipv4_address = local.mail_resolver } }
          mem_limit    = "256m"
          logging      = local.mail_logging
        }, { for key, value in { ports = ["127.0.0.1:5353:5353/udp", "127.0.0.1:5353:5353/tcp"] } : key => value if local.mail_direct })
        # Updates its signatures itself.
        clamav = {
          image        = local.mail_image["clamav"]
          restart      = "on-failure"
          security_opt = ["no-new-privileges:true"]
          volumes      = ["signatures:/var/lib/clamav"]
          networks     = { mail = { ipv4_address = local.mail_scanner } }
          mem_limit    = "4g"
          logging      = local.mail_logging
        }
      },
      { for role, listener in local.mail_listeners : role => merge(local.mail_host_service, {
        entrypoint  = local.mail_entrypoint
        environment = merge(local.mail_base_environment[role], local.mail_listener_environment[role], listener.extra)
        ports       = listener.ports
        volumes = [
          "/etc/rystem/certificates:/certificates:ro",
          "/var/lib/rystem/buffer/${role}:/buffer",
          "/run/rystem/hosts.env:/run/secrets/env:ro",
        ]
        networks          = { mail = { ipv4_address = listener.address } }
        mem_limit         = listener.memory
        stop_grace_period = listener.grace
        healthcheck = {
          test         = ["CMD", "dotnet", "MailHost.dll", "--health-probe"]
          interval     = "15s"
          retries      = 4
          start_period = "30s"
        }
      }) },
      { for name, service in { delivery = merge(local.mail_host_service, {
        entrypoint = local.mail_entrypoint
        environment = merge(try(local.mail_base_environment["delivery"], {}), {
          ASPNETCORE_URLS               = "http://127.0.0.1:8081"
          EmailDns__ResolverAddress     = "127.0.0.1"
          EmailDelivery__Enabled        = "true"
          EmailDelivery__Kinds          = "direct"
          EmailDelivery__NodeName       = "mail-vm"
          EmailDelivery__LocalAddresses = local.mail_private_ip
          EmailDelivery__EgressCheckUrl = var.mail_server.egress_check_url
          EmailDkim__Enabled            = "true"
          EmailDkim__WrappingKeyId      = "azure-1"
        })
        volumes = ["/run/rystem/delivery.env:/run/secrets/env:ro"]
        # Mail leaves from the server's own address, without translation by Docker.
        network_mode      = "host"
        mem_limit         = "1g"
        stop_grace_period = "150s"
      }) } : name => service if local.mail_direct }
    )
    networks = { mail = { ipam = { config = [{ subnet = local.mail_network }] } } }
    volumes  = { signatures = {} }
  } : null

  # Settings of vm/mail.sh; none of them is secret.
  mail_env = local.mail_server ? {
    VAULT_URI         = azurerm_key_vault.this.vault_uri
    SECRETS_CLIENT_ID = azurerm_user_assigned_identity.mail["secrets"].client_id
    PULL_CLIENT_ID    = azurerm_user_assigned_identity.job["pull"].client_id
    TENANT_ID         = data.azurerm_client_config.current.tenant_id
    REGISTRY          = azurerm_container_registry.this.login_server
    MAIL_SECRETS      = join(" ", local.mail_secrets)
    CERTIFICATE_NAMES = join(" ", local.mail_names)
    ACME_EMAIL        = var.mail_server.acme_email
    SERVICES          = join(" ", concat(["unbound", "clamav", "mx", "imap", "submission"], local.mail_direct ? ["delivery"] : []))
    BUFFER_ROLES      = "mx imap submission"
    BLOCKED_ADDRESSES = "${local.mail_resolver} ${local.mail_scanner}"
  } : {}

  mail_unbound = <<-EOT
    server:
        interface: 0.0.0.0
        port: 5353
        access-control: 127.0.0.0/8 allow
        access-control: ${local.mail_network} allow
        do-ip6: no
        chroot: ""
        username: ""
        pidfile: ""
        use-syslog: no
        logfile: ""
        verbosity: 0
        module-config: "validator iterator"
        auto-trust-anchor-file: "/tmp/root.key"
        hide-identity: yes
        hide-version: yes
        cache-max-ttl: 300
        cache-max-negative-ttl: 60
    remote-control:
        control-enable: no
  EOT
}

# Content of stored mail, encrypted by the applications before it is written. It stays when the server is removed.
resource "azurerm_storage_container" "content" {
  name                  = "mail-content"
  storage_account_id    = azurerm_storage_account.this.id
  container_access_type = "private"

  lifecycle {
    prevent_destroy = true
  }
}

# Removed messages stay recoverable for the 30 days of soft delete, not forever as old blob versions.
resource "azurerm_storage_management_policy" "content" {
  storage_account_id = azurerm_storage_account.this.id

  rule {
    name    = "mail-content-old-versions"
    enabled = true

    filters {
      prefix_match = ["${azurerm_storage_container.content.name}/"]
      blob_types   = ["blockBlob"]
    }

    actions {
      version {
        delete_after_days_since_creation = 30
      }
    }
  }
}

resource "azurerm_user_assigned_identity" "mail" {
  for_each            = toset(local.mail_server ? ["content", "secrets"] : [])
  name                = each.key == "content" ? "${var.name}-content" : "${var.name}-mail-secrets"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_role_assignment" "content" {
  count                            = local.mail_server ? 1 : 0
  scope                            = azurerm_storage_container.content.id
  role_definition_name             = "Storage Blob Data Contributor"
  principal_id                     = azurerm_user_assigned_identity.mail["content"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

# Scoped to one secret, so it is created after the seed job has written that secret.
resource "azurerm_role_assignment" "mail_secret" {
  for_each                         = toset(local.mail_release ? local.mail_secrets : [])
  scope                            = "${azurerm_key_vault.this.id}/secrets/${each.key}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = azurerm_user_assigned_identity.mail["secrets"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_subnet" "mail" {
  count                = local.mail_server ? 1 : 0
  name                 = "mail-server"
  resource_group_name  = azurerm_resource_group.this.name
  virtual_network_name = azurerm_virtual_network.this.name
  address_prefixes     = [cidrsubnet(local.vnet, 4, 3)]
}

resource "azurerm_network_security_group" "mail" {
  count               = local.mail_server ? 1 : 0
  name                = "${var.name}-mail"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name

  security_rule {
    name                       = "mail"
    priority                   = 100
    direction                  = "Inbound"
    access                     = "Allow"
    protocol                   = "Tcp"
    source_port_range          = "*"
    destination_port_ranges    = ["25", "465", "587", "993"]
    source_address_prefix      = "Internet"
    destination_address_prefix = "*"
  }

  # The certificate authority checks that the names lead here (certbot, HTTP-01).
  security_rule {
    name                       = "certificate-challenge"
    priority                   = 110
    direction                  = "Inbound"
    access                     = "Allow"
    protocol                   = "Tcp"
    source_port_range          = "*"
    destination_port_range     = "80"
    source_address_prefix      = "Internet"
    destination_address_prefix = "*"
  }

  dynamic "security_rule" {
    for_each = length(var.mail_server.ssh_source_ranges) > 0 ? [1] : []
    content {
      name                       = "operator-ssh"
      priority                   = 200
      direction                  = "Inbound"
      access                     = "Allow"
      protocol                   = "Tcp"
      source_port_range          = "*"
      destination_port_range     = "22"
      source_address_prefixes    = var.mail_server.ssh_source_ranges
      destination_address_prefix = "*"
    }
  }

  # Also from inside the virtual network: nothing else needs to reach this server.
  security_rule {
    name                       = "deny-other-inbound"
    priority                   = 4096
    direction                  = "Inbound"
    access                     = "Deny"
    protocol                   = "*"
    source_port_range          = "*"
    destination_port_range     = "*"
    source_address_prefix      = "*"
    destination_address_prefix = "*"
  }

  tags = local.tags
}

resource "azurerm_subnet_network_security_group_association" "mail" {
  count                     = local.mail_server ? 1 : 0
  subnet_id                 = azurerm_subnet.mail[0].id
  network_security_group_id = azurerm_network_security_group.mail[0].id
}

resource "azurerm_public_ip" "mail" {
  count               = local.mail_server ? 1 : 0
  name                = "${var.name}-mail"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  allocation_method   = "Static"
  sku                 = "Standard"
  # Azure accepts it only once the name resolves to this address; the installer checks that first.
  reverse_fqdn = try(var.app_release.reverse_fqdn, null) == null ? null : "${var.app_release.reverse_fqdn}."
  tags         = local.tags
}

resource "azurerm_network_interface" "mail" {
  count               = local.mail_server ? 1 : 0
  name                = "${var.name}-mail"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name

  ip_configuration {
    name                          = "mail"
    subnet_id                     = azurerm_subnet.mail[0].id
    private_ip_address_allocation = "Static"
    private_ip_address            = local.mail_private_ip
    public_ip_address_id          = azurerm_public_ip.mail[0].id
  }

  tags = local.tags
}

resource "azurerm_linux_virtual_machine" "mail" {
  count                 = local.mail_server ? 1 : 0
  name                  = "${var.name}-mail"
  computer_name         = "mail"
  location              = azurerm_resource_group.this.location
  resource_group_name   = azurerm_resource_group.this.name
  size                  = var.mail_server.vm_size
  network_interface_ids = [azurerm_network_interface.mail[0].id]
  admin_username        = "rystem"
  secure_boot_enabled   = true
  vtpm_enabled          = true

  disable_password_authentication = true

  admin_ssh_key {
    username   = "rystem"
    public_key = var.mail_server.ssh_public_key
  }

  identity {
    type = "UserAssigned"
    identity_ids = concat(
      [azurerm_user_assigned_identity.job["pull"].id],
      [for capability in local.mail_capabilities : azurerm_user_assigned_identity.capability[capability].id],
      [azurerm_user_assigned_identity.mail["content"].id, azurerm_user_assigned_identity.mail["secrets"].id]
    )
  }

  os_disk {
    caching              = "ReadWrite"
    storage_account_type = "StandardSSD_LRS"
    disk_size_gb         = 64
  }

  source_image_reference {
    publisher = "Canonical"
    offer     = "ubuntu-24_04-lts"
    sku       = "server"
    version   = "latest"
  }

  tags = local.tags

  depends_on = [
    azurerm_subnet_network_security_group_association.mail,
    azurerm_role_assignment.pull,
    azurerm_role_assignment.content,
    azurerm_private_endpoint.data,
    azurerm_private_dns_zone_virtual_network_link.this,
  ]

  lifecycle {
    # A new key would replace the server; add keys on the server instead.
    ignore_changes = [admin_ssh_key]
  }
}

# Address records of the mail names, when the domain is hosted in Azure DNS.
resource "azurerm_dns_a_record" "mail" {
  for_each            = toset(var.dns_zone_id == null ? [] : local.mail_names)
  name                = trimsuffix(each.key, ".${split("/", var.dns_zone_id)[8]}")
  zone_name           = split("/", var.dns_zone_id)[8]
  resource_group_name = split("/", var.dns_zone_id)[4]
  ttl                 = 300
  records             = [azurerm_public_ip.mail[0].ip_address]
  tags                = local.tags
}
