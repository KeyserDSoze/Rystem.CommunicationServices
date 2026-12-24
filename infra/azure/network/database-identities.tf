variable "database_capabilities" {
  description = "Explicit backend capability names that receive distinct user-assigned managed identities. No SQL grants or workload attachment."
  type        = set(string)
  default     = []

  validation {
    condition = alltrue([for capability in var.database_capabilities : contains([
      "Postgres", "PostgresTenant", "PostgresApiKeyIngress", "PostgresApiKeyAuthentication",
      "PostgresApiKeySendAuthorization", "PostgresEmailOutbox", "PostgresOutboxStatus",
      "PostgresDnsWorker", "PostgresOutboxRetention", "PostgresOutboxWorker",
      "PostgresDkimSigning", "PostgresFeedbackCorrelation", "PostgresRecipientBounce", "PostgresDnsProvisioning"
    ], capability)]) && (length(var.database_capabilities) == 0 || (
      contains(var.database_capabilities, "Postgres") && contains(var.database_capabilities, "PostgresTenant")
    ))
    error_message = "Select only known runtime capability names; any nonempty selection must include Postgres and PostgresTenant."
  }
}

resource "azurerm_user_assigned_identity" "database" {
  for_each            = var.database_capabilities
  name                = "${var.prefix}-db-${lower(trimprefix(each.key, "Postgres") == "" ? "auth" : trimprefix(each.key, "Postgres"))}"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags

  lifecycle {
    prevent_destroy = true
    precondition {
      condition     = var.postgres != null
      error_message = "Database identities require the optional private PostgreSQL foundation."
    }
  }
}

# Public identifiers, not access tokens or passwords. Client IDs are the host
# configuration values; principal IDs identify the SQL service principals.
output "database_capability_identities" {
  value = { for capability, identity in azurerm_user_assigned_identity.database : capability => {
    id           = identity.id
    client_id    = identity.client_id
    principal_id = identity.principal_id
    name         = identity.name
  } }
}

output "database_managed_identity_client_ids" {
  value = { for capability, identity in azurerm_user_assigned_identity.database : capability => identity.client_id }
}
