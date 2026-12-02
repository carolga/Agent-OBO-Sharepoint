targetScope = 'resourceGroup'

@description('Azure region for the private web container app.')
param location string = 'eastus'

@description('Name of the private UI Container App.')
param webAppName string = 'ca-obo-web-private'
param webIdentityName string = 'id-obo-web-private'
param apiAppName string = 'ca-obo-api-private'
param containerAppsEnvironmentName string = 'cae-obo-private-eus'
param containerRegistryName string = 'acr${uniqueString(resourceGroup().id)}'
param webImageTag string

var tags = union({
  workload: 'underwriting-sop-poc'
  environment: 'phase1-private'
  data: 'synthetic'
}, resourceGroup().tags ?? {})

var apiFqdn = '${apiAppName}.${containerAppsEnvironment.properties.defaultDomain}'
var webImage = '${existingAcr.properties.loginServer}/underwriting-web:${webImageTag}'

resource containerAppsEnvironment 'Microsoft.App/managedEnvironments@2025-07-01' existing = {
  name: containerAppsEnvironmentName
}

resource existingAcr 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = {
  name: containerRegistryName
}

resource webIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: webIdentityName
  location: location
  tags: tags
}

resource acrPullRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(existingAcr.id, webIdentity.id, 'acr-pull')
  scope: existingAcr
  properties: {
    principalId: webIdentity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
  }
}

resource webContainerApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: webAppName
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${webIdentity.id}': {}
    }
  }
  properties: {
    managedEnvironmentId: containerAppsEnvironment.id
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'http'
        allowInsecure: false
      }
      registries: [
        {
          server: existingAcr.properties.loginServer
          identity: webIdentity.id
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'underwriting-web'
          image: webImage
          env: [
            {
              name: 'API_FQDN'
              value: apiFqdn
            }
            {
              name: 'NGINX_ENVSUBST_FILTER'
              value: 'API_FQDN'
            }
          ]
          probes: [
            {
              type: 'Readiness'
              httpGet: {
                path: '/health'
                port: 8080
                scheme: 'HTTP'
              }
              periodSeconds: 30
              timeoutSeconds: 5
              failureThreshold: 3
            }
          ]
        }
      ]
      scale: {
        minReplicas: 0
        maxReplicas: 2
      }
    }
  }
  dependsOn: [
    acrPullRole
  ]
}

output webFqdn string = '${webAppName}.${containerAppsEnvironment.properties.defaultDomain}'
output webBaseUrl string = 'https://${webAppName}.${containerAppsEnvironment.properties.defaultDomain}'
output spaRedirectUri string = 'https://${webAppName}.${containerAppsEnvironment.properties.defaultDomain}/auth/callback'
