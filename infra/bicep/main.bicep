targetScope = 'resourceGroup'

@description('Azure region for the private Phase 1 environment.')
param location string = 'eastus'

@description('Non-overlapping address space approved for the new VNet.')
param vnetAddressPrefix string = '10.244.0.0/16'

param vnetName string = 'vnet-obo-private-eus'
param agentSubnetPrefix string = '10.244.0.0/24'
param privateEndpointSubnetPrefix string = '10.244.1.0/24'
param applicationSubnetPrefix string = '10.244.2.0/24'
param jumpSubnetPrefix string = '10.244.4.0/24'
param bastionSubnetPrefix string = '10.244.5.0/26'

param foundryAccountName string = 'ai-${uniqueString(resourceGroup().id)}'
param createFoundryAccount bool = true
param deployFoundryResources bool = false
param deployModel bool = false
param projectName string = 'underwriting-sop-private'
param modelDeploymentName string = 'gpt-5-2'
param modelName string = 'gpt-5.2'
param modelVersion string = '2025-12-11'
param modelSkuName string = 'DataZoneStandard'
param modelCapacity int = 10

param containerRegistryName string = 'acr${uniqueString(resourceGroup().id)}'
param keyVaultName string = 'kv${uniqueString(resourceGroup().id)}'
param apiImageTag string = 'phase1-private'
param deployApi bool = false
param apiAppName string = 'ca-obo-api-private'
param apiIdentityName string = 'id-obo-api-private'
param containerAppsEnvironmentName string = 'cae-obo-private-eus'
param certificateSecretName string = 'obo-sop-poc-api'

param browserClientId string
param apiClientId string
param tenantId string
@minLength(2)
@maxLength(2)
param allowedUserIds array
param siteId string
param libraryDriveId string
param libraryUrl string

param jumpVmName string = 'vm-obo-private-jump'
param jumpVmSize string = 'Standard_D2s_v4'
param jumpAdminUsername string = 'azureuser'
@secure()
param jumpAdminPassword string = newGuid()
param operatorPrincipalId string

var tags = union({
  workload: 'underwriting-sop-poc'
  environment: 'phase1-private'
  data: 'synthetic'
}, resourceGroup().tags ?? {})

var foundryDnsZoneNames = [
  'privatelink.services.ai.azure.com'
  'privatelink.openai.azure.com'
  'privatelink.cognitiveservices.azure.com'
]

var foundryProjectEndpoint = 'https://${foundryAccountName}.services.ai.azure.com/api/projects/${projectName}'
var apiFqdn = '${apiAppName}.${containerAppsEnvironment.properties.defaultDomain}'
var apiBaseUrl = 'https://${apiFqdn}'
var apiImage = '${existingAcr.properties.loginServer}/underwriting-api:${apiImageTag}'

resource natPublicIp 'Microsoft.Network/publicIPAddresses@2024-05-01' = {
  name: '${vnetName}-egress'
  location: location
  tags: tags
  sku: {
    name: 'Standard'
  }
  properties: {
    publicIPAllocationMethod: 'Static'
  }
}

resource natGateway 'Microsoft.Network/natGateways@2024-05-01' = {
  name: '${vnetName}-nat'
  location: location
  tags: tags
  sku: {
    name: 'Standard'
  }
  properties: {
    idleTimeoutInMinutes: 4
    publicIpAddresses: [
      {
        id: natPublicIp.id
      }
    ]
  }
}

resource bastionPublicIp 'Microsoft.Network/publicIPAddresses@2024-05-01' = {
  name: '${vnetName}-bastion'
  location: location
  tags: tags
  sku: {
    name: 'Standard'
  }
  properties: {
    publicIPAllocationMethod: 'Static'
  }
}

resource jumpNsg 'Microsoft.Network/networkSecurityGroups@2024-05-01' = {
  name: '${vnetName}-jump-nsg'
  location: location
  tags: tags
  properties: {
    securityRules: [
      {
        name: 'BastionRdp'
        properties: {
          priority: 100
          access: 'Allow'
          direction: 'Inbound'
          protocol: 'Tcp'
          sourceAddressPrefix: bastionSubnetPrefix
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '3389'
        }
      }
      {
        name: 'BastionSsh'
        properties: {
          priority: 110
          access: 'Allow'
          direction: 'Inbound'
          protocol: 'Tcp'
          sourceAddressPrefix: bastionSubnetPrefix
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '22'
        }
      }
      {
        name: 'DenyOtherInbound'
        properties: {
          priority: 200
          access: 'Deny'
          direction: 'Inbound'
          protocol: '*'
          sourceAddressPrefix: '*'
          sourcePortRange: '*'
          destinationAddressPrefix: '*'
          destinationPortRange: '*'
        }
      }
    ]
  }
}

resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: vnetName
  location: location
  tags: tags
  properties: {
    addressSpace: {
      addressPrefixes: [
        vnetAddressPrefix
      ]
    }
    subnets: [
      {
        name: 'agents'
        properties: {
          addressPrefix: agentSubnetPrefix
          defaultOutboundAccess: false
          natGateway: {
            id: natGateway.id
          }
          delegations: [
            {
              name: 'foundry-agent'
              properties: {
                serviceName: 'Microsoft.App/environments'
              }
            }
          ]
        }
      }
      {
        name: 'private-endpoints'
        properties: {
          addressPrefix: privateEndpointSubnetPrefix
          defaultOutboundAccess: false
          privateEndpointNetworkPolicies: 'Enabled'
        }
      }
      {
        name: 'application'
        properties: {
          addressPrefix: applicationSubnetPrefix
          defaultOutboundAccess: false
          natGateway: {
            id: natGateway.id
          }
          delegations: [
            {
              name: 'application'
              properties: {
                serviceName: 'Microsoft.App/environments'
              }
            }
          ]
        }
      }
      {
        name: 'jump'
        properties: {
          addressPrefix: jumpSubnetPrefix
          defaultOutboundAccess: false
          natGateway: {
            id: natGateway.id
          }
          networkSecurityGroup: {
            id: jumpNsg.id
          }
        }
      }
      {
        name: 'AzureBastionSubnet'
        properties: {
          addressPrefix: bastionSubnetPrefix
          defaultOutboundAccess: false
        }
      }
    ]
  }
}

resource bastion 'Microsoft.Network/bastionHosts@2024-05-01' = {
  name: 'bas-obo-private-eus'
  location: location
  tags: tags
  sku: {
    name: 'Standard'
  }
  properties: {
    enableTunneling: true
    enableIpConnect: false
    enableShareableLink: false
    ipConfigurations: [
      {
        name: 'bastion'
        properties: {
          subnet: {
            id: resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, 'AzureBastionSubnet')
          }
          publicIPAddress: {
            id: bastionPublicIp.id
          }
        }
      }
    ]
  }
}

resource jumpNic 'Microsoft.Network/networkInterfaces@2024-05-01' = {
  name: 'nic-obo-private-jump'
  location: location
  tags: tags
  properties: {
    ipConfigurations: [
      {
        name: 'private'
        properties: {
          privateIPAllocationMethod: 'Dynamic'
          subnet: {
            id: resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, 'jump')
          }
        }
      }
    ]
  }
}

resource jumpVm 'Microsoft.Compute/virtualMachines@2024-07-01' = {
  name: jumpVmName
  location: location
  tags: tags
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    hardwareProfile: {
      vmSize: jumpVmSize
    }
    securityProfile: {
      securityType: 'TrustedLaunch'
      uefiSettings: {
        secureBootEnabled: true
        vTpmEnabled: true
      }
    }
    storageProfile: {
      imageReference: {
        publisher: 'MicrosoftWindowsServer'
        offer: 'windowsserver2022'
        sku: '2022-datacenter-azure-edition'
        version: 'latest'
      }
      osDisk: {
        createOption: 'FromImage'
        managedDisk: {
          storageAccountType: 'StandardSSD_LRS'
        }
        deleteOption: 'Delete'
      }
    }
    osProfile: {
      computerName: 'obo-jump-win'
      adminUsername: jumpAdminUsername
      adminPassword: jumpAdminPassword
      windowsConfiguration: {
        provisionVMAgent: true
        enableAutomaticUpdates: true
      }
    }
    networkProfile: {
      networkInterfaces: [
        {
          id: jumpNic.id
          properties: {
            primary: true
            deleteOption: 'Delete'
          }
        }
      ]
    }
    diagnosticsProfile: {
      bootDiagnostics: {
        enabled: true
      }
    }
  }
}

resource jumpEntraLogin 'Microsoft.Compute/virtualMachines/extensions@2024-07-01' = {
  parent: jumpVm
  name: 'AADLoginForWindows'
  location: location
  tags: tags
  properties: {
    publisher: 'Microsoft.Azure.ActiveDirectory'
    type: 'AADLoginForWindows'
    typeHandlerVersion: '2.0'
    autoUpgradeMinorVersion: true
  }
}

resource jumpVmLoginRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(jumpVm.id, operatorPrincipalId, 'administrator-login')
  scope: jumpVm
  properties: {
    principalId: operatorPrincipalId
    principalType: 'User'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '1c0163c0-47e6-4577-8991-ea5c82e286e4')
  }
}

@description('Foundry network injection must be configured at account creation.')
#disable-next-line BCP036
resource foundryAccountCreate 'Microsoft.CognitiveServices/accounts@2025-04-01-preview' = if (createFoundryAccount) {
  name: foundryAccountName
  location: location
  tags: tags
  sku: {
    name: 'S0'
  }
  kind: 'AIServices'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    allowProjectManagement: true
    customSubDomainName: foundryAccountName
    networkAcls: {
      defaultAction: 'Deny'
      virtualNetworkRules: []
      ipRules: []
      bypass: 'None'
    }
    publicNetworkAccess: 'Disabled'
    networkInjections: [
      {
        scenario: 'agent'
        subnetArmId: resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, 'agents')
        useMicrosoftManagedNetwork: false
      }
    ]
    disableLocalAuth: true
  }
}

resource foundryAccountExisting 'Microsoft.CognitiveServices/accounts@2025-04-01-preview' existing = {
  name: foundryAccountName
}

resource foundryProjectScope 'Microsoft.CognitiveServices/accounts/projects@2025-04-01-preview' existing = {
  parent: foundryAccountExisting
  name: projectName
}

resource foundryProject 'Microsoft.CognitiveServices/accounts/projects@2025-04-01-preview' = if (deployFoundryResources) {
  parent: foundryAccountExisting
  name: projectName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    description: 'Private Phase 1 project for the Entra and SharePoint SOP proof of concept.'
    displayName: 'Underwriting SOP private'
  }
}

#disable-next-line BCP081
resource modelDeployment 'Microsoft.CognitiveServices/accounts/deployments@2025-04-01-preview' = if (deployModel) {
  parent: foundryAccountExisting
  name: modelDeploymentName
  sku: {
    capacity: modelCapacity
    name: modelSkuName
  }
  properties: {
    raiPolicyName: 'Microsoft.DefaultV2'
    versionUpgradeOption: 'OnceNewDefaultVersionAvailable'
    model: {
      name: modelName
      format: 'OpenAI'
      version: modelVersion
    }
  }
}

resource existingAcr 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = {
  name: containerRegistryName
}

resource existingKeyVault 'Microsoft.KeyVault/vaults@2023-07-01' existing = {
  name: keyVaultName
}

resource apiIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: apiIdentityName
  location: location
  tags: tags
}

resource acrPullRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(existingAcr.id, apiIdentity.id, 'acr-pull')
  scope: existingAcr
  properties: {
    principalId: apiIdentity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
  }
}

resource acrPushRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(existingAcr.id, jumpVm.id, 'acr-push')
  scope: existingAcr
  properties: {
    principalId: jumpVm.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '8311e382-0749-4cb8-b61a-304f252e45ec')
  }
}

resource keyVaultSecretsUserRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(existingKeyVault.id, apiIdentity.id, 'key-vault-secrets-user')
  scope: existingKeyVault
  properties: {
    principalId: apiIdentity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')
  }
}

resource apiFoundryConsumerRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (deployFoundryResources) {
  name: guid(foundryProjectScope.id, apiIdentity.id, 'foundry-agent-consumer')
  scope: foundryProjectScope
  dependsOn: [
    foundryProject
  ]
  properties: {
    principalId: apiIdentity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'eed3b665-ab3a-47b6-8f48-c9382fb1dad6')
  }
}

resource jumpFoundryUserRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (deployFoundryResources) {
  name: guid(foundryProjectScope.id, jumpVm.id, 'foundry-user')
  scope: foundryProjectScope
  dependsOn: [
    foundryProject
  ]
  properties: {
    principalId: jumpVm.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '53ca6127-db72-4b80-b1b0-d745d6d5456d')
  }
}

resource operatorFoundryUserRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (deployFoundryResources) {
  name: guid(foundryProjectScope.id, operatorPrincipalId, 'foundry-user')
  scope: foundryProjectScope
  dependsOn: [
    foundryProject
  ]
  properties: {
    principalId: operatorPrincipalId
    principalType: 'User'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '53ca6127-db72-4b80-b1b0-d745d6d5456d')
  }
}

resource foundryDnsZones 'Microsoft.Network/privateDnsZones@2024-06-01' = [for zoneName in foundryDnsZoneNames: if (deployFoundryResources) {
  name: zoneName
  location: 'global'
  tags: tags
}]

resource foundryDnsLinks 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = [for (zoneName, index) in foundryDnsZoneNames: if (deployFoundryResources) {
  name: '${zoneName}/${vnetName}-link'
  location: 'global'
  tags: tags
  properties: {
    registrationEnabled: false
    virtualNetwork: {
      id: vnet.id
    }
  }
}]

resource foundryPrivateEndpoint 'Microsoft.Network/privateEndpoints@2024-05-01' = if (deployFoundryResources) {
  name: '${foundryAccountName}-private-endpoint'
  location: location
  tags: tags
  properties: {
    subnet: {
      id: resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, 'private-endpoints')
    }
    privateLinkServiceConnections: [
      {
        name: '${foundryAccountName}-private-link'
        properties: {
          privateLinkServiceId: foundryAccountExisting.id
          groupIds: [
            'account'
          ]
        }
      }
    ]
  }
}

resource foundryPrivateDnsZoneGroup 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = if (deployFoundryResources) {
  parent: foundryPrivateEndpoint
  name: 'default'
  properties: {
    privateDnsZoneConfigs: [
      {
        name: 'services-ai'
        properties: {
          privateDnsZoneId: resourceId('Microsoft.Network/privateDnsZones', foundryDnsZoneNames[0])
        }
      }
      {
        name: 'openai'
        properties: {
          privateDnsZoneId: resourceId('Microsoft.Network/privateDnsZones', foundryDnsZoneNames[1])
        }
      }
      {
        name: 'cognitiveservices'
        properties: {
          privateDnsZoneId: resourceId('Microsoft.Network/privateDnsZones', foundryDnsZoneNames[2])
        }
      }
    ]
  }
}

resource acrPrivateDnsZone 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: 'privatelink.azurecr.io'
  location: 'global'
  tags: tags
}

resource acrDnsLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: acrPrivateDnsZone
  name: '${vnetName}-link'
  location: 'global'
  tags: tags
  properties: {
    registrationEnabled: false
    virtualNetwork: {
      id: vnet.id
    }
  }
}

resource acrPrivateEndpoint 'Microsoft.Network/privateEndpoints@2024-05-01' = {
  name: '${containerRegistryName}-private-endpoint'
  location: location
  tags: tags
  properties: {
    subnet: {
      id: resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, 'private-endpoints')
    }
    privateLinkServiceConnections: [
      {
        name: '${containerRegistryName}-private-link'
        properties: {
          privateLinkServiceId: existingAcr.id
          groupIds: [
            'registry'
          ]
        }
      }
    ]
  }
}

resource acrPrivateDnsZoneGroup 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = {
  parent: acrPrivateEndpoint
  name: 'default'
  properties: {
    privateDnsZoneConfigs: [
      {
        name: 'registry'
        properties: {
          privateDnsZoneId: acrPrivateDnsZone.id
        }
      }
    ]
  }
}

resource keyVaultPrivateDnsZone 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: 'privatelink.vaultcore.azure.net'
  location: 'global'
  tags: tags
}

resource keyVaultDnsLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: keyVaultPrivateDnsZone
  name: '${vnetName}-link'
  location: 'global'
  tags: tags
  properties: {
    registrationEnabled: false
    virtualNetwork: {
      id: vnet.id
    }
  }
}

resource keyVaultPrivateEndpoint 'Microsoft.Network/privateEndpoints@2024-05-01' = {
  name: '${keyVaultName}-private-endpoint'
  location: location
  tags: tags
  properties: {
    subnet: {
      id: resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, 'private-endpoints')
    }
    privateLinkServiceConnections: [
      {
        name: '${keyVaultName}-private-link'
        properties: {
          privateLinkServiceId: existingKeyVault.id
          groupIds: [
            'vault'
          ]
        }
      }
    ]
  }
}

resource keyVaultPrivateDnsZoneGroup 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = {
  parent: keyVaultPrivateEndpoint
  name: 'default'
  properties: {
    privateDnsZoneConfigs: [
      {
        name: 'vaultcore'
        properties: {
          privateDnsZoneId: keyVaultPrivateDnsZone.id
        }
      }
    ]
  }
}

resource containerAppsEnvironment 'Microsoft.App/managedEnvironments@2025-07-01' = {
  name: containerAppsEnvironmentName
  location: location
  tags: tags
  properties: {
    publicNetworkAccess: 'Disabled'
    vnetConfiguration: {
      infrastructureSubnetId: resourceId('Microsoft.Network/virtualNetworks/subnets', vnet.name, 'application')
      internal: true
    }
    workloadProfiles: [
      {
        name: 'Consumption'
        workloadProfileType: 'Consumption'
      }
    ]
    zoneRedundant: false
    peerTrafficConfiguration: {
      encryption: {
        enabled: true
      }
    }
  }
}

resource apiContainerApp 'Microsoft.App/containerApps@2024-03-01' = if (deployApi) {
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
          ]
        }
      ]
      scale: {
        minReplicas: 0
        maxReplicas: 1
      }
    }
  }
  dependsOn: [
    acrPullRole
    keyVaultSecretsUserRole
    acrPrivateDnsZoneGroup
    keyVaultPrivateDnsZoneGroup
  ]
}

output foundryAccountId string = foundryAccountExisting.id
output foundryAccountName string = foundryAccountName
output foundryProjectId string = deployFoundryResources ? foundryProjectScope.id : ''
output foundryProjectName string = projectName
output foundryProjectEndpoint string = foundryProjectEndpoint
output apiIdentityId string = apiIdentity.id
output apiIdentityPrincipalId string = apiIdentity.properties.principalId
output containerAppsEnvironmentId string = containerAppsEnvironment.id
output containerAppsEnvironmentDefaultDomain string = containerAppsEnvironment.properties.defaultDomain
output apiFqdn string = deployApi ? apiFqdn : ''
output apiBaseUrl string = deployApi ? apiBaseUrl : ''
output jumpVmId string = jumpVm.id
output jumpVmPrincipalId string = jumpVm.identity.principalId
output bastionName string = bastion.name
output natPublicIpAddress string = natPublicIp.properties.ipAddress
output containerRegistryLoginServer string = existingAcr.properties.loginServer
