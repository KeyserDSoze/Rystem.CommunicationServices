# Written by tools/azure/install.py from the operator's settings and preset (docs/azure-install.md).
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
  description = "Installation name, used in resource names."
  type        = string

  validation {
    condition     = can(regex("^[a-z][a-z0-9-]{1,18}[a-z0-9]$", var.name)) && !strcontains(var.name, "--")
    error_message = "Use 3 to 20 lowercase letters, digits and nonconsecutive internal hyphens."
  }
}

variable "operator_ip_ranges" {
  description = "Public IPv4 ranges (CIDR) allowed to reach the Kubernetes API, where the installer runs."
  type        = list(string)

  validation {
    condition = length(var.operator_ip_ranges) >= 1 && length(var.operator_ip_ranges) <= 20 && alltrue([
      for range in var.operator_ip_ranges : try(
        can(cidrnetmask(range)) && tonumber(split("/", range)[1]) >= 16 &&
        cidrhost(range, 0) == split("/", range)[0] &&
        !can(regex("^(0\\.|10\\.|127\\.|192\\.168\\.|172\\.(1[6-9]|2[0-9]|3[01])\\.)", range)),
      false)
    ])
    error_message = "List 1 to 20 public IPv4 ranges such as 203.0.113.10/32; /16 is the widest accepted."
  }
}

variable "kubernetes_version" {
  description = "AKS minor version, one the KEDA release of tools/azure/install.py is tested with."
  type        = string
  default     = "1.36"

  validation {
    condition     = can(regex("^1\\.3[4-6]$", var.kubernetes_version))
    error_message = "Use 1.34, 1.35 or 1.36."
  }
}

variable "sku_tier" {
  description = "Free, or Standard with the uptime SLA of the API server."
  type        = string
  default     = "Free"

  validation {
    condition     = contains(["Free", "Standard"], var.sku_tier)
    error_message = "Use Free or Standard."
  }
}

variable "zones" {
  description = "Availability zones of the nodes, or empty."
  type        = list(string)
  default     = []

  validation {
    condition     = alltrue([for zone in var.zones : contains(["1", "2", "3"], zone)])
    error_message = "Zones are 1, 2 and 3."
  }
}

variable "system_pool" {
  description = "Node pool of the cluster's own services and, without a user pool, of the applications."
  type = object({
    vm_size         = string
    min_count       = number
    max_count       = number
    os_disk_size_gb = optional(number, 64)
  })
  default = { vm_size = "Standard_D4as_v5", min_count = 1, max_count = 2 }

  validation {
    # AKS refuses burstable (B) sizes and nodes with less than 4 vCPUs or 4 GB in a system pool.
    condition     = !can(regex("^Standard_B", var.system_pool.vm_size)) && var.system_pool.min_count >= 1 && var.system_pool.max_count >= var.system_pool.min_count && var.system_pool.max_count <= 100
    error_message = "A system pool needs a non-burstable size with 4 vCPUs or more, at least one node and max_count at least min_count."
  }
}

variable "user_pool" {
  description = "Optional separate node pool for the applications."
  type = object({
    vm_size         = string
    min_count       = number
    max_count       = number
    os_disk_size_gb = optional(number, 64)
  })
  default = null

  validation {
    condition     = var.user_pool == null ? true : var.user_pool.min_count >= 0 && var.user_pool.max_count >= max(var.user_pool.min_count, 1) && var.user_pool.max_count <= 100
    error_message = "max_count is at least 1 and at least min_count."
  }
}

variable "postgres_sku" {
  description = "PostgreSQL Flexible Server compute."
  type        = string
  default     = "B_Standard_B2s"

  validation {
    condition     = can(regex("^(B|GP|MO)_Standard_[A-Za-z0-9_]+$", var.postgres_sku))
    error_message = "Use a Flexible Server SKU such as B_Standard_B2s or GP_Standard_D2ds_v5."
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

variable "postgres_high_availability" {
  description = "A standby server in another zone."
  type        = bool
  default     = false

  validation {
    condition     = !var.postgres_high_availability || (!startswith(var.postgres_sku, "B_") && length(var.zones) >= 2)
    error_message = "High availability needs a GP or MO server and at least two zones."
  }
}

variable "postgres_max_connections" {
  description = "Connection limit; null keeps the default of the server size."
  type        = number
  default     = null

  validation {
    condition     = var.postgres_max_connections == null ? true : var.postgres_max_connections >= 50 && var.postgres_max_connections <= 5000
    error_message = "Use 50 to 5000."
  }
}

variable "mail" {
  description = "Receiving, IMAP, submission and the page of mail users."
  type        = bool
  default     = false
}

variable "direct_delivery" {
  description = "Deliver to other servers on port 25 from the fixed address. Azure allows it only for some subscriptions."
  type        = bool
  default     = false

  validation {
    condition     = !var.direct_delivery || var.mail
    error_message = "Direct delivery needs mail."
  }
}

variable "attachments" {
  description = "Files sent with the public API: content storage and the identities that reach it."
  type        = bool
  default     = false
}

variable "marketplace" {
  description = "Sell the installation on the Azure Marketplace through the Licensing Hub."
  type        = bool
  default     = false
}

variable "webhooks" {
  description = "Send signed webhooks to customers' applications."
  type        = bool
  default     = false
}

variable "hostnames" {
  description = "Public names: portal and api; with mail also user, mx, imap and submission; egress for direct delivery."
  type        = map(string)

  validation {
    condition = alltrue([for name, host in var.hostnames :
      contains(["portal", "api", "user", "mx", "imap", "submission", "egress"], name) &&
      can(regex("^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.){2,}[a-z]([a-z0-9-]{0,61}[a-z0-9])?$", host))
    ])
    error_message = "Use lowercase host names below a domain you control, such as mail.example.com."
  }

  validation {
    condition = alltrue([for name in concat(["portal", "api"], var.mail ? ["user", "mx", "imap", "submission"] : [],
    var.direct_delivery ? ["egress"] : []) : contains(keys(var.hostnames), name)])
    error_message = "portal and api are needed; with mail also user, mx, imap and submission; with direct delivery egress."
  }
}

variable "reverse_dns" {
  description = "Set the reverse name of the outbound address; Azure accepts it only once the egress name resolves to it."
  type        = bool
  default     = false
}

variable "dns_zone_id" {
  description = "Public Azure DNS zone for the certificate challenges; records of names inside it are created too."
  type        = string

  validation {
    condition     = can(regex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.Network/dnsZones/[a-z0-9._-]+$", var.dns_zone_id))
    error_message = "Supply the resource ID of a public Azure DNS zone."
  }
}

variable "dns_providers" {
  description = "DNS providers the portal offers for one-click apply."
  type        = set(string)
  default     = []

  validation {
    condition     = alltrue([for provider in var.dns_providers : contains(["azure_dns", "cloudflare", "route53", "google_cloud_dns"], provider)])
    error_message = "Choose from azure_dns, cloudflare, route53 and google_cloud_dns."
  }
}

variable "dns_provisioning_zone_ids" {
  description = "Azure DNS zones the portal may write (one-click DNS apply)."
  type        = set(string)
  default     = []

  validation {
    condition     = length(var.dns_provisioning_zone_ids) <= 50 && alltrue([for id in var.dns_provisioning_zone_ids : can(regex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.Network/dnsZones/[a-z0-9._-]+$", id))])
    error_message = "List complete resource IDs of public DNS zones."
  }
}

variable "log_daily_quota_gb" {
  description = "Daily cap of the application logs kept 30 days. Null disables log collection."
  type        = number
  default     = 0.15

  validation {
    condition     = var.log_daily_quota_gb == null ? true : var.log_daily_quota_gb >= 0.1 && var.log_daily_quota_gb <= 100
    error_message = "Use 0.1 to 100 GB per day, or null."
  }
}

variable "existing_secrets" {
  description = "Secrets the vault already holds. A reader is granted a secret only once it exists."
  type        = set(string)
  default     = []
}

variable "tags" {
  type    = map(string)
  default = {}
}
