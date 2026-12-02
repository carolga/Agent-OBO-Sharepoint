# Terraform alternative

These are **unvalidated examples**, not the deployment for the existing POC.
Bicep remains authoritative for the live environment. Do not apply these
configurations to resources managed by Bicep; use a separate resource group,
unique resource names and separate Terraform state. A migration of existing
resources would require a separately reviewed import and ownership handover.

The examples use the Azure AzAPI provider and the ARM resource versions used
by the private Bicep templates. They are separate Terraform resources, not
Terraform wrappers around Bicep deployments.

| Root | Infrastructure |
|---|---|
| `prerequisites/` | Premium private ACR and private RBAC Key Vault. |
| `private-poc/` | VNet, subnets, NAT, Bastion, jump VM, private endpoints and DNS, private Foundry and model, Container Apps environment, managed identity and roles, Cosmos session state, callback key, and API. |
| `private-web/` | Private UI app, managed identity and registry pull role. |

These examples do not cover every optional infrastructure component, such as
monitoring, connections, search and storage. Entra registrations and consent,
certificate creation and registration, SharePoint data, VM tunnel setup,
container image publishing, and Foundry agent deployment are separate steps.
Provider-created resources such as private endpoint NICs and VM OS disks are
created through their parent resources.

If a resource is present in Terraform state but absent from the configuration,
a future plan may propose destroying it. Review state ownership and proposed
changes before applying; removing local definitions does not delete Azure
resources.

## Preparation and ownership

- Create a separate resource group and select a subscription, regions, model
  quota, nonoverlapping CIDRs, and globally unique account names. Terraform
  requires permission to create resources and scoped role assignments.
- Configure authenticated Azure access and a protected remote state backend
  with locking for shared work. State can contain sensitive data, including the
  jump VM bootstrap password; marking a variable sensitive does **not** remove
  it from state. Do not commit state, credentials or private keys.
- Each directory is a separate Terraform root and needs its own state and
  provider initialization. Pass common names and IDs consistently between them.
- `tags` is configurable. The POC's `SecurityControl=Ignore` and
  `CostControl=Ignore` tags are not defaults for other environments; specify
  them only where approved.

## Staged example

1. In `prerequisites/`, supply the separate resource-group ID, tenant ID, and
   unique registry and vault names. Public access to the registry and vault is
   disabled; access requires the private endpoints created in the next stage.
2. In `private-poc/`, use the same resource group, registry and vault names.
   Provide unique Foundry and Cosmos names, tenant and application client IDs,
   allowed user object IDs, operator principal ID, and a VM admin password.
   Initially leave `deploy_foundry_project`, `deploy_model`, and `deploy_api`
   false. Wait for the Foundry account to finish provisioning, then enable the
   project; enable the model in a subsequent stage. Model availability and
   quota are region dependent.
3. Configure the Entra applications, delegated consent, public certificate,
   Key Vault certificate secret and private connectivity. Build and push the
   API image to the private registry, then enable `deploy_api` with an explicit
   `api_image_tag`. API scaling assumes the Cosmos-enabled image.
4. Build and push the UI image. In `private-web/`, pass the resource group,
   internal environment, registry and image tag. Register its output
   `spa_redirect_uri` with the browser application.
5. Deploy the prompt and hosted agents separately and configure their
   dependencies. The jump-host VM extension enables Entra login, but SSH tunnel
   accounts and local workstation configuration are not provisioned here.

Before any deployment, review the target, costs, state backend, permissions and
the proposed changes. The Container Apps environment is internal and disables
public network access; app-level `external` ingress is only relative to that
private environment. NAT Gateway provides outbound connectivity, not an
egress allowlist. No successful Terraform deployment or runtime behavior is
claimed for these examples.
