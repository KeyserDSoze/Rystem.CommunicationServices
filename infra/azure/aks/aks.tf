resource "azurerm_user_assigned_identity" "cluster" {
  name                = "${var.name}-cluster"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_role_assignment" "cluster_subnet" {
  scope                            = azurerm_subnet.nodes.id
  role_definition_name             = "Network Contributor"
  principal_id                     = azurerm_user_assigned_identity.cluster.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_role_assignment" "cluster_addresses" {
  scope                            = azurerm_resource_group.addresses.id
  role_definition_name             = "Network Contributor"
  principal_id                     = azurerm_user_assigned_identity.cluster.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

# The identity the nodes pull images with, granted before any node exists.
resource "azurerm_user_assigned_identity" "nodes" {
  name                = "${var.name}-nodes"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  tags                = local.tags
}

resource "azurerm_role_assignment" "cluster_nodes_identity" {
  scope                            = azurerm_user_assigned_identity.nodes.id
  role_definition_name             = "Managed Identity Operator"
  principal_id                     = azurerm_user_assigned_identity.cluster.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

resource "azurerm_kubernetes_cluster" "this" {
  name                = "${var.name}-aks"
  location            = azurerm_resource_group.this.location
  resource_group_name = azurerm_resource_group.this.name
  node_resource_group = "${var.name}-aks-nodes-rg"
  dns_prefix          = var.name
  kubernetes_version  = var.kubernetes_version
  sku_tier            = var.sku_tier

  oidc_issuer_enabled               = true
  workload_identity_enabled         = true
  local_account_disabled            = true
  role_based_access_control_enabled = true
  run_command_enabled               = false
  image_cleaner_enabled             = true
  image_cleaner_interval_hours      = 168
  automatic_upgrade_channel         = "patch"
  node_os_upgrade_channel           = "NodeImage"

  azure_active_directory_role_based_access_control {
    azure_rbac_enabled = true
    tenant_id          = data.azurerm_client_config.current.tenant_id
  }

  api_server_access_profile {
    # Nodes reach the API server through the NAT gateway.
    authorized_ip_ranges = concat(var.operator_ip_ranges, ["${azurerm_public_ip.egress.ip_address}/32"])
  }

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.cluster.id]
  }

  kubelet_identity {
    client_id                 = azurerm_user_assigned_identity.nodes.client_id
    object_id                 = azurerm_user_assigned_identity.nodes.principal_id
    user_assigned_identity_id = azurerm_user_assigned_identity.nodes.id
  }

  default_node_pool {
    name                 = "system"
    vm_size              = var.system_pool.vm_size
    vnet_subnet_id       = azurerm_subnet.nodes.id
    auto_scaling_enabled = true
    min_count            = var.system_pool.min_count
    max_count            = var.system_pool.max_count
    os_disk_size_gb      = var.system_pool.os_disk_size_gb
    # AKS reserves 20 MB per possible pod; the default of 250 would keep a quarter of the memory.
    max_pods                     = 60
    zones                        = var.zones
    only_critical_addons_enabled = var.user_pool != null
    temporary_name_for_rotation  = "rotation"

    upgrade_settings {
      max_surge = "1"
    }
  }

  network_profile {
    network_plugin      = "azure"
    network_plugin_mode = "overlay"
    network_data_plane  = "cilium"
    network_policy      = "cilium"
    load_balancer_sku   = "standard"
    outbound_type       = "userAssignedNATGateway"
    pod_cidr            = local.pod_cidr
    service_cidr        = local.service_ips
    dns_service_ip      = cidrhost(local.service_ips, 10)
  }

  auto_scaler_profile {
    scale_down_unneeded        = "10m"
    scale_down_delay_after_add = "10m"
  }

  dynamic "oms_agent" {
    for_each = var.log_daily_quota_gb == null ? [] : [1]
    content {
      log_analytics_workspace_id      = azurerm_log_analytics_workspace.this[0].id
      msi_auth_for_monitoring_enabled = true
    }
  }

  tags = local.tags

  lifecycle {
    # The autoscaler owns the current count.
    ignore_changes = [default_node_pool[0].node_count]
  }

  depends_on = [
    azurerm_subnet_nat_gateway_association.nodes,
    azurerm_nat_gateway_public_ip_association.egress,
    azurerm_role_assignment.cluster_subnet,
    azurerm_role_assignment.cluster_addresses,
    azurerm_role_assignment.cluster_nodes_identity,
    azurerm_role_assignment.pull,
  ]
}

resource "azurerm_kubernetes_cluster_node_pool" "user" {
  count                       = var.user_pool == null ? 0 : 1
  name                        = "apps"
  mode                        = "User"
  kubernetes_cluster_id       = azurerm_kubernetes_cluster.this.id
  vm_size                     = var.user_pool.vm_size
  vnet_subnet_id              = azurerm_subnet.nodes.id
  auto_scaling_enabled        = true
  min_count                   = var.user_pool.min_count
  max_count                   = var.user_pool.max_count
  os_disk_size_gb             = var.user_pool.os_disk_size_gb
  max_pods                    = 60
  zones                       = var.zones
  temporary_name_for_rotation = "appsrot"
  tags                        = local.tags

  upgrade_settings {
    max_surge = "1"
  }

  lifecycle {
    ignore_changes = [node_count]
  }
}

resource "azurerm_role_assignment" "pull" {
  scope                            = azurerm_container_registry.this.id
  role_definition_name             = "AcrPull"
  principal_id                     = azurerm_user_assigned_identity.nodes.principal_id
  principal_type                   = "ServicePrincipal"
  skip_service_principal_aad_check = true
}

# The installer manages the cluster with the signed-in account.
resource "azurerm_role_assignment" "operator" {
  scope                = azurerm_kubernetes_cluster.this.id
  role_definition_name = "Azure Kubernetes Service RBAC Cluster Admin"
  principal_id         = data.azurerm_client_config.current.object_id
}
