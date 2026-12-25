variable "email_candidate_profiles" {
  description = "Review-only email database configuration profiles. Never activates a workload or worker."
  type        = set(string)
  default     = []

  validation {
    condition     = alltrue([for profile in var.email_candidate_profiles : contains(["api", "dispatch", "dns-refresh", "retention"], profile)])
    error_message = "Select only the reviewed email candidate profiles."
  }
}

locals {
  email_candidate_profile_capabilities = {
    api = ["PostgresApiKeyIngress", "PostgresApiKeyAuthentication", "PostgresApiKeySendAuthorization", "PostgresEmailOutbox", "PostgresOutboxStatus"]
    dispatch = ["PostgresOutboxWorker", "PostgresDkimSigning"]
    dns-refresh = ["PostgresDnsWorker"]
    retention = ["PostgresOutboxRetention"]
  }
  email_candidate_roles = {
    Postgres                    = "rystem_auth"
    PostgresTenant              = "rystem_tenant"
    PostgresApiKeyIngress       = "rystem_api_key_ingress"
    PostgresApiKeyAuthentication = "rystem_api_key_auth"
    PostgresApiKeySendAuthorization = "rystem_api_key_send"
    PostgresEmailOutbox         = "rystem_outbox_enqueue"
    PostgresOutboxStatus        = "rystem_outbox_status"
    PostgresOutboxWorker        = "rystem_outbox_worker"
    PostgresDkimSigning         = "rystem_signing"
    PostgresDnsWorker           = "rystem_dns_worker"
    PostgresOutboxRetention     = "rystem_outbox_retention"
    PostgresFeedbackCorrelation = "rystem_feedback_correlation"
    PostgresRecipientBounce     = "rystem_bounce_feedback"
    PostgresDnsProvisioning     = "rystem_dns_provisioning"
  }
  email_candidate_required = length(var.email_candidate_profiles) == 0 ? toset([]) : toset(concat(
    ["Postgres", "PostgresTenant"],
    flatten([for profile in var.email_candidate_profiles : lookup(local.email_candidate_profile_capabilities, profile, [])])
  ))
  email_candidate_ready = var.postgres != null && length(setsubtract(local.email_candidate_required, var.database_capabilities)) == 0
}

resource "terraform_data" "email_candidate_gate" {
  count = length(var.email_candidate_profiles) == 0 ? 0 : 1
  lifecycle {
    precondition {
      condition     = local.email_candidate_ready
      error_message = "All selected profiles require the private database and their exact dedicated identities."
    }
  }
}

# Intentionally not consumed by ANY Container App. The output is a review
# artifact only, not a serving environment or an activation switch.
output "email_candidate_database_contract" {
  value = length(var.email_candidate_profiles) > 0 && local.email_candidate_ready ? {
    review_only = true
    profiles    = sort(tolist(var.email_candidate_profiles))
    identities  = { for capability in local.email_candidate_required : capability => {
      client_id    = azurerm_user_assigned_identity.database[capability].client_id
      resource_id  = azurerm_user_assigned_identity.database[capability].id
      sql_role     = local.email_candidate_roles[capability]
      connection   = "Host=${azurerm_postgresql_flexible_server.this[0].fqdn};Database=rystem;Username=${local.email_candidate_roles[capability]};Search Path=rystem;SSL Mode=VerifyFull"
    } }
    required_runtime_secret_slots = contains(var.email_candidate_profiles, "dispatch") ? ["DkimWrappingKey", "SmtpPassword"] : []
    disabled_features = {
      EmailPublicApi__Enabled       = "false"
      EmailDkim__Enabled            = "false"
      EmailOutbox__DispatchEnabled  = "false"
      EmailDns__RefreshEnabled      = "false"
      EmailOutbox__RetentionEnabled = "false"
      EmailDsn__IntakeEnabled       = "false"
    }
  } : null
}

variable "email_templates" {
  description = "Offer email templates in the database and email API applications. Apply deploy/database/optional/email_templates.sql first; the API refuses to start if flag and grants disagree."
  type        = bool
  default     = false
}

locals {
  email_template_flags = var.email_templates ? { EmailTemplates__Enabled = "true" } : {}
}
