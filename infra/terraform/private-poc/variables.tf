variable "resource_group_id" {
  description = "ID of a separate resource group for this example."
  type        = string
}
variable "location" {
  type    = string
  default = "eastus"
}
variable "cosmos_location" {
  type    = string
  default = "eastus2"
}
variable "tags" {
  type    = map(string)
  default = { workload = "underwriting-sop-poc", environment = "phase1-private", data = "synthetic" }
}
variable "vnet_name" {
  type    = string
  default = "vnet-obo-private-eus"
}
variable "vnet_cidr" {
  type    = string
  default = "10.244.0.0/16"
}
variable "subnet_cidrs" {
  type = map(string)
  default = {
    agents             = "10.244.0.0/24"
    private-endpoints  = "10.244.1.0/24"
    application        = "10.244.2.0/24"
    jump               = "10.244.4.0/24"
    AzureBastionSubnet = "10.244.5.0/26"
  }
}
variable "registry_name" {
  description = "Existing Premium registry in the resource group."
  type        = string
}
variable "vault_name" {
  description = "Existing RBAC-enabled Key Vault in the resource group."
  type        = string
}
variable "foundry_account_name" {
  type = string
}
variable "foundry_project_name" {
  type    = string
  default = "underwriting-sop-private"
}
variable "deploy_foundry_project" {
  description = "Enable after the Foundry account has finished provisioning."
  type        = bool
  default     = false
}
variable "deploy_model" {
  description = "Enable separately after the project is provisioned."
  type        = bool
  default     = false
}
variable "model_name" {
  type    = string
  default = "gpt-5.2"
}
variable "model_version" {
  type    = string
  default = "2025-12-11"
}
variable "model_deployment_name" {
  type    = string
  default = "gpt-5-2"
}
variable "model_sku" {
  type    = string
  default = "DataZoneStandard"
}
variable "model_capacity" {
  type    = number
  default = 10
}
variable "environment_name" {
  type    = string
  default = "cae-obo-private-eus"
}
variable "api_identity_name" {
  type    = string
  default = "id-obo-api-private"
}
variable "api_name" {
  type    = string
  default = "ca-obo-api-private"
}
variable "deploy_api" {
  description = "Enable only after the certificate and image are available."
  type        = bool
  default     = false
}
variable "api_image_tag" {
  type    = string
  default = ""
}
variable "tenant_id" {
  type = string
}
variable "api_client_id" {
  type = string
}
variable "browser_client_id" {
  type = string
}
variable "allowed_user_ids" {
  type = list(string)
}
variable "certificate_secret_name" {
  type    = string
  default = "obo-sop-poc-api"
}
variable "cosmos_name" {
  type = string
}
variable "database_name" {
  type    = string
  default = "underwriting-sessions"
}
variable "callback_key_name" {
  type    = string
  default = "obo-callback-state"
}
variable "jump_vm_name" {
  type    = string
  default = "vm-obo-private-jump"
}
variable "jump_vm_size" {
  type    = string
  default = "Standard_D2s_v4"
}
variable "jump_admin_username" {
  type    = string
  default = "azureuser"
}
variable "jump_admin_password" {
  description = "VM bootstrap password. Terraform state will contain this value."
  type        = string
  sensitive   = true
}
variable "operator_principal_id" {
  description = "Entra user object ID receiving the scoped VM and Foundry roles."
  type        = string
}
