resource "azapi_resource" "callback_key" {
  type      = "Microsoft.KeyVault/vaults/keys@2023-07-01"
  name      = var.callback_key_name
  parent_id = data.azapi_resource.vault.id
  body = {
    properties = {
      kty = "RSA", keySize = 3072, keyOps = ["wrapKey", "unwrapKey"]
      attributes = { enabled = true }
    }
  }
}
resource "azapi_resource" "cosmos" {
  type      = "Microsoft.DocumentDB/databaseAccounts@2024-05-15"
  name      = var.cosmos_name
  parent_id = var.resource_group_id
  location  = var.cosmos_location
  tags      = var.tags
  response_export_values = ["properties.documentEndpoint"]
  body = {
    kind = "GlobalDocumentDB"
    properties = {
      databaseAccountOfferType = "Standard"
      capabilities = [{ name = "EnableServerless" }]
      locations = [{ locationName = var.cosmos_location, failoverPriority = 0, isZoneRedundant = false }]
      consistencyPolicy = { defaultConsistencyLevel = "Strong" }
      publicNetworkAccess = "Disabled"
      disableLocalAuth = true
      minimalTlsVersion = "Tls12"
      networkAclBypass = "None"
    }
  }
}
resource "azapi_resource" "database" {
  type      = "Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-05-15"
  name      = var.database_name
  parent_id = azapi_resource.cosmos.id
  body      = { properties = { resource = { id = var.database_name } } }
}
resource "azapi_resource" "container" {
  for_each  = { sessions = 86400, callbacks = 120 }
  type      = "Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-05-15"
  name      = each.key
  parent_id = azapi_resource.database.id
  body = {
    properties = {
      resource = {
        id = each.key
        partitionKey = { paths = ["/partitionKey"], kind = "Hash", version = 1 }
        defaultTtl = each.value
        indexingPolicy = {
          indexingMode = "consistent", automatic = true
          includedPaths = each.key == "sessions" ? [{ path = "/expiresAt/?" }, { path = "/updatedAt/?" }] : []
          excludedPaths = [{ path = "/*" }]
        }
      }
    }
  }
}
resource "azapi_resource" "cosmos_data_role" {
  type      = "Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-05-15"
  name      = uuidv5("url", "${azapi_resource.cosmos.id}/${azapi_resource.api_identity.id}/${var.database_name}/session-data")
  parent_id = azapi_resource.cosmos.id
  body = {
    properties = {
      principalId = azapi_resource.api_identity.output.properties.principalId
      roleDefinitionId = "${azapi_resource.cosmos.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002"
      scope = "${azapi_resource.cosmos.id}/dbs/${var.database_name}"
    }
  }
}

locals {
  api_fqdn = "${var.api_name}.${azapi_resource.environment.output.properties.defaultDomain}"
  api_env = concat([
    { name = "ASPNETCORE_HTTP_PORTS", value = "8080" },
    { name = "AllowedHosts", value = local.api_fqdn },
    { name = "AZURE_CLIENT_ID", value = azapi_resource.api_identity.output.properties.clientId },
    { name = "AzureAd__TenantId", value = var.tenant_id },
    { name = "AzureAd__ClientId", value = var.api_client_id },
    { name = "Poc__BrowserClientId", value = var.browser_client_id },
    { name = "Poc__CertificateVaultUri", value = data.azapi_resource.vault.output.properties.vaultUri },
    { name = "Poc__CertificateSecretName", value = var.certificate_secret_name },
    { name = "Agents__ProjectEndpoint", value = "https://${var.foundry_account_name}.services.ai.azure.com/api/projects/${var.foundry_project_name}" },
    { name = "Agents__PromptAgentName", value = "underwriting-sop-prompt" },
    { name = "Agents__HostedAgentName", value = "underwriting-sop-hosted" },
    { name = "State__Endpoint", value = azapi_resource.cosmos.output.properties.documentEndpoint },
    { name = "State__DatabaseName", value = var.database_name },
    { name = "State__CallbackKeyId", value = "${data.azapi_resource.vault.output.properties.vaultUri}keys/${var.callback_key_name}" }
  ], [for index, id in var.allowed_user_ids : { name = "Poc__AllowedUserIds__${index}", value = id }])
}
resource "azapi_resource" "api" {
  count     = var.deploy_api ? 1 : 0
  type      = "Microsoft.App/containerApps@2024-03-01"
  name      = var.api_name
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  identity {
    type         = "UserAssigned"
    identity_ids = [azapi_resource.api_identity.id]
  }
  lifecycle {
    precondition {
      condition     = var.api_image_tag != "" && var.deploy_foundry_project
      error_message = "The API requires a deployed Foundry project and an explicit image tag."
    }
  }
  body = {
    properties = {
      managedEnvironmentId = azapi_resource.environment.id
      configuration = {
        activeRevisionsMode = "Single"
        ingress = { external = true, targetPort = 8080, transport = "http", allowInsecure = false }
        registries = [{ server = data.azapi_resource.registry.output.properties.loginServer, identity = azapi_resource.api_identity.id }]
      }
      template = {
        containers = [{
          name  = "underwriting-api"
          image = "${data.azapi_resource.registry.output.properties.loginServer}/underwriting-api:${var.api_image_tag}"
          env   = local.api_env
          probes = [{
            type = "Readiness"
            httpGet = { path = "/readiness", port = 8080, scheme = "HTTP", httpHeaders = [{ name = "Host", value = local.api_fqdn }] }
            periodSeconds = 30, timeoutSeconds = 10, failureThreshold = 5
          }]
        }]
        scale = { minReplicas = 0, maxReplicas = 2 }
      }
    }
  }
  depends_on = [
    azapi_resource.role, azapi_resource.cosmos_data_role, azapi_resource.container,
    azapi_resource.private_endpoint_dns, azapi_resource.dns_link,
    azapi_resource.app_dns_link, azapi_resource.app_dns_wildcard
  ]
}
output "foundry_project_endpoint" {
  value = "https://${var.foundry_account_name}.services.ai.azure.com/api/projects/${var.foundry_project_name}"
}
output "api_base_url" {
  value = "https://${local.api_fqdn}"
}
output "environment_name" {
  value = azapi_resource.environment.name
}
output "cosmos_endpoint" {
  value = azapi_resource.cosmos.output.properties.documentEndpoint
}
