resource "azapi_resource" "foundry" {
  type      = "Microsoft.CognitiveServices/accounts@2025-04-01-preview"
  name      = var.foundry_account_name
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  identity { type = "SystemAssigned" }
  schema_validation_enabled = false
  body = {
    kind = "AIServices"
    sku  = { name = "S0" }
    properties = {
      allowProjectManagement = true
      customSubDomainName   = var.foundry_account_name
      publicNetworkAccess   = "Disabled"
      disableLocalAuth      = true
      networkAcls           = { defaultAction = "Deny", virtualNetworkRules = [], ipRules = [], bypass = "None" }
      networkInjections     = [{ scenario = "agent", subnetArmId = local.subnet_ids.agents, useMicrosoftManagedNetwork = false }]
    }
  }
}
resource "azapi_resource" "project" {
  count     = var.deploy_foundry_project ? 1 : 0
  type      = "Microsoft.CognitiveServices/accounts/projects@2025-04-01-preview"
  name      = var.foundry_project_name
  parent_id = azapi_resource.foundry.id
  location  = var.location
  identity { type = "SystemAssigned" }
  schema_validation_enabled = false
  body = { properties = { description = "Private underwriting SOP project", displayName = "Underwriting SOP private" } }
}
resource "azapi_resource" "model" {
  count     = var.deploy_model ? 1 : 0
  type      = "Microsoft.CognitiveServices/accounts/deployments@2025-04-01-preview"
  name      = var.model_deployment_name
  parent_id = azapi_resource.foundry.id
  schema_validation_enabled = false
  body = {
    sku = { name = var.model_sku, capacity = var.model_capacity }
    properties = {
      raiPolicyName        = "Microsoft.DefaultV2"
      versionUpgradeOption = "OnceNewDefaultVersionAvailable"
      model = { name = var.model_name, format = "OpenAI", version = var.model_version }
    }
  }
  depends_on = [azapi_resource.project]
  lifecycle {
    precondition {
      condition     = var.deploy_foundry_project
      error_message = "Enable the Foundry project before deploying the model."
    }
  }
}

locals {
  dns_zones = toset([
    "privatelink.services.ai.azure.com", "privatelink.openai.azure.com",
    "privatelink.cognitiveservices.azure.com", "privatelink.azurecr.io",
    "privatelink.vaultcore.azure.net", "privatelink.documents.azure.com"
  ])
  private_endpoints = merge({
    registry = { target = data.azapi_resource.registry.id, group = "registry", zones = { registry = "privatelink.azurecr.io" } }
    vault    = { target = data.azapi_resource.vault.id, group = "vault", zones = { vaultcore = "privatelink.vaultcore.azure.net" } }
    cosmos   = { target = azapi_resource.cosmos.id, group = "Sql", zones = { cosmos = "privatelink.documents.azure.com" } }
  }, var.deploy_foundry_project ? {
    foundry = {
      target = azapi_resource.foundry.id, group = "account"
      zones = {
        services-ai = "privatelink.services.ai.azure.com"
        openai = "privatelink.openai.azure.com"
        cognitiveservices = "privatelink.cognitiveservices.azure.com"
      }
    }
  } : {})
}
resource "azapi_resource" "private_dns" {
  for_each  = local.dns_zones
  type      = "Microsoft.Network/privateDnsZones@2024-06-01"
  name      = each.key
  parent_id = var.resource_group_id
  location  = "global"
  tags      = var.tags
}
resource "azapi_resource" "dns_link" {
  for_each  = local.dns_zones
  type      = "Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01"
  name      = "${var.vnet_name}-link"
  parent_id = azapi_resource.private_dns[each.key].id
  location  = "global"
  tags      = var.tags
  body = { properties = { registrationEnabled = false, virtualNetwork = { id = azapi_resource.vnet.id } } }
}
resource "azapi_resource" "private_endpoint" {
  for_each  = local.private_endpoints
  type      = "Microsoft.Network/privateEndpoints@2024-05-01"
  name      = "pe-${each.key}-${var.vnet_name}"
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  body = {
    properties = {
      subnet = { id = local.subnet_ids["private-endpoints"] }
      privateLinkServiceConnections = [{
        name = each.key
        properties = { privateLinkServiceId = each.value.target, groupIds = [each.value.group] }
      }]
    }
  }
}
resource "azapi_resource" "private_endpoint_dns" {
  for_each  = local.private_endpoints
  type      = "Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01"
  name      = "default"
  parent_id = azapi_resource.private_endpoint[each.key].id
  body = {
    properties = {
      privateDnsZoneConfigs = [
        for name, zone in each.value.zones : { name = name, properties = { privateDnsZoneId = azapi_resource.private_dns[zone].id } }
      ]
    }
  }
}
resource "azapi_resource" "app_dns" {
  type      = "Microsoft.Network/privateDnsZones@2024-06-01"
  name      = azapi_resource.environment.output.properties.defaultDomain
  parent_id = var.resource_group_id
  location  = "global"
  tags      = var.tags
}
resource "azapi_resource" "app_dns_link" {
  type      = "Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01"
  name      = "${var.vnet_name}-link"
  parent_id = azapi_resource.app_dns.id
  location  = "global"
  body      = { properties = { registrationEnabled = false, virtualNetwork = { id = azapi_resource.vnet.id } } }
}
resource "azapi_resource" "app_dns_wildcard" {
  type      = "Microsoft.Network/privateDnsZones/A@2024-06-01"
  name      = "*"
  parent_id = azapi_resource.app_dns.id
  body = { properties = { ttl = 300, aRecords = [{ ipv4Address = azapi_resource.environment.output.properties.staticIp }] } }
}

locals {
  roles = merge({
    api_acr = { scope = data.azapi_resource.registry.id, principal = azapi_resource.api_identity.output.properties.principalId, type = "ServicePrincipal", role = "7f951dda-4ed3-4680-a7ca-43fe172d538d" }
    jump_acr = { scope = data.azapi_resource.registry.id, principal = azapi_resource.jump_vm.output.identity.principalId, type = "ServicePrincipal", role = "8311e382-0749-4cb8-b61a-304f252e45ec" }
    api_vault = { scope = data.azapi_resource.vault.id, principal = azapi_resource.api_identity.output.properties.principalId, type = "ServicePrincipal", role = "4633458b-17de-408a-b874-0445c86b69e6" }
    callback_key = { scope = azapi_resource.callback_key.id, principal = azapi_resource.api_identity.output.properties.principalId, type = "ServicePrincipal", role = "e147488a-f6f5-4113-8e2d-b22465e65bf6" }
    jump_login = { scope = azapi_resource.jump_vm.id, principal = var.operator_principal_id, type = "User", role = "1c0163c0-47e6-4577-8991-ea5c82e286e4" }
  }, var.deploy_foundry_project ? {
    api_foundry = { scope = azapi_resource.project[0].id, principal = azapi_resource.api_identity.output.properties.principalId, type = "ServicePrincipal", role = "eed3b665-ab3a-47b6-8f48-c9382fb1dad6" }
    jump_foundry = { scope = azapi_resource.project[0].id, principal = azapi_resource.jump_vm.output.identity.principalId, type = "ServicePrincipal", role = "53ca6127-db72-4b80-b1b0-d745d6d5456d" }
    operator_foundry = { scope = azapi_resource.project[0].id, principal = var.operator_principal_id, type = "User", role = "53ca6127-db72-4b80-b1b0-d745d6d5456d" }
  } : {})
}
resource "azapi_resource" "role" {
  for_each  = local.roles
  type      = "Microsoft.Authorization/roleAssignments@2022-04-01"
  name      = uuidv5("url", "${each.value.scope}/${each.value.principal}/${each.key}")
  parent_id = each.value.scope
  body = {
    properties = {
      principalId = each.value.principal, principalType = each.value.type
      roleDefinitionId = "${local.subscription_id}/providers/Microsoft.Authorization/roleDefinitions/${each.value.role}"
    }
  }
}
