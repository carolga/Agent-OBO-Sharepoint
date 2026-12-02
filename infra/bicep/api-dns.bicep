targetScope = 'resourceGroup'

@description('Default domain of the existing internal Container Apps environment.')
param environmentDefaultDomain string

@description('Private inbound IP of the existing Container Apps environment.')
param environmentStaticIp string

param vnetName string = 'vnet-obo-private-eus'

resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' existing = {
  name: vnetName
}

resource apiDnsZone 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: environmentDefaultDomain
  location: 'global'
}

resource apiDnsLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: apiDnsZone
  name: '${vnetName}-link'
  location: 'global'
  properties: {
    registrationEnabled: false
    virtualNetwork: {
      id: vnet.id
    }
  }
}

resource apiDnsWildcard 'Microsoft.Network/privateDnsZones/A@2024-06-01' = {
  parent: apiDnsZone
  name: '*'
  properties: {
    ttl: 300
    aRecords: [
      {
        ipv4Address: environmentStaticIp
      }
    ]
  }
}
