# Plan-time values for user-assigned identities. Container App and App Service identity
# sets need distinct, well-formed ids per instance to be countable during `plan`.
# Apply-mode runs are not an option: the resource group has prevent_destroy.

override_resource {
  target = azurerm_user_assigned_identity.workload["pull"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/workload-pull"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000001"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.workload["runtime"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/workload-runtime"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000002"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["Postgres"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-Postgres"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000003"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresTenant"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresTenant"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000004"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresApiKeyIngress"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresApiKeyIngress"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000005"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresApiKeyAuthentication"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresApiKeyAuthentication"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000006"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresApiKeySendAuthorization"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresApiKeySendAuthorization"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000007"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresEmailOutbox"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresEmailOutbox"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000008"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresOutboxStatus"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresOutboxStatus"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000009"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresDnsWorker"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresDnsWorker"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000010"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresOutboxRetention"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresOutboxRetention"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000011"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresOutboxWorker"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresOutboxWorker"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000012"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresDkimSigning"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresDkimSigning"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000013"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresFeedbackCorrelation"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresFeedbackCorrelation"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000014"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.database["PostgresRecipientBounce"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/database-PostgresRecipientBounce"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000015"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.app_service_pull[0]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/app-service-pull"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000016"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.app_service_keyring[0]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/app-service-keyring"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000017"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.artifact[0]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/artifact"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000018"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.backend_tls[0]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/backend-tls"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000019"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.data_protection[0]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/data-protection"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000020"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.email_api_tls[0]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/email-api-tls"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000021"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.email_edge_tls[0]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/email-edge-tls"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000022"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.metrics_tls[0]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/metrics-tls"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000023"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.portal_tls[0]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/portal-tls"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000024"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.secret_reader[0]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/secret-reader"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000025"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.metrics_publisher["api"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/metrics-publisher-api"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000026"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.metrics_publisher["dispatch"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/metrics-publisher-dispatch"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000027"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.metrics_publisher["dns-refresh"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/metrics-publisher-dns-refresh"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000028"
  }
}

override_resource {
  target = azurerm_user_assigned_identity.metrics_publisher["retention"]
  values = {
    id        = "/subscriptions/11111111-1111-4111-8111-111111111111/resourceGroups/rystem-lab-rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/metrics-publisher-retention"
    client_id    = "aaaaaaaa-0000-4000-8000-000000000029"
  }
}
