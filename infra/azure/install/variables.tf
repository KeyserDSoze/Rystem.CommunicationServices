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
  description = "Optional Azure DNS zone containing api_hostname; the records for the managed certificate are then created too."
  type        = string
  default     = null

  validation {
    condition = var.dns_zone_id == null ? true : (
      can(regex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.Network/dnsZones/[a-z0-9._-]+$", var.dns_zone_id)) &&
      var.api_hostname != null &&
      endswith(coalesce(var.api_hostname, "-"), ".${try(element(split("/", var.dns_zone_id), 8), "")}")
    )
    error_message = "Supply the resource ID of the public Azure DNS zone that contains api_hostname."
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
  })
  default = null

  validation {
    condition     = var.images == null ? true : alltrue([for digest in values(var.images) : can(regex("^sha256:[0-9a-f]{64}$", digest)) && digest != "sha256:0000000000000000000000000000000000000000000000000000000000000000"])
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
    })
    secret_versions = map(string)
    email_templates = optional(bool, false)
  })
  default = null

  validation {
    condition = var.app_release == null ? true : (
      alltrue([for digest in values(var.app_release.images) : can(regex("^sha256:[0-9a-f]{64}$", digest)) && digest != "sha256:0000000000000000000000000000000000000000000000000000000000000000"]) &&
      jsonencode(sort(keys(var.app_release.secret_versions))) == jsonencode(["backend-ca", "backend-pfx", "backend-pfx-password", "dkim-wrapping-key", "dns-credential-key", "relay-credential-key"]) &&
      alltrue([for version in values(var.app_release.secret_versions) : can(regex("^[0-9a-f]{32}$", version))])
    )
    error_message = "A release needs image digests and one version of each runtime secret."
  }
}
