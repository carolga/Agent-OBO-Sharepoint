variable "resource_group_id" {
  description = "Resource ID of the resource group containing the existing private environment and registry."
  type        = string

  validation {
    condition     = can(regex("(?i)^/subscriptions/[^/]+/resourcegroups/[^/]+$", var.resource_group_id))
    error_message = "resource_group_id must be an Azure resource group ID."
  }
}

variable "location" {
  description = "Azure region for the UI and its managed identity."
  type        = string
  default     = "eastus"
}

variable "container_apps_environment_name" {
  description = "Existing internal Container Apps environment name."
  type        = string
}

variable "container_registry_name" {
  description = "Existing private container registry name."
  type        = string
}

variable "api_app_name" {
  description = "Existing API Container App name."
  type        = string
  default     = "ca-obo-api-private"
}

variable "web_app_name" {
  description = "Name for the UI Container App."
  type        = string
  default     = "ca-obo-web-private"
}

variable "web_identity_name" {
  description = "Name for the UI's user-assigned managed identity."
  type        = string
  default     = "id-obo-web-private"
}

variable "web_image_tag" {
  description = "Tag of an existing underwriting-web image in the private registry."
  type        = string
}

variable "tags" {
  description = "Tags for the Terraform-managed resources. Set explicitly for the target environment."
  type        = map(string)
  default = {
    workload    = "underwriting-sop-poc"
    environment = "phase1-private"
    data        = "synthetic"
  }
}
