variable "subscription_id" {
  description = "Explicit reviewed Azure subscription UUID. No ambient default."
  type        = string

  validation {
    condition     = can(regex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", var.subscription_id)) && var.subscription_id != "00000000-0000-0000-0000-000000000000"
    error_message = "Supply a nonzero subscription UUID."
  }
}

variable "prefix" {
  description = "Deployment-specific resource name prefix."
  type        = string

  validation {
    condition     = can(regex("^[a-z][a-z0-9-]{1,22}[a-z0-9]$", var.prefix)) && !strcontains(var.prefix, "--")
    error_message = "Use 3 to 24 lowercase letters, digits and nonconsecutive internal hyphens."
  }
}

variable "location" {
  description = "Explicit Azure region, reviewed for workload availability."
  type        = string

  validation {
    condition     = can(regex("^[a-z][a-z0-9]{1,39}$", var.location))
    error_message = "Use the canonical Azure region identifier."
  }
}

variable "vnet_cidr" {
  description = "Canonical unused 10/8 IPv4 /20 selected by the network operator. Three base /24 subnets and one optional App Service /24 are derived, without overlap."
  type        = string

  validation {
    condition     = try(startswith(var.vnet_cidr, "10.") && endswith(var.vnet_cidr, "/20") && cidrhost(var.vnet_cidr, 0) == split("/", var.vnet_cidr)[0] && can(cidrnetmask(var.vnet_cidr)), false)
    error_message = "Supply a canonical RFC1918 10.x.x.x/20 network."
  }
}

variable "tags" {
  description = "Nonsecret operator-defined ownership and environment tags."
  type        = map(string)
  default     = {}
}
