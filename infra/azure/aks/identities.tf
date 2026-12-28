# Same names as deploy/database/roles and the chart (contract tests).
locals {
  capabilities = {
    Postgres                        = "rystem_auth"
    PostgresTenant                  = "rystem_tenant"
    PostgresApiKeyIngress           = "rystem_api_key_ingress"
    PostgresApiKeyAuthentication    = "rystem_api_key_auth"
    PostgresApiKeySendAuthorization = "rystem_api_key_send"
    PostgresEmailOutbox             = "rystem_outbox_enqueue"
    PostgresOutboxStatus            = "rystem_outbox_status"
    PostgresDnsWorker               = "rystem_dns_worker"
    PostgresOutboxRetention         = "rystem_outbox_retention"
    PostgresOutboxWorker            = "rystem_outbox_worker"
    PostgresDkimSigning             = "rystem_signing"
    PostgresFeedbackCorrelation     = "rystem_feedback_correlation"
    PostgresRecipientBounce         = "rystem_bounce_feedback"
    PostgresDnsProvisioning         = "rystem_dns_provisioning"
    PostgresMx                      = "rystem_mx"
    PostgresDelivery                = "rystem_delivery"
    PostgresMailAccess              = "rystem_mail_access"
    PostgresMailAuth                = "rystem_mail_auth"
    PostgresMailSubmit              = "rystem_mail_submit"
    PostgresMailMaintenance         = "rystem_mail_maintenance"
    PostgresMailUser                = "rystem_mail_user"
    PostgresMarketplace             = "rystem_marketplace"
    PostgresWebhookDispatch         = "rystem_webhook_dispatch"
    PostgresEmailUpload             = "rystem_email_upload"
    PostgresContentRetention        = "rystem_content_retention"
  }

  # Which workload may act as which identity, and which identity may read which secret. Read by the contract
  # tests of the chart too.
  model = jsondecode(file("${path.module}/federations.json"))
  flags = {
    ""          = true
    dns         = length(local.dns_providers) > 0
    zones       = length(var.dns_provisioning_zone_ids) > 0
    mail        = var.mail
    direct      = var.direct_delivery
    marketplace = var.marketplace
    webhooks    = var.webhooks
    attachments = var.attachments
  }
  # Stored content: the mail of mail servers, and the files sent with the public API.
  content       = var.mail || var.attachments
  dns_providers = setunion(var.dns_providers, length(var.dns_provisioning_zone_ids) > 0 ? ["azure_dns"] : [])

  workload_identities = { for workload, groups in local.model.federations : workload => distinct(flatten([
    for flag, identities in groups : identities if local.flags[flag]
  ])) }
  federations = merge(
    merge([for workload, identities in local.workload_identities : {
      for identity in identities : "${workload}/${identity}" => { namespace = "rystem", account = workload, identity = identity }
    }]...),
    { "cert-manager/acme" = { namespace = "cert-manager", account = "cert-manager", identity = "acme" } }
  )

  secret_readers = toset(concat(["portal", "api", "dispatch"], var.mail ? ["user", "mail"] : [], var.direct_delivery ? ["delivery"] : [], var.webhooks ? ["webhooks"] : []))

  secret_grants = merge({}, [for reader, groups in local.model.secrets : {
    for secret in distinct(flatten([for flag, secrets in groups : secrets if local.flags[flag]])) :
    "${trimprefix(reader, "secrets:")}/${secret}" => { reader = reader, secret = secret }
    if contains(var.existing_secrets, secret)
  }]...)

  identities = merge(
    { for capability, identity in azurerm_user_assigned_identity.capability : "capability:${capability}" => identity },
    { for reader, identity in azurerm_user_assigned_identity.secrets : "secrets:${reader}" => identity },
    { for job, identity in azurerm_user_assigned_identity.job : job => identity },
    { keyring = azurerm_user_assigned_identity.keyring, acme = azurerm_user_assigned_identity.acme },
    { for identity in azurerm_user_assigned_identity.content : "content" => identity },
    { for identity in azurerm_user_assigned_identity.dns : "dns" => identity }
  )
}

# All capability roles get an identity, so deploy/database/provision.sh applies unchanged.
# An identity without a federated credential cannot be used by anyone.
resource "azurerm_user_assigned_identity" "capability" {
  for_each            = local.capabilities
  name                = "${var.name}-${replace(trimprefix(each.value, "rystem_"), "_", "-")}"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_user_assigned_identity" "secrets" {
  for_each            = local.secret_readers
  name                = "${var.name}-${each.key}-secrets"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

# owner: schema owner, for the database jobs; admin: database administrator, only to map principals;
# seed: creates the runtime secrets.
resource "azurerm_user_assigned_identity" "job" {
  for_each            = toset(["owner", "admin", "seed"])
  name                = "${var.name}-${each.key}"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_user_assigned_identity" "keyring" {
  name                = "${var.name}-keyring"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_user_assigned_identity" "content" {
  count               = local.content ? 1 : 0
  name                = "${var.name}-content"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_user_assigned_identity" "dns" {
  count               = length(var.dns_provisioning_zone_ids) > 0 ? 1 : 0
  name                = "${var.name}-dns-apply"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_user_assigned_identity" "acme" {
  name                = "${var.name}-acme"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_federated_identity_credential" "workload" {
  for_each                  = local.federations
  name                      = "${var.name}-${each.value.account}"
  user_assigned_identity_id = local.identities[each.value.identity].id
  audience                  = ["api://AzureADTokenExchange"]
  issuer                    = azurerm_kubernetes_cluster.this.oidc_issuer_url
  subject                   = "system:serviceaccount:${each.value.namespace}:${each.value.account}"
}

resource "azurerm_role_assignment" "secret" {
  for_each                         = local.secret_grants
  scope                            = "${azurerm_key_vault.this.id}/secrets/${each.value.secret}"
  role_definition_name             = "Key Vault Secrets User"
  principal_id                     = local.identities[each.value.reader].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "seed" {
  scope                            = azurerm_key_vault.this.id
  role_definition_name             = "Key Vault Secrets Officer"
  principal_id                     = azurerm_user_assigned_identity.job["seed"].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "keyring_blob" {
  scope                            = azurerm_storage_container.data_protection.id
  role_definition_name             = "Storage Blob Data Contributor"
  principal_id                     = azurerm_user_assigned_identity.keyring.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "keyring_key" {
  scope                            = "${azurerm_key_vault.this.id}/keys/data-protection"
  role_definition_name             = "Key Vault Crypto Service Encryption User"
  principal_id                     = azurerm_user_assigned_identity.keyring.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
  depends_on                       = [azurerm_resource_group_template_deployment.data_protection_key]
}

resource "azurerm_role_assignment" "content" {
  count                            = local.content ? 1 : 0
  scope                            = azurerm_storage_container.content.id
  role_definition_name             = "Storage Blob Data Contributor"
  principal_id                     = azurerm_user_assigned_identity.content[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "dns_zone" {
  for_each                         = var.dns_provisioning_zone_ids
  scope                            = each.value
  role_definition_name             = "DNS Zone Contributor"
  principal_id                     = azurerm_user_assigned_identity.dns[0].principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "acme" {
  scope                            = var.dns_zone_id
  role_definition_name             = "DNS Zone Contributor"
  principal_id                     = azurerm_user_assigned_identity.acme.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}
