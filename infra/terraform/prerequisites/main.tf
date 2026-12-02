terraform {
  required_version = ">= 1.5.0"
  required_providers {
    azapi = {
      source  = "Azure/azapi"
      version = "~> 2.0"
    }
  }
}
provider "azapi" {}

variable "resource_group_id" {
  description = "ID of a separate resource group for this example."
  type        = string
}
variable "location" {
  type    = string
  default = "eastus"
}
variable "tenant_id" {
  type = string
}
variable "registry_name" {
  description = "Globally unique registry name."
  type        = string
}
variable "vault_name" {
  description = "Globally unique vault name."
  type        = string
}
variable "tags" {
  type    = map(string)
  default = { workload = "underwriting-sop-poc", environment = "phase1-private", data = "synthetic" }
}
resource "azapi_resource" "registry" {
  type      = "Microsoft.ContainerRegistry/registries@2023-07-01"
  name      = var.registry_name
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  body = {
    sku = { name = "Premium" }
    properties = { adminUserEnabled = false, publicNetworkAccess = "Disabled" }
  }
}
resource "azapi_resource" "vault" {
  type      = "Microsoft.KeyVault/vaults@2023-07-01"
  name      = var.vault_name
  parent_id = var.resource_group_id
  location  = var.location
  tags      = var.tags
  body = {
    properties = {
      tenantId = var.tenant_id
      sku = { family = "A", name = "standard" }
      enableRbacAuthorization = true
      enableSoftDelete = true
      publicNetworkAccess = "Disabled"
    }
  }
}
output "registry_name" {
  value = azapi_resource.registry.name
}
output "vault_name" {
  value = azapi_resource.vault.name
}
