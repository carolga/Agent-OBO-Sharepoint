data "azapi_resource" "environment" {
  type      = "Microsoft.App/managedEnvironments@2025-07-01"
  name      = var.container_apps_environment_name
  parent_id = var.resource_group_id

  response_export_values = [
    "properties.defaultDomain",
    "properties.publicNetworkAccess",
    "properties.vnetConfiguration.internal"
  ]
}

data "azapi_resource" "registry" {
  type      = "Microsoft.ContainerRegistry/registries@2023-07-01"
  name      = var.container_registry_name
  parent_id = var.resource_group_id

  response_export_values = ["properties.loginServer"]
}

resource "azapi_resource" "web_identity" {
  type      = "Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31"
  name      = var.web_identity_name
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags

  response_export_values = ["properties.principalId"]
}

resource "azapi_resource" "web_acr_pull" {
  type      = "Microsoft.Authorization/roleAssignments@2022-04-01"
  name      = uuidv5("url", "${data.azapi_resource.registry.id}/${azapi_resource.web_identity.id}/acr-pull")
  parent_id = data.azapi_resource.registry.id

  body = {
    properties = {
      principalId      = azapi_resource.web_identity.output.properties.principalId
      principalType    = "ServicePrincipal"
      roleDefinitionId = "${regex("(?i)^(/subscriptions/[^/]+)/resourcegroups/[^/]+$", var.resource_group_id)[0]}/providers/Microsoft.Authorization/roleDefinitions/7f951dda-4ed3-4680-a7ca-43fe172d538d"
    }
  }
}

locals {
  api_fqdn     = "${var.api_app_name}.${data.azapi_resource.environment.output.properties.defaultDomain}"
  web_fqdn     = "${var.web_app_name}.${data.azapi_resource.environment.output.properties.defaultDomain}"
  registry_url = data.azapi_resource.registry.output.properties.loginServer
}

resource "azapi_resource" "web" {
  type      = "Microsoft.App/containerApps@2024-03-01"
  name      = var.web_app_name
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags

  identity {
    type         = "UserAssigned"
    identity_ids = [azapi_resource.web_identity.id]
  }

  lifecycle {
    precondition {
      condition = (
        data.azapi_resource.environment.output.properties.publicNetworkAccess == "Disabled" &&
        data.azapi_resource.environment.output.properties.vnetConfiguration.internal == true
      )
      error_message = "The Container Apps environment must be internal with public network access disabled."
    }
  }

  body = {
    properties = {
      managedEnvironmentId = data.azapi_resource.environment.id
      configuration = {
        activeRevisionsMode = "Single"
        ingress = {
          external      = true
          targetPort    = 8080
          transport     = "http"
          allowInsecure = false
        }
        registries = [{
          server   = local.registry_url
          identity = azapi_resource.web_identity.id
        }]
      }
      template = {
        containers = [{
          name  = "underwriting-web"
          image = "${local.registry_url}/underwriting-web:${var.web_image_tag}"
          env = [
            { name = "API_FQDN", value = local.api_fqdn },
            { name = "NGINX_ENVSUBST_FILTER", value = "API_FQDN" }
          ]
          probes = [{
            type = "Readiness"
            httpGet = {
              path   = "/health"
              port   = 8080
              scheme = "HTTP"
            }
            periodSeconds    = 30
            timeoutSeconds   = 5
            failureThreshold = 3
          }]
        }]
        scale = {
          minReplicas = 0
          maxReplicas = 2
        }
      }
    }
  }

  depends_on = [azapi_resource.web_acr_pull]
}

output "web_base_url" {
  description = "Private UI URL; accessible only from the connected network."
  value       = "https://${local.web_fqdn}"
}

output "spa_redirect_uri" {
  description = "SPA redirect URI to register for the web application."
  value       = "https://${local.web_fqdn}/auth/callback"
}
