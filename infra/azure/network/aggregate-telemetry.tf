variable "aggregate_telemetry" {
  description = "Optional existing privately reachable OTLP HTTPS collector. DNS, certificate trust and downstream ingestion require independent review."
  type = object({
    collector_host = string
    profiles       = set(string)
    collector_ca_base64 = optional(string)
  })
  default = null

  validation {
    condition = var.aggregate_telemetry == null ? true : (
      length(var.aggregate_telemetry.collector_host) <= 253 &&
      (endswith(var.aggregate_telemetry.collector_host, ".internal") || !strcontains(var.aggregate_telemetry.collector_host, ".")) &&
      alltrue([for label in split(".", var.aggregate_telemetry.collector_host) : can(regex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", label))]) &&
      !contains(["application.internal", "email-api.internal"], var.aggregate_telemetry.collector_host) &&
      (var.aggregate_telemetry.collector_ca_base64 == null ? true : (length(var.aggregate_telemetry.collector_ca_base64) >= 4 && length(var.aggregate_telemetry.collector_ca_base64) <= 10924 && can(regex("^[A-Za-z0-9+/]+={0,2}$",var.aggregate_telemetry.collector_ca_base64)))) &&
      length(var.aggregate_telemetry.profiles) > 0 &&
      alltrue([for profile in var.aggregate_telemetry.profiles : contains(["api", "dispatch", "dns-refresh", "retention"], profile)])
    )
    error_message = "Use an explicit internal DNS collector name and selected email runtime profiles."
  }
}

locals {
  telemetry_profiles = var.aggregate_telemetry == null ? toset([]) : var.aggregate_telemetry.profiles
  telemetry_flags = {
    for profile in local.telemetry_profiles : profile => merge({
      Telemetry__MetricsEnabled  = "true"
      Telemetry__MetricsEndpoint = "https://${var.aggregate_telemetry.collector_host}:4318/v1/metrics"
    }, var.aggregate_telemetry.collector_ca_base64 == null ? {} : { Telemetry__MetricsCaBase64 = var.aggregate_telemetry.collector_ca_base64 })
  }
}

resource "terraform_data" "telemetry_gate" {
  count = var.aggregate_telemetry == null ? 0 : 1
  lifecycle {
    precondition {
      condition = var.metrics_collector == null ? endswith(var.aggregate_telemetry.collector_host,".internal") : (local.metrics_collector_create && var.aggregate_telemetry.collector_host == local.metrics_collector_name && var.aggregate_telemetry.collector_ca_base64 != null)
      error_message = "For the managed collector, require its exact internal app name and explicit private CA; otherwise use a reviewed .internal collector host."
    }
    precondition {
      condition = alltrue([for profile in local.telemetry_profiles :
        profile == "api" ? local.email_api_create : contains(keys(local.worker_create), profile)
      ])
      error_message = "Select only explicitly configured email workloads; telemetry must not create or activate a workload."
    }
    precondition {
      condition = var.admin_portal == null ? true : var.aggregate_telemetry.collector_host != var.admin_portal.host
      error_message = "The administrative origin is not a metrics collector."
    }
    precondition {
      condition = var.email_edge == null ? true : var.aggregate_telemetry.collector_host != var.email_edge.host
      error_message = "The email edge is not a metrics collector."
    }
  }
}
