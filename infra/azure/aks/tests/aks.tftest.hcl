mock_provider "azurerm" {
  source          = "./tests/mocks"
  override_during = plan
}

variables {
  subscription_id    = "11111111-1111-4111-8111-111111111111"
  location           = "westeurope"
  name               = "acme-mail"
  operator_ip_ranges = ["203.0.113.10/32"]
  dns_zone_id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/dns-rg/providers/Microsoft.Network/dnsZones/example.com"
  hostnames = {
    portal = "portal.example.com"
    api    = "api.example.com"
  }
}

run "economy_without_mail" {
  command = plan

  assert {
    condition     = azurerm_kubernetes_cluster.this.oidc_issuer_enabled && azurerm_kubernetes_cluster.this.workload_identity_enabled && azurerm_kubernetes_cluster.this.local_account_disabled
    error_message = "Workload identity, and no cluster admin certificate."
  }

  assert {
    condition     = azurerm_kubernetes_cluster.this.azure_active_directory_role_based_access_control[0].azure_rbac_enabled
    error_message = "Entra ID and Azure RBAC decide who may use the cluster."
  }

  assert {
    condition     = contains(azurerm_kubernetes_cluster.this.api_server_access_profile[0].authorized_ip_ranges, "203.0.113.10/32") && contains(azurerm_kubernetes_cluster.this.api_server_access_profile[0].authorized_ip_ranges, "203.0.113.80/32") && length(azurerm_kubernetes_cluster.this.api_server_access_profile[0].authorized_ip_ranges) == 2
    error_message = "The API server answers the operator and the nodes of the cluster only."
  }

  assert {
    condition     = azurerm_kubernetes_cluster.this.network_profile[0].network_policy == "cilium" && azurerm_kubernetes_cluster.this.network_profile[0].network_data_plane == "cilium" && azurerm_kubernetes_cluster.this.network_profile[0].outbound_type == "userAssignedNATGateway"
    error_message = "Network policies are enforced and pods leave through the NAT gateway."
  }

  assert {
    condition     = length(azurerm_kubernetes_cluster.this.workload_autoscaler_profile) == 0 && azurerm_kubernetes_cluster.this.kubernetes_version == "1.36" && azurerm_kubernetes_cluster.this.sku_tier == "Free"
    error_message = "The installer brings its own KEDA: the add-on's version adds up figures of other services."
  }

  assert {
    condition     = azurerm_kubernetes_cluster.this.default_node_pool[0].auto_scaling_enabled && azurerm_kubernetes_cluster.this.default_node_pool[0].min_count == 1 && azurerm_kubernetes_cluster.this.default_node_pool[0].max_count == 2 && azurerm_kubernetes_cluster.this.default_node_pool[0].vm_size == "Standard_D4as_v5" && azurerm_kubernetes_cluster.this.default_node_pool[0].max_pods == 60
    error_message = "Economy: one node that may grow to two, with the memory AKS reserves kept small."
  }

  assert {
    condition     = length(azurerm_kubernetes_cluster_node_pool.user) == 0 && !azurerm_kubernetes_cluster.this.default_node_pool[0].only_critical_addons_enabled
    error_message = "Without a user pool the applications run on the system pool."
  }

  assert {
    condition     = azurerm_nat_gateway.egress.sku_name == "Standard" && length(azurerm_public_ip.inbound) == 2 && azurerm_public_ip.egress.sku == "Standard" && azurerm_public_ip.egress.reverse_fqdn == null
    error_message = "One fixed address out, one per public service in."
  }

  assert {
    condition     = alltrue([for ip in azurerm_public_ip.inbound : ip.resource_group_name == azurerm_resource_group.addresses.name]) && azurerm_role_assignment.cluster_addresses.scope == azurerm_resource_group.addresses.id
    error_message = "The cluster may manage only the resource group of the public addresses."
  }

  assert {
    condition     = azurerm_role_assignment.pull.principal_id == azurerm_user_assigned_identity.nodes.principal_id && azurerm_role_assignment.pull.role_definition_name == "AcrPull" && azurerm_role_assignment.cluster_nodes_identity.scope == azurerm_user_assigned_identity.nodes.id
    error_message = "Nodes pull images with their own identity."
  }

  assert {
    condition     = !azurerm_postgresql_flexible_server.this.public_network_access_enabled && !azurerm_postgresql_flexible_server.this.authentication[0].password_auth_enabled && azurerm_postgresql_flexible_server.this.sku_name == "B_Standard_B2s" && length(azurerm_postgresql_flexible_server.this.high_availability) == 0 && length(azurerm_postgresql_flexible_server_configuration.connections) == 0
    error_message = "A private database with Entra tokens only, keeping its default connection limit."
  }

  assert {
    condition     = !azurerm_key_vault.this.public_network_access_enabled && !azurerm_storage_account.this.public_network_access_enabled && !azurerm_storage_account.this.shared_access_key_enabled && length(azurerm_private_endpoint.data) == 2
    error_message = "Vault and storage are reached over private endpoints only."
  }

  assert {
    condition     = length(azurerm_user_assigned_identity.capability) == 25
    error_message = "One identity per database capability, so the grant files apply unchanged."
  }

  assert {
    condition     = azurerm_federated_identity_credential.workload["api/capability:PostgresApiKeyIngress"].subject == "system:serviceaccount:rystem:api" && azurerm_federated_identity_credential.workload["api/capability:PostgresApiKeyIngress"].issuer == azurerm_kubernetes_cluster.this.oidc_issuer_url && tolist(azurerm_federated_identity_credential.workload["api/capability:PostgresApiKeyIngress"].audience)[0] == "api://AzureADTokenExchange"
    error_message = "A service account may act as an identity only by federation with the cluster's issuer."
  }

  assert {
    condition     = contains(keys(azurerm_federated_identity_credential.workload), "cert-manager/acme") && azurerm_federated_identity_credential.workload["cert-manager/acme"].subject == "system:serviceaccount:cert-manager:cert-manager"
    error_message = "cert-manager writes challenge records with its own identity."
  }

  assert {
    condition     = !contains(keys(azurerm_federated_identity_credential.workload), "mx/content") && !contains(keys(azurerm_user_assigned_identity.secrets), "mail")
    error_message = "Nothing of mail exists without mail."
  }

  assert {
    condition     = length(azurerm_user_assigned_identity.content) == 0 && !contains(keys(azurerm_federated_identity_credential.workload), "api/capability:PostgresEmailUpload") && !contains(keys(azurerm_federated_identity_credential.workload), "retention/capability:PostgresContentRetention") && !output.deployment.attachments
    error_message = "Nothing of attachments exists unless asked."
  }

  assert {
    condition     = length(azurerm_role_assignment.secret) == 0
    error_message = "Secret grants need the secrets, which the seed job creates first."
  }

  assert {
    condition     = azurerm_dns_a_record.public["portal.example.com"].name == "portal" && length(azurerm_dns_a_record.public) == 2
    error_message = "Records of the public names inside the zone."
  }

  assert {
    condition     = azurerm_role_assignment.acme.scope == var.dns_zone_id && azurerm_role_assignment.acme.role_definition_name == "DNS Zone Contributor"
    error_message = "Only the zone of the certificate challenges."
  }

  assert {
    condition     = output.cluster.fqdn == "acme-mail-1a2b3c4d.hcp.westeurope.azmk8s.io" && output.cluster.name == "acme-mail-aks" && output.helm_values.database.host == "server.postgres.database.azure.com" && output.helm_values.azure.dataProtectionKeyVersion == "cccccccccccccccccccccccccccccccc"
    error_message = "The installer gets what the chart needs."
  }
}

run "secrets_after_seeding" {
  command = plan
  variables {
    existing_secrets = ["backend-ca", "backend-pfx", "backend-pfx-password", "dkim-wrapping-key", "relay-credential-key", "initial-admin-password"]
  }

  assert {
    condition     = azurerm_role_assignment.secret["api/backend-pfx"].scope == "${azurerm_key_vault.this.id}/secrets/backend-pfx" && azurerm_role_assignment.secret["api/backend-pfx"].role_definition_name == "Key Vault Secrets User"
    error_message = "Each reader may read its own secrets only."
  }

  assert {
    condition     = contains(keys(azurerm_role_assignment.secret), "owner/initial-admin-password") && !contains(keys(azurerm_role_assignment.secret), "api/dkim-wrapping-key") && !contains(keys(azurerm_role_assignment.secret), "portal/content-encryption-key") && !contains(keys(azurerm_role_assignment.secret), "portal/dns-credential-key")
    error_message = "No reader gets another reader's secret."
  }
}

run "high_availability_with_mail_and_direct_delivery" {
  command = plan
  variables {
    mail                       = true
    direct_delivery            = true
    existing_secrets           = ["backend-ca", "backend-pfx", "backend-pfx-password", "content-encryption-key", "dkim-wrapping-key", "relay-credential-key", "initial-admin-password"]
    reverse_dns                = true
    sku_tier                   = "Standard"
    zones                      = ["1", "2", "3"]
    system_pool                = { vm_size = "Standard_D4as_v5", min_count = 2, max_count = 5 }
    user_pool                  = { vm_size = "Standard_D4as_v5", min_count = 0, max_count = 3 }
    postgres_sku               = "GP_Standard_D2ds_v5"
    postgres_high_availability = true
    postgres_max_connections   = 1000
    hostnames = {
      portal     = "portal.example.com"
      api        = "api.example.com"
      user       = "user.example.com"
      mx         = "mx.example.com"
      imap       = "imap.example.com"
      submission = "smtp.other.test"
      egress     = "out.example.com"
    }
  }

  assert {
    condition     = azurerm_postgresql_flexible_server.this.high_availability[0].mode == "ZoneRedundant" && azurerm_postgresql_flexible_server_configuration.connections[0].value == "1000"
    error_message = "A standby in another zone and the chosen connection limit."
  }

  assert {
    condition     = azurerm_kubernetes_cluster.this.sku_tier == "Standard" && length(azurerm_kubernetes_cluster.this.default_node_pool[0].zones) == 3 && azurerm_kubernetes_cluster.this.default_node_pool[0].only_critical_addons_enabled && azurerm_kubernetes_cluster_node_pool.user[0].mode == "User" && length(azurerm_kubernetes_cluster_node_pool.user[0].zones) == 3
    error_message = "Zones, the SLA tier and a user pool for the applications."
  }

  assert {
    condition     = length(azurerm_public_ip.inbound) == 4 && azurerm_public_ip.egress.reverse_fqdn == "out.example.com."
    error_message = "One address for the mail ports and the reverse name of the sending address."
  }

  assert {
    condition     = azurerm_dns_a_record.public["out.example.com"].records == toset(["203.0.113.80"]) && !contains(keys(azurerm_dns_a_record.public), "smtp.other.test") && contains(keys(azurerm_dns_a_record.public), "mx.example.com")
    error_message = "Records only for names inside the zone."
  }

  assert {
    condition     = contains(keys(azurerm_federated_identity_credential.workload), "delivery/capability:PostgresDelivery") && contains(keys(azurerm_federated_identity_credential.workload), "mx/content") && contains(keys(azurerm_role_assignment.secret), "delivery/dkim-wrapping-key") && !contains(keys(azurerm_role_assignment.secret), "mail/dkim-wrapping-key") && contains(keys(azurerm_role_assignment.secret), "user/content-encryption-key")
    error_message = "Mail workloads and their secrets."
  }

  assert {
    condition     = output.helm_values.azure.identities.secrets.mail != "" && output.helm_values.azure.loadBalancer.publicIpNames.mail == azurerm_public_ip.inbound["mail"].name && output.addresses.egress == "203.0.113.80"
    error_message = "The chart and the DNS instructions get every value."
  }
}

run "selling_through_the_licensing_hub" {
  command = plan
  variables {
    marketplace      = true
    existing_secrets = ["backend-pfx", "marketplace-hub-api-key", "marketplace-webhook-key", "marketplace-signing-secret", "marketplace-entra-client-secret"]
  }

  assert {
    condition     = contains(keys(azurerm_federated_identity_credential.workload), "api/capability:PostgresMarketplace") && contains(keys(azurerm_federated_identity_credential.workload), "dispatch/capability:PostgresMarketplace") && !contains(keys(azurerm_federated_identity_credential.workload), "portal/capability:PostgresMarketplace")
    error_message = "Only the webhook and the workers may use the marketplace role."
  }

  assert {
    condition     = contains(keys(azurerm_role_assignment.secret), "api/marketplace-webhook-key") && contains(keys(azurerm_role_assignment.secret), "api/marketplace-signing-secret") && contains(keys(azurerm_role_assignment.secret), "dispatch/marketplace-hub-api-key") && contains(keys(azurerm_role_assignment.secret), "portal/marketplace-entra-client-secret")
    error_message = "Each role reads the keys of its own part."
  }

  assert {
    condition     = !contains(keys(azurerm_role_assignment.secret), "api/marketplace-hub-api-key") && !contains(keys(azurerm_role_assignment.secret), "dispatch/marketplace-signing-secret") && !contains(keys(azurerm_role_assignment.secret), "portal/marketplace-webhook-key") && output.deployment.marketplace
    error_message = "No role reads another part's key."
  }
}

run "keys_of_the_marketplace_are_not_granted_without_it" {
  command = plan
  variables {
    existing_secrets = ["marketplace-hub-api-key", "marketplace-webhook-key"]
  }

  assert {
    condition     = length(azurerm_role_assignment.secret) == 0 && !contains(keys(azurerm_federated_identity_credential.workload), "api/capability:PostgresMarketplace") && !output.deployment.marketplace
    error_message = "Switched off, nothing of the marketplace is usable."
  }
}

run "webhooks_to_customers_applications" {
  command = plan
  variables {
    webhooks         = true
    existing_secrets = ["webhook-secret-key"]
  }

  assert {
    condition     = contains(keys(azurerm_federated_identity_credential.workload), "webhooks/capability:PostgresWebhookDispatch") && contains(keys(azurerm_federated_identity_credential.workload), "webhooks/capability:PostgresTenant") && !contains(keys(azurerm_federated_identity_credential.workload), "portal/capability:PostgresWebhookDispatch") && !contains(keys(azurerm_federated_identity_credential.workload), "dispatch/capability:PostgresWebhookDispatch")
    error_message = "Only the sender may use the dispatch role."
  }

  assert {
    condition     = length(azurerm_role_assignment.secret) == 2 && contains(keys(azurerm_role_assignment.secret), "portal/webhook-secret-key") && contains(keys(azurerm_role_assignment.secret), "webhooks/webhook-secret-key") && output.deployment.webhooks
    error_message = "The portal encrypts signing secrets and the sender reads them; nobody else does."
  }
}

run "webhooks_off_grant_nothing" {
  command = plan
  variables {
    existing_secrets = ["webhook-secret-key"]
  }

  assert {
    condition     = length(azurerm_role_assignment.secret) == 0 && !contains(keys(azurerm_federated_identity_credential.workload), "webhooks/capability:PostgresWebhookDispatch") && !output.deployment.webhooks
    error_message = "Switched off, nothing of webhooks is usable."
  }
}

run "attachments_without_mail" {
  command = plan
  variables {
    attachments      = true
    existing_secrets = ["content-encryption-key"]
  }

  assert {
    condition     = contains(keys(azurerm_federated_identity_credential.workload), "api/capability:PostgresEmailUpload") && contains(keys(azurerm_federated_identity_credential.workload), "api/content") && contains(keys(azurerm_federated_identity_credential.workload), "dispatch/content") && contains(keys(azurerm_federated_identity_credential.workload), "retention/content") && contains(keys(azurerm_federated_identity_credential.workload), "retention/capability:PostgresContentRetention") && length(azurerm_role_assignment.content) == 1
    error_message = "The API takes files, the dispatcher reads them and cleanup removes them."
  }

  assert {
    condition     = length(azurerm_role_assignment.secret) == 2 && contains(keys(azurerm_role_assignment.secret), "api/content-encryption-key") && contains(keys(azurerm_role_assignment.secret), "dispatch/content-encryption-key")
    error_message = "Cleanup deletes content without reading it, and nothing else reads the key."
  }

  assert {
    condition     = !contains(keys(azurerm_federated_identity_credential.workload), "mx/content") && !contains(keys(azurerm_federated_identity_credential.workload), "portal/content") && output.helm_values.azure.identities.content != "" && output.deployment.attachments
    error_message = "Attachments bring no mail workload, and the installer learns that they are on."
  }
}

run "highly_available_database_needs_a_general_purpose_server" {
  command = plan
  variables {
    postgres_high_availability = true
    zones                      = ["1", "2"]
  }
  expect_failures = [var.postgres_high_availability]
}

run "operator_ranges_are_public" {
  command = plan
  variables {
    operator_ip_ranges = ["10.0.0.0/8"]
  }
  expect_failures = [var.operator_ip_ranges]
}

run "direct_delivery_needs_its_names" {
  command = plan
  variables {
    mail            = true
    direct_delivery = true
  }
  expect_failures = [var.hostnames]
}
