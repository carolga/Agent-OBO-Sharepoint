locals {
  subscription_id = regex("(?i)^(/subscriptions/[^/]+)/resourcegroups/[^/]+$", var.resource_group_id)[0]
  subnet_ids      = { for name in keys(var.subnet_cidrs) : name => "${azapi_resource.vnet.id}/subnets/${name}" }
}

data "azapi_resource" "registry" {
  type                   = "Microsoft.ContainerRegistry/registries@2023-07-01"
  name                   = var.registry_name
  parent_id              = var.resource_group_id
  response_export_values = ["properties.loginServer"]
}
data "azapi_resource" "vault" {
  type                   = "Microsoft.KeyVault/vaults@2023-07-01"
  name                   = var.vault_name
  parent_id              = var.resource_group_id
  response_export_values = ["properties.vaultUri"]
}

resource "azapi_resource" "public_ip" {
  for_each  = toset(["egress", "bastion"])
  type      = "Microsoft.Network/publicIPAddresses@2024-05-01"
  name      = "${var.vnet_name}-${each.key}"
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  body      = { sku = { name = "Standard" }, properties = { publicIPAllocationMethod = "Static" } }
}
resource "azapi_resource" "nat" {
  type      = "Microsoft.Network/natGateways@2024-05-01"
  name      = "${var.vnet_name}-nat"
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  body = {
    sku = { name = "Standard" }
    properties = {
      idleTimeoutInMinutes = 4
      publicIpAddresses    = [{ id = azapi_resource.public_ip["egress"].id }]
    }
  }
}
resource "azapi_resource" "jump_nsg" {
  type      = "Microsoft.Network/networkSecurityGroups@2024-05-01"
  name      = "${var.vnet_name}-jump-nsg"
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  body = {
    properties = {
      securityRules = [
        for rule in [
          { name = "BastionRdp", priority = 100, source = var.subnet_cidrs.AzureBastionSubnet, port = "3389", access = "Allow", protocol = "Tcp" },
          { name = "BastionSsh", priority = 110, source = var.subnet_cidrs.AzureBastionSubnet, port = "22", access = "Allow", protocol = "Tcp" },
          { name = "DenyOtherInbound", priority = 200, source = "*", port = "*", access = "Deny", protocol = "*" }
        ] : {
          name = rule.name
          properties = {
            priority = rule.priority, access = rule.access, direction = "Inbound", protocol = rule.protocol
            sourceAddressPrefix = rule.source, sourcePortRange = "*", destinationAddressPrefix = "*", destinationPortRange = rule.port
          }
        }
      ]
    }
  }
}
resource "azapi_resource" "vnet" {
  type      = "Microsoft.Network/virtualNetworks@2024-05-01"
  name      = var.vnet_name
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  body = {
    properties = {
      addressSpace = { addressPrefixes = [var.vnet_cidr] }
      subnets = [
        for name, cidr in var.subnet_cidrs : {
          name = name
          properties = merge(
            { addressPrefix = cidr, defaultOutboundAccess = false },
            contains(["agents", "application", "jump"], name) ? { natGateway = { id = azapi_resource.nat.id } } : {},
            contains(["agents", "application"], name) ? { delegations = [{ name = name == "agents" ? "foundry-agent" : "application", properties = { serviceName = "Microsoft.App/environments" } }] } : {},
            name == "jump" ? { networkSecurityGroup = { id = azapi_resource.jump_nsg.id } } : {},
            name == "private-endpoints" ? { privateEndpointNetworkPolicies = "Enabled" } : {}
          )
        }
      ]
    }
  }
}
resource "azapi_resource" "bastion" {
  type      = "Microsoft.Network/bastionHosts@2024-05-01"
  name      = "bas-obo-private-eus"
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  body = {
    sku = { name = "Standard" }
    properties = {
      enableTunneling = true, enableIpConnect = false, enableShareableLink = false
      ipConfigurations = [{ name = "bastion", properties = { subnet = { id = local.subnet_ids.AzureBastionSubnet }, publicIPAddress = { id = azapi_resource.public_ip["bastion"].id } } }]
    }
  }
}
resource "azapi_resource" "jump_nic" {
  type      = "Microsoft.Network/networkInterfaces@2024-05-01"
  name      = "nic-obo-private-jump"
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  body      = { properties = { ipConfigurations = [{ name = "private", properties = { privateIPAllocationMethod = "Dynamic", subnet = { id = local.subnet_ids.jump } } }] } }
}
resource "azapi_resource" "jump_vm" {
  type      = "Microsoft.Compute/virtualMachines@2024-07-01"
  name      = var.jump_vm_name
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  identity { type = "SystemAssigned" }
  response_export_values = ["identity.principalId"]
  body = {
    properties = {
      hardwareProfile = { vmSize = var.jump_vm_size }
      securityProfile = { securityType = "TrustedLaunch", uefiSettings = { secureBootEnabled = true, vTpmEnabled = true } }
      storageProfile = {
        imageReference = { publisher = "MicrosoftWindowsServer", offer = "windowsserver2022", sku = "2022-datacenter-azure-edition", version = "latest" }
        osDisk = { createOption = "FromImage", managedDisk = { storageAccountType = "StandardSSD_LRS" }, deleteOption = "Delete" }
      }
      osProfile = {
        computerName = "obo-jump-win", adminUsername = var.jump_admin_username, adminPassword = var.jump_admin_password
        windowsConfiguration = { provisionVMAgent = true, enableAutomaticUpdates = true }
      }
      networkProfile = { networkInterfaces = [{ id = azapi_resource.jump_nic.id, properties = { primary = true, deleteOption = "Delete" } }] }
      diagnosticsProfile = { bootDiagnostics = { enabled = true } }
    }
  }
}
resource "azapi_resource" "jump_login_extension" {
  type      = "Microsoft.Compute/virtualMachines/extensions@2024-07-01"
  name      = "AADLoginForWindows"
  parent_id = azapi_resource.jump_vm.id
  location  = var.location
  tags      = var.tags
  body      = { properties = { publisher = "Microsoft.Azure.ActiveDirectory", type = "AADLoginForWindows", typeHandlerVersion = "2.0", autoUpgradeMinorVersion = true } }
}
resource "azapi_resource" "environment" {
  type      = "Microsoft.App/managedEnvironments@2025-07-01"
  name      = var.environment_name
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  response_export_values = ["properties.defaultDomain", "properties.staticIp"]
  body = {
    properties = {
      publicNetworkAccess = "Disabled"
      vnetConfiguration = { infrastructureSubnetId = local.subnet_ids.application, internal = true }
      workloadProfiles = [{ name = "Consumption", workloadProfileType = "Consumption" }]
      zoneRedundant = false
      peerTrafficConfiguration = { encryption = { enabled = true } }
    }
  }
}
resource "azapi_resource" "api_identity" {
  type      = "Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31"
  name      = var.api_identity_name
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  response_export_values = ["properties.principalId", "properties.clientId"]
}
