targetScope = 'resourceGroup'

@description('Azure region for the private API container app.')
param location string = 'eastus'

param apiAppName string = 'ca-obo-api-private'
param apiIdentityName string = 'id-obo-api-private'
param containerAppsEnvironmentName string = 'cae-obo-private-eus'
param containerRegistryName string = 'acr${uniqueString(resourceGroup().id)}'
param keyVaultName string = 'kv${uniqueString(resourceGroup().id)}'
param foundryAccountName string = 'ai-${uniqueString(resourceGroup().id)}'
param projectName string = 'underwriting-sop-private'
param apiImageTag string = 'phase1-private'
param certificateSecretName string = 'obo-sop-poc-api'
param cosmosAccountName string = 'cosmos${uniqueString(resourceGroup().id)}'
param callbackKeyName string = 'obo-callback-state'
@minValue(1)
@maxValue(5)
param maxReplicas int = 2

param browserClientId string
param apiClientId string
param tenantId string
@minLength(2)
@maxLength(2)
param allowedUserIds array
param siteId string
param libraryDriveId string
param libraryUrl string

var tags = union({
  workload: 'underwriting-sop-poc'
  environment: 'phase1-private'
  data: 'synthetic'
}, resourceGroup().tags ?? {})

var foundryProjectEndpoint = 'https://${foundryAccountName}.services.ai.azure.com/api/projects/${projectName}'
var apiFqdn = '${apiAppName}.${containerAppsEnvironment.properties.defaultDomain}'
var apiImage = '${existingAcr.properties.loginServer}/underwriting-api:${apiImageTag}'

resource containerAppsEnvironment 'Microsoft.App/managedEnvironments@2025-07-01' existing = {
  name: containerAppsEnvironmentName
}

resource existingAcr 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = {
  name: containerRegistryName
}

resource existingKeyVault 'Microsoft.KeyVault/vaults@2023-07-01' existing = {
  name: keyVaultName
}

resource apiIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: apiIdentityName
}

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-05-15' existing = {
  name: cosmosAccountName
}

resource apiContainerApp 'Microsoft.App/containerApps@2024-03-01' = {
  name: apiAppName
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${apiIdentity.id}': {}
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
          identity: apiIdentity.id
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'underwriting-api'
          image: apiImage
          env: [
            {
              name: 'ASPNETCORE_HTTP_PORTS'
              value: '8080'
            }
            {
              name: 'AllowedHosts'
              value: apiFqdn
            }
            {
              name: 'AZURE_CLIENT_ID'
              value: apiIdentity.properties.clientId
            }
            {
              name: 'AzureAd__TenantId'
              value: tenantId
            }
            {
              name: 'AzureAd__ClientId'
              value: apiClientId
            }
            {
              name: 'Poc__BrowserClientId'
              value: browserClientId
            }
            {
              name: 'Poc__SiteId'
              value: siteId
            }
            {
              name: 'Poc__LibraryDriveId'
              value: libraryDriveId
            }
            {
              name: 'Poc__LibraryUrl'
              value: libraryUrl
            }
            {
              name: 'Poc__CertificateVaultUri'
              value: existingKeyVault.properties.vaultUri
            }
            {
              name: 'Poc__CertificateSecretName'
              value: certificateSecretName
            }
            {
              name: 'Poc__AllowedUserIds__0'
              value: allowedUserIds[0]
            }
            {
              name: 'Poc__AllowedUserIds__1'
              value: allowedUserIds[1]
            }
            {
              name: 'Agents__ProjectEndpoint'
              value: foundryProjectEndpoint
            }
            {
              name: 'Agents__PromptAgentName'
              value: 'underwriting-sop-prompt'
            }
            {
              name: 'Agents__HostedAgentName'
              value: 'underwriting-sop-hosted'
            }
            {
              name: 'State__Endpoint'
              value: cosmos.properties.documentEndpoint
            }
            {
              name: 'State__DatabaseName'
              value: 'underwriting-sessions'
            }
            {
              name: 'State__CallbackKeyId'
              value: '${existingKeyVault.properties.vaultUri}keys/${callbackKeyName}'
            }
          ]
          probes: [
            {
              type: 'Readiness'
              httpGet: {
                path: '/readiness'
                port: 8080
                scheme: 'HTTP'
                httpHeaders: [
                  {
                    name: 'Host'
                    value: apiFqdn
                  }
                ]
              }
              periodSeconds: 30
              timeoutSeconds: 10
              failureThreshold: 5
            }
          ]
        }
      ]
      scale: {
        minReplicas: 0
        maxReplicas: maxReplicas
      }
    }
  }
}

output apiFqdn string = apiFqdn
output apiBaseUrl string = 'https://${apiFqdn}'
