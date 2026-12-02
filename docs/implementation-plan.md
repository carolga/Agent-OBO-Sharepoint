# Implementation and Deployment Plan

This page owns the application build sequence and the order for deploying a
private environment. The [architecture](architecture.md) describes the system,
the [identity architecture](obo-identity-authorization-architecture.md)
explains identity decisions and dependencies, and the [Entra setup guide](entra-registration-and-consent-guide.md)
contains the registration and consent procedures. Use the
[Bicep guide](../infra/bicep/README.md) for stage parameters and commands.

## Goal and boundaries

Build a read-only .NET 10 application that compares one ordinary Microsoft
Foundry Prompt Agent with one Hosted Agent. Both agents help underwriters find
and explain approved home-loan SOPs in SharePoint. Use synthetic documents for
development; do not process borrower records, make lending decisions, or
modify loan applications.

## Implementation work

1. **Implement the shared function.** Expose only bounded query arguments.
   The Prompt Agent returns a `function_call` for the API to execute; the
   Hosted Agent calls the trusted executor with its workload token and opaque
   handle. Both paths use the same schema and result shape.
2. **Implement delegated retrieval.** Exchange the validated user assertion
   through OBO. Search for candidates, enforce the fixed site/drive, perform
   a delegated file-content read, and return only bounded authorized excerpts
   and SharePoint citations. Never forward a Graph bearer token to a download
   URL or expose credentials to either agent.
3. **Add owned session state.** Bind every session to `(tid, oid, agent)`.
   Apply ownership checks, a turn lease, request and call limits, replay
   protection, fixed callback expiry, and current-user source reauthorization.
   Treat Cosmos TTL as cleanup rather than an authorization check.
4. **Integrate the browser.** Sign in with authorization code and PKCE, send
   an API-audience token, offer both agent routes, and display authorized
   citations, session controls and inference estimates without exposing
   credentials or raw tool inputs.
5. **Validate the behavior.** Use two authorized test users and synthetic
   fixtures with different SharePoint access. Check permitted and denied
   results, token audience and scope validation, claims challenges, source
   reauthorization, cross-user/session isolation, callback replay handling,
   and fail-closed behavior. Unit tests alone do not prove live tenant OBO.

## Deployment order

Use this order for a new or rebuilt private environment. Review each
infrastructure `what-if` and obtain the appropriate Azure and Entra approvals
before changing resources, role assignments or consent. The
[Entra setup guide](entra-registration-and-consent-guide.md) owns the
registration/consent procedures; the [Bicep guide](../infra/bicep/README.md#staged-deployment)
owns template parameters and deployment commands. Neither a root `.env` nor
the other guides automatically configure Azure resources.

1. **Choose the target and permissions.** Select the tenant, subscription,
   resource group, regions, non-overlapping network ranges, unique resource
   names, Foundry model/SKU/quota and two test users. Review costs and authorize
   resource creation, scoped role assignments, registration changes and
   consent separately.
2. **Establish the Entra contract.** Create or reuse the single-tenant API and
   browser registrations. The API exposes delegated `access_as_user`, declares
   Graph delegated `Files.Read.All`, and defines the `ToolExecutor.Invoke`
   application role. The browser requests only the API scope and uses PKCE.
   Register the private UI callback when its FQDN is known; the optional jump
   VM test UI also needs a localhost callback. The API scope must exist before
   the browser can request it.
3. **Configure user access.** Verify the two per-user browser-to-API and
   API-to-Graph grants, the allowed-user list, and each user's separate
   SharePoint permissions. Record the approved site/drive/library values in
   protected environment configuration. Consent does not grant SharePoint
   content access; do not broaden existing grants as a shortcut.
4. **Create prerequisites and network.** Create the resource group, Premium
   private-link-capable ACR and RBAC-enabled Key Vault. Deploy the network,
   identities, internal Container Apps environment and VNet-injected Foundry
   account using `main.bicep`; wait for account provisioning to succeed.
5. **Create the Foundry project and model.** Deploy the project, private
   endpoint and scoped roles after the account is ready. Deploy the model
   separately to avoid concurrent account writes. Verify private DNS,
   endpoint access and disabled public access from a VNet-connected host.
6. **Create the Azure OBO certificate.** Once Key Vault is reachable through
   its private endpoint, create a separate certificate there, upload only
   its public certificate to the API app, and grant the API workload scoped
   secret-read access.
7. **Create state and application DNS.** Deploy `state.bicep` for private
   Cosmos containers, the dedicated callback-encryption key and scoped roles.
   Use `api-dns.bicep` with the internal Container Apps environment's
   observed domain and private IP.
8. **Deploy the API and UI.** Build and push Linux/AMD64 images to private
   ACR. Deploy `api.bicep` with the image tag, certificate reference, Entra IDs,
   approved users and SharePoint settings, starting with one replica; verify
   readiness and shared state before scale-out. Deploy `web.bicep`, then add
   its exact private HTTPS `/auth/callback` SPA redirect after the UI FQDN is
   known.
9. **Publish the agents.** From a VNet-connected machine, use
   `dotnet run --project src\Underwriting.PromptAgent.Publisher\Underwriting.PromptAgent.Publisher.csproj`
   for the Prompt Agent and the root `azure.yaml` azd service for the Hosted
   Agent. Both use the shared instructions and function schema in
   `src\Underwriting.Contracts\AgentAssets`. Configure the azd environment
   with the Foundry endpoint, model, private API URL and API client ID;
   agent publishing is separate from Bicep.
10. **Authorize the Hosted Agent.** After publishing creates its workload
    identity, assign that identity the API's `ToolExecutor.Invoke` role and
    required Foundry access. Do not grant the Hosted Agent Graph application
    permissions, Cosmos access or Key Vault unwrap access.
11. **Validate the deployed flow.** Check private DNS, image readiness, both
    agents, certificate access, consent, Conditional Access and the approved
    library boundary with both users. Exercise direct file-read denial,
    session ownership/revocation and callback replay; a healthy endpoint
    alone does not demonstrate delegated OBO.

If rebuilding, reassess identity IDs, endpoints and callback URIs. Deleting
Azure resources does not delete Entra registrations or grants, and redeploying
templates does not restore deleted images, credentials or Cosmos data.

## Publish and inspect the Prompt Agent

From a machine with .NET 10 and connectivity to the private Foundry project,
set the project endpoint and model deployment, then publish a new Prompt Agent
version:

```powershell
$env:AZURE_AI_PROJECT_ENDPOINT = '<Foundry project endpoint>'
$env:AZURE_AI_MODEL_DEPLOYMENT_NAME = '<existing model deployment name>'
dotnet run --project src\Underwriting.PromptAgent.Publisher\Underwriting.PromptAgent.Publisher.csproj
```

To compare an existing immutable version with the current local model,
instructions and function schema, use its version number:

```powershell
$version = '4' # Replace with the version to inspect.
dotnet run --project src\Underwriting.PromptAgent.Publisher\Underwriting.PromptAgent.Publisher.csproj -- --compare $version
```

Comparison is read-only and reports differing field names without printing
prompt text or publishing a version. Publishing creates a new Prompt Agent
version; it does not deploy infrastructure or change the Hosted Agent. The
Hosted Agent is published separately through the root `azure.yaml` azd service.

## Configuration values

Provide these per environment; the placeholders are not deployable values.

| Setting | Example shape |
|---|---|
| Tenant ID | `<tenant GUID>` |
| API client ID and scope | `<API application client ID>`; `api://<API application client ID>/access_as_user` |
| Browser client ID | `<browser application client ID>` |
| SPA redirect URIs | `https://<web-app-fqdn>/auth/callback`; optionally `http://localhost:5173/auth/callback` for the jump VM test UI |
| Foundry project endpoint | `<Foundry project endpoint>` |
| Approved SharePoint scope | `<Graph site ID>` and `<SharePoint drive ID>` |
| OBO certificate | Key Vault URI, secret name, and optional version |
| Session state | Private Cosmos endpoint, database, container and managed-identity configuration |
| Callback encryption | Key Vault URI and dedicated callback-key name/version |

Keep actual identifiers and deployment-specific values in protected
configuration. Review the [identity architecture](obo-identity-authorization-architecture.md)
for why each credential and permission is needed and the [Entra setup
guide](entra-registration-and-consent-guide.md) for the registration and
consent procedures.
