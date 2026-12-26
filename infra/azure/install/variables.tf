variable "subscription_id" {
  description = "Azure subscription that receives the installation."
  type        = string

  validation {
    condition     = can(regex("^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$", var.subscription_id)) && var.subscription_id != "00000000-0000-0000-0000-000000000000"
    error_message = "Supply a nonzero subscription UUID."
  }
}

variable "location" {
  description = "Azure region, for example westeurope."
  type        = string

  validation {
    condition     = can(regex("^[a-z][a-z0-9]{1,39}$", var.location))
    error_message = "Use the canonical Azure region identifier."
  }
}

variable "name" {
  description = "Installation name, used in resource and host names."
  type        = string

  validation {
    condition     = can(regex("^[a-z][a-z0-9-]{1,18}[a-z0-9]$", var.name)) && !strcontains(var.name, "--")
    error_message = "Use 3 to 20 lowercase letters, digits and nonconsecutive internal hyphens."
  }
}

variable "operator_ip_ranges" {
  description = "Public IPv4 ranges (CIDR) allowed to open the administration portal."
  type        = list(string)

  validation {
    condition = length(var.operator_ip_ranges) >= 1 && length(var.operator_ip_ranges) <= 20 && alltrue([
      for range in var.operator_ip_ranges : try(
        can(cidrnetmask(range)) && tonumber(split("/", range)[1]) >= 16 &&
        cidrhost(range, 0) == split("/", range)[0] &&
        !can(regex("^(0\\.|10\\.|127\\.|192\\.168\\.|172\\.(1[6-9]|2[0-9]|3[01])\\.)", range)),
      false)
    ])
    error_message = "List 1 to 20 public IPv4 ranges such as 203.0.113.10/32; /16 is the widest accepted and private addresses never reach the public ingress."
  }
}

variable "api_hostname" {
  description = "Optional custom host name of the public sending API, served with a free managed certificate. Null uses the platform host name."
  type        = string
  default     = null

  validation {
    condition     = var.api_hostname == null ? true : length(var.api_hostname) <= 253 && can(regex("^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.){2,}[a-z]([a-z0-9-]{0,61}[a-z0-9])?$", var.api_hostname))
    error_message = "Use a lowercase host name below a domain you control, such as api.example.com (not the domain apex)."
  }
}

variable "dns_zone_id" {
  description = "Optional Azure DNS zone containing api_hostname and the names of the mail server; their records are then created too."
  type        = string
  default     = null

  validation {
    condition = var.dns_zone_id == null ? true : (
      can(regex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.Network/dnsZones/[a-z0-9._-]+$", var.dns_zone_id)) &&
      (var.api_hostname != null || var.mail_server != null) &&
      alltrue([for name in compact([var.api_hostname, try(var.mail_server.hostname, null), try(var.mail_server.imap_hostname, null), try(var.mail_server.submission_hostname, null)]) :
      endswith(name, ".${try(element(split("/", var.dns_zone_id), 8), "")}")])
    )
    error_message = "Supply the resource ID of the public Azure DNS zone that contains api_hostname and every name of mail_server."
  }
}

variable "mail_server" {
  description = "Optional mail server (receiving, IMAP, submission and, if asked for, direct delivery) on one Linux VM with a fixed public address. Null installs no mail server."
  type = object({
    hostname            = string
    imap_hostname       = optional(string)
    submission_hostname = optional(string)
    # Contact of the certificate account; setting it accepts the terms of Let's Encrypt.
    acme_email     = string
    ssh_public_key = string
    # SSH stays closed without them; the installer works through the Azure management API.
    ssh_source_ranges = optional(list(string), [])
    # Needs outbound TCP 25, which Azure gives only to some subscription types.
    direct_delivery  = optional(bool, false)
    egress_check_url = optional(string)
    vm_size          = optional(string, "Standard_B2as_v2")
  })
  default = null

  validation {
    condition = var.mail_server == null ? true : alltrue([
      for name in [var.mail_server.hostname, coalesce(var.mail_server.imap_hostname, var.mail_server.hostname), coalesce(var.mail_server.submission_hostname, var.mail_server.hostname)] :
      length(name) <= 253 && can(regex("^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.){2,}[a-z]([a-z0-9-]{0,61}[a-z0-9])?$", name))
    ])
    error_message = "Use lowercase host names below a domain you control, such as mail.example.com."
  }

  validation {
    condition = var.mail_server == null ? true : (
      can(regex("^[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\\.[A-Za-z]{2,}$", var.mail_server.acme_email)) &&
      can(regex("^(ssh-rsa|ssh-ed25519) [A-Za-z0-9+/=]+", var.mail_server.ssh_public_key))
    )
    error_message = "mail_server needs an e-mail address for the certificate authority and an RSA or Ed25519 SSH public key."
  }

  validation {
    condition = var.mail_server == null ? true : alltrue([
      for range in var.mail_server.ssh_source_ranges : try(
        can(cidrnetmask(range)) && tonumber(split("/", range)[1]) >= 16 && cidrhost(range, 0) == split("/", range)[0],
      false)
    ])
    error_message = "ssh_source_ranges lists public IPv4 ranges such as 203.0.113.10/32; /16 is the widest accepted."
  }

  validation {
    condition = var.mail_server == null ? true : (
      !var.mail_server.direct_delivery || can(regex("^https://[A-Za-z0-9._~:/?&=%-]+$", var.mail_server.egress_check_url))
    )
    error_message = "Direct delivery needs egress_check_url, an HTTPS service that answers with the address it sees."
  }
}

variable "spf_include" {
  description = "Optional SPF include of the relay provider, shown in the DNS setup of the portal."
  type        = string
  default     = null
}

variable "dns_provisioning_zone_ids" {
  description = "Optional Azure DNS zones the portal may write (one-click DNS apply)."
  type        = set(string)
  default     = []

  validation {
    condition     = length(var.dns_provisioning_zone_ids) <= 50 && alltrue([for id in var.dns_provisioning_zone_ids : can(regex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.Network/dnsZones/[a-z0-9._-]+$", id))])
    error_message = "List complete resource IDs of public DNS zones, never a resource group or subscription."
  }
}

variable "dns_providers" {
  description = "Other DNS providers the portal offers for one-click apply: cloudflare, route53, google_cloud_dns, and azure_dns for zones reached with their own application secret. Listed dns_provisioning_zone_ids already switch azure_dns on."
  type        = set(string)
  default     = []

  validation {
    condition     = alltrue([for provider in var.dns_providers : contains(["azure_dns", "cloudflare", "route53", "google_cloud_dns"], provider)])
    error_message = "Choose from azure_dns, cloudflare, route53 and google_cloud_dns."
  }
}

variable "postgres_sku" {
  description = "PostgreSQL Flexible Server compute. Burstable B1ms is the economy choice."
  type        = string
  default     = "B_Standard_B1ms"

  validation {
    condition     = can(regex("^(B|GP|MO)_Standard_[A-Za-z0-9_]+$", var.postgres_sku))
    error_message = "Use a Flexible Server SKU such as B_Standard_B1ms or GP_Standard_D2ds_v5."
  }
}

variable "postgres_storage_mb" {
  type    = number
  default = 32768

  validation {
    condition     = contains([32768, 65536, 131072, 262144, 524288, 1048576], var.postgres_storage_mb)
    error_message = "Use a supported storage tier."
  }
}

variable "api_max_replicas" {
  type    = number
  default = 1

  validation {
    condition     = var.api_max_replicas >= 1 && var.api_max_replicas <= 3 && floor(var.api_max_replicas) == var.api_max_replicas
    error_message = "Use 1 to 3 API replicas; more needs a larger database."
  }
}

variable "log_daily_quota_gb" {
  description = "Daily cap of platform and application logs kept 30 days. Null disables log export."
  type        = number
  default     = 0.2

  validation {
    condition     = var.log_daily_quota_gb == null ? true : var.log_daily_quota_gb >= 0.1 && var.log_daily_quota_gb <= 10
    error_message = "Use 0.1 to 10 GB per day, or null."
  }
}

variable "email_templates" {
  description = "Offer email templates in the portal and the public API. Grants the template functions and switches the applications on with the next release."
  type        = bool
  default     = false
}

variable "tags" {
  type    = map(string)
  default = {}
}

# The two variables below are written by tools/azure/install.py, step by step.
variable "images" {
  description = "Digests of the images built for the one-shot jobs. Null before the first build."
  type = object({
    application = string
    portal_edge = string
    api_edge    = string
    resolver    = string
    database    = string
    seed        = string
    mailhost    = optional(string)
    clamav      = optional(string)
  })
  default = null

  validation {
    condition     = var.images == null ? true : alltrue([for digest in values(var.images) : digest == null ? true : can(regex("^sha256:[0-9a-f]{64}$", digest)) && digest != "sha256:0000000000000000000000000000000000000000000000000000000000000000"])
    error_message = "Images are selected by nonzero sha256 digest."
  }
}

variable "app_release" {
  description = "Release served by the applications: digests, pinned secret versions and whether templates are on. Null before the database is ready."
  type = object({
    images = object({
      application = string
      portal_edge = string
      api_edge    = string
      resolver    = string
      database    = string
      seed        = string
      mailhost    = optional(string)
      clamav      = optional(string)
    })
    secret_versions = map(string)
    email_templates = optional(bool, false)
    mail            = optional(bool, false)
    reverse_fqdn    = optional(string)
  })
  default = null

  validation {
    condition = var.app_release == null ? true : (
      alltrue([for digest in values(var.app_release.images) : digest == null ? true : can(regex("^sha256:[0-9a-f]{64}$", digest)) && digest != "sha256:0000000000000000000000000000000000000000000000000000000000000000"]) &&
      contains([
        jsonencode(["backend-ca", "backend-pfx", "backend-pfx-password", "dkim-wrapping-key", "dns-credential-key", "relay-credential-key"]),
        jsonencode(["backend-ca", "backend-pfx", "backend-pfx-password", "content-encryption-key", "dkim-wrapping-key", "dns-credential-key", "relay-credential-key"]),
      ], jsonencode(sort(keys(var.app_release.secret_versions)))) &&
      alltrue([for version in values(var.app_release.secret_versions) : can(regex("^[0-9a-f]{32}$", version))])
    )
    error_message = "A release needs image digests and one version of each runtime secret."
  }

  validation {
    condition = var.app_release == null ? true : !var.app_release.mail || (
      var.app_release.images.mailhost != null && var.app_release.images.clamav != null &&
      contains(keys(var.app_release.secret_versions), "content-encryption-key")
    )
    error_message = "A release with mail needs the mail images and the content key."
  }
}
