# Private Bicep infrastructure

These Bicep templates describe the private POC environment. The API container
is deliberately gated behind `deployApi`; create it only after the Key Vault
certificate is available. Removing a local template does not delete any
previously deployed Azure resources.

Bicep is authoritative for the live POC. An independent, unvalidated
Terraform alternative and its coverage matrix are in [../terraform/README.md](../terraform/README.md).
The main, API, state and web templates merge resource-group tags into their
declared resource tags; group tags take precedence. For this POC the resource
group may carry environment-specific values. This does not preserve
resource-specific tags absent from the group or cover resources whose template
does not set tags. Review every deployment's what-if before applying.
Globally unique resource-name defaults derive from the target resource group.
When deploying modules separately, pass the same name values to each template.
For the complete ordering, including Entra registrations and agent publishing,
see the [deployment order](../../docs/implementation-plan.md#deployment-order).

## Architecture

- The Foundry account is created with agent VNet injection, a dedicated delegated subnet, local authentication disabled, and public access disabled. Foundry networking is configured at account creation, so an existing public account cannot be converted in place.
- The application API runs in an internal Azure Container Apps environment with public network access disabled. Its app-level ingress is `external` so it can be reached from the connected VNet, but the environment's inbound address is private. The API identity pulls from ACR, reads the API certificate secret from Key Vault, and can invoke agents in the private Foundry project.
- The static browser UI runs in a separate Container App in the same internal environment. Its Nginx server proxies same-origin `/api` requests to the API over HTTPS, and a dedicated managed identity has only `AcrPull`. The Container Apps environment keeps public network access disabled.
- The API sets `AZURE_CLIENT_ID` to its user-assigned identity so `DefaultAzureCredential` selects that identity. Its allowed host matches the app's VNet-reachable FQDN.
- Foundry, ACR, and Key Vault use private endpoints and private DNS zones. The existing ACR must be Premium for Private Link. Disable ACR public access only after the private endpoint is approved and DNS is verified.
- The VNet has separate agent, private-endpoint, application, jump, and Bastion subnets. NAT Gateway provides outbound connectivity and a stable egress IP; it does not filter destinations.
- The jump VM is Windows Server 2022 with Trusted Launch and Entra login. It has no public IP; RDP and SSH are allowed only from the Bastion subnet. Bastion has a public IP and is the sole inbound edge.
- A dedicated non-administrator local SSH account permits key-authenticated forwarding only to approved registry, Foundry, Cosmos, Key Vault and private API endpoints on port 443. It does not use Entra Conditional Access.
- The API uses private Cosmos history and encrypted shared callbacks. Scale-out requires an API image that uses this shared state; process-local callback state is not safe across replicas.

## Application session storage

Deploy `state.bicep` before the new API image. It creates a private serverless Cosmos account in **East US 2**; `location` controls the private endpoint in the VNet, while `cosmosLocation` controls storage. API, Foundry and Key Vault can use a separate region. Resource names and region choices are parameters for each environment.

The database `underwriting-sessions` has strong consistency and containers `sessions` (86400-second default TTL) and `callbacks` (120-second default TTL), partitioned by `/partitionKey`. TTL requires consistent indexing mode; callbacks exclude user paths, while sessions index expiry and update metadata for listing. Item TTL is recalculated from absolute logical expiry, so callback writes do not extend assertion validity. Public access and account-key authentication are disabled.

The existing API identity receives Cosmos data contributor at this database and Key Vault Crypto Service Encryption User scoped only to new RSA-3072 key `obo-callback-state`. Do not reuse the OBO authentication certificate for callback encryption, grant the agent access to the store/key, or add Graph application permissions.

The session-list endpoint also requires metadata indexes on `expiresAt` and `updatedAt`. These were applied with the focused `session-indexes.bicep` template. Do not redeploy the broader `state.bicep` just to change those indexes: its what-if includes unrelated Cosmos, Key Vault, role-assignment and networking changes.

Preview/deploy `state.bicep`, then build and push a distinct Linux/AMD64 API tag. Preview/deploy `api.bicep` with that explicit `apiImageTag` and `maxReplicas=1` first; verify `/readiness`, both container TTLs, narrow roles and cross-client persistence before allowing `maxReplicas=2`. If rolling back, use an image and configuration that support the same shared-state contract; never scale out an image that relies on process-local callback state.

For private developer smoke checks, set `STATE_SMOKE_ENDPOINT` and `STATE_SMOKE_KEY_ID` process-locally and run the test project with `--filter Category=CosmosIntegration`. Use a scoped temporary test identity/role when necessary and remove it afterward. The test uses synthetic non-bearer text, two independent Cosmos/crypto clients, and deletes its records. Missing environment explicitly skips the integration test. Storage readiness or synthetic tests do not prove live user OBO.

Validate the target environment's identity, consent and delegated access using the checks in the [Entra registration and consent guide](../../docs/entra-registration-and-consent-guide.md#4-review-conditional-access-and-validate). Storage readiness and synthetic tests do not prove live user OBO.

## Browser testing from RDP

The private API is not a website: its root URL returns 404. Use `https://<api-app-fqdn>/readiness` for its unauthenticated health check. Chat routes are authenticated POST endpoints.

The workstation's `http://localhost:5173/` is a different loopback address from the VM's. To install/update the existing UI on the jump VM, provide the tenant and public app IDs so Vite can build the SPA for the selected tenant:

```powershell
.\infra\bicep\deploy-test-ui.ps1 `
  -ResourceGroup '<resource group>' `
  -ApiBaseUrl 'https://<api-app-fqdn>' `
  -TenantId '<tenant ID>' `
  -BrowserClientId '<browser app client ID>' `
  -ApiClientId '<API app client ID>'
```

After it reports `OBO_TEST_UI_READY`, open **http://localhost:5173/** inside RDP.

The helper verifies private API readiness, installs a checksum-verified portable Node.js LTS runtime if needed, restores the locked browser dependencies, builds the UI, and registers the `OBO POC test UI` startup task under Local Service. The preview server binds only loopback, forwards `/api` to the private API with the target Host header and original bearer/challenge headers, and retains the existing localhost sign-in callback. It checks the UI, SPA callback and expected unauthorized API response. It adds no public listener, firewall exception, app registration, user grant or runtime Azure role. This is a test-only Vite preview, not production frontend hosting. Files are in `C:\ProgramData\obo-poc-test-ui`; the portable runtime is under `C:\ProgramData\obo-poc-tools`.

From an elevated VM PowerShell, use `Stop-ScheduledTask -TaskName 'OBO POC test UI'` to stop it and `Disable-ScheduledTask -TaskName 'OBO POC test UI'` to prevent startup. Use `Start-ScheduledTask` or rerun the deployment helper to resume testing. Browser sign-in and real-user OBO still require acceptance; an unauthenticated 401 only verifies routing and authorization enforcement.

## Private Azure-hosted UI

The UI Container App serves its environment-assigned FQDN inside the private Container Apps environment. The environment is internal and has `publicNetworkAccess: Disabled`; only VNet-connected clients can reach it. Nginx proxies `/api/` to the API FQDN over TLS with the API's expected Host header and SNI. The SPA callback is derived from `window.location.origin`, so localhost remains the local callback and the private HTTPS origin uses its own callback.

The browser app registration must include `https://<web-app-fqdn>/auth/callback` in its SPA redirect list. Add `http://localhost:5173/auth/callback` only when using the optional jump VM test UI.

To rebuild and deploy the UI with a fresh tag:

```powershell
$tag = 'choose-a-new-tag'
$tenantId = '<tenant ID>'
$browserClientId = '<browser application client ID>'
$apiScope = 'api://<API application client ID>/access_as_user'
$registry = '<your-registry>.azurecr.io'
$image = "${registry}/underwriting-web:$tag"
docker build --platform linux/amd64 `
  --build-arg VITE_TENANT_ID=$tenantId `
  --build-arg VITE_BROWSER_CLIENT_ID=$browserClientId `
  --build-arg VITE_API_SCOPE=$apiScope `
  --file infra\bicep\ui\Dockerfile `
  --tag $image .
python infra\bicep\push-private-image.py `
  --source $image `
  --registry $registry `
  --subscription '<subscription ID>' `
  --tenant '<tenant ID>' `
  --resource-group '<resource group>' `
  --bastion-name '<Bastion name>' `
  --vm-name '<jump VM name>' `
  --target $image
az containerapp update `
  --resource-group '<resource group>' `
  --name ca-obo-web-private `
  --image $image
```

Verify the new revision is healthy, latest-ready and receiving the intended traffic. For an image-only update, use the focused command above rather than reapplying infrastructure. The web template creates the UI Container App, its dedicated user-assigned identity and a registry-scoped `AcrPull` assignment. It references the existing environment, API and ACR; it does not change the API or network.

## Microsoft-documented patterns

These are supported platform patterns, not POC-specific security guarantees:

| Pattern | Application |
|---|---|
| VNet injection is configured at Foundry-account creation, with a delegated agent subnet. | Use a separate private account rather than attempting to convert an existing public account in place. |
| Private Link plus private DNS provides private service endpoints; public network access can then be disabled. | Used for Foundry, ACR, and Key Vault. |
| An internal Container Apps environment uses a delegated infrastructure subnet. | API and UI ingress stay inside the VNet, although app ingress is marked `external` relative to the internal environment. |
| Bastion connects to private VMs without assigning those VMs public IPs. | Only Bastion exposes a public inbound endpoint. |
| NAT Gateway supplies outbound SNAT, not destination filtering. | Use an Azure Firewall or equivalent if egress allow-listing is later required. |

References: [Foundry networking options](https://learn.microsoft.com/azure/foundry/agents/concepts/networking-options), [Foundry VNet configuration](https://learn.microsoft.com/azure/foundry/agents/how-to/virtual-networks), [Foundry networking deep dive](https://learn.microsoft.com/azure/foundry/agents/concepts/agents-networking-deep-dive), [Container Apps ingress](https://learn.microsoft.com/azure/container-apps/ingress-overview), [Container Apps private DNS](https://learn.microsoft.com/azure/container-apps/private-endpoints-with-dns#ingress-for-the-virtual-network-scope), [ACR Private Link](https://learn.microsoft.com/azure/container-registry/container-registry-private-endpoints), [Azure Bastion](https://learn.microsoft.com/azure/bastion/bastion-overview), and [Key Vault Private Link](https://learn.microsoft.com/azure/key-vault/general/private-link-service).

## Push a local image to private ACR

On the configured Windows workstation, use Azure CLI with an identity authorized to push to the registry, Docker Desktop, Python, OpenSSH and the installed `crane` client. The jump-host identity is not used for this push. From the repository root:

```powershell
$tag = 'choose-a-new-tag'
$registry = '<your-registry>.azurecr.io'
$image = "${registry}/underwriting-api:$tag"
.\infra\bicep\build-private-api-image.ps1 -Tag $tag -Registry $registry
python infra\bicep\push-private-image.py `
  --source $image `
  --registry $registry `
  --subscription '<subscription ID>' `
  --tenant '<tenant ID>' `
  --resource-group '<resource group>' `
  --bastion-name '<Bastion name>' `
  --vm-name '<jump VM name>' `
  --target $image
```

The build helper runs `dotnet publish` on Windows, packages the output with the .NET runtime image, and verifies `linux/amd64` for the Container Apps environment. It uses the normal local NuGet configuration; if restore cannot reach a feed, resolve that before building. Always choose an image tag intentionally and use the same image name for both push arguments rather than overwriting a deployed tag. The push script starts a Bastion tunnel and a localhost SOCKS proxy, checks the pinned SSH host key, pushes with `crane`, verifies the remote digest, and stops its tunnels. Ports 50222 and 49296 must be available. Ordinary `docker push` is not routed through this proxy. The temporary Docker configuration contains an unencrypted short-lived registry credential and is removed on normal completion or handled failure; an abrupt process or machine termination may leave temporary files in the user's temp directory.

The configured workstation stores the tunnel key in `%USERPROFILE%\.ssh\obo-registry-tunnel-ed25519`, the pinned host key in `%USERPROFILE%\.ssh\obo-jump-known-hosts`, and `crane.exe` in `%USERPROFILE%\.obo-private-tools`. Protect the private key: it has no passphrase, and possession grants the limited local-account tunnel capability. The local SOCKS listener is reachable by other processes on the workstation while the push runs. Registry and data endpoint access still require ACR authorization. Registry public access and the ACR admin account remain disabled.

## Staged deployment

The Foundry capability host is asynchronous. Deploy the network and account first, wait for the account provisioning state to become `Succeeded`, then create the project, model deployment, Foundry private endpoint, and project role assignments. This avoids submitting account-scoped operations while the new account is still in `Accepted`.

1. Confirm the subscription, resource group, account-name uniqueness, model version/SKU/quota, and approved VM size. The POC model configuration is GPT-5.2 `DataZoneStandard` in East US at capacity 10; verify current lifecycle and quota before reuse.
2. Run Bicep build and `what-if`. For the account/network stage, use `createFoundryAccount=true`, `deployFoundryResources=false`, and `deployApi=false`.
3. Run `az deployment group create`; wait until `az cognitiveservices account show` reports `Succeeded`.
4. Run `what-if` with `createFoundryAccount=false`, `deployFoundryResources=true`, `deployModel=false`, and `deployApi=false`; deploy the project, Foundry private endpoint, and project role assignments only after the account is ready.
5. If the model deployment does not already exist, run a separate `what-if` with `createFoundryAccount=false`, `deployFoundryResources=false`, `deployModel=true`, and `deployApi=false`, then deploy it. Keeping the model operation separate avoids concurrent writes to the Foundry account.
6. Verify private endpoint connections, DNS, access scopes, and public-network settings from the VNet. Upgrade ACR to Premium before its private endpoint and disable its public access only after validation.
7. Create the Key Vault certificate. After the internal Container Apps environment is ready, use `api-dns.bicep` with its observed default domain and static IP to create the private DNS zone, wildcard record, and VNet link. For the API deployment, use `api.bicep`, which references the existing environment, identity, ACR, and Key Vault and changes only the Container App. Do not use `main.bicep` with `deployApi=true` for a staged update to an already-created environment: the full template also reconciles unrelated networking and role resources.

For an image-only update to the API, `az containerapp update --image` avoids reapplying the full Container App template; verify the new revision and traffic before declaring it healthy. Review any `api.bicep` what-if carefully before redeploying, and resolve unexpected changes to read-only fields or container resources before applying.

### OBO certificate lifecycle

The API uses the certificate's exportable PKCS#12 secret to create a client assertion for OBO. Keep that private key in Key Vault; the API identity reads it at runtime and loads it into ephemeral process memory. Generate the certificate through the private endpoint from the jump VM. If the jump VM identity needs certificate-management access, obtain explicit approval for a temporary `Key Vault Certificates Officer` assignment scoped to this vault and remove it immediately after creation. The API identity needs `Key Vault Secrets User`, not certificate-management permissions. Retrieve only the public `.cer` for the Entra API app registration, and append it without replacing existing credentials.

Example (substitute the approved values and stage parameters):

```powershell
$appParameters = @(
  'tenantId=<tenant-GUID>'
  'apiClientId=<API-app-client-GUID>'
  'browserClientId=<browser-app-client-GUID>'
  'allowedUserIds=["<user-object-ID-1>","<user-object-ID-2>"]'
  'siteId=<Graph-site-ID>'
  'libraryDriveId=<Graph-drive-ID>'
  'libraryUrl=https://<tenant>.sharepoint.com/<library>'
)
az bicep build --file infra\bicep\main.bicep --stdout | Out-Null
az deployment group what-if `
  --resource-group <resource-group> `
  --template-file infra\bicep\main.bicep `
  --parameters $appParameters "operatorPrincipalId=<user-object-id>" `
    createFoundryAccount=false deployFoundryResources=true deployModel=false deployApi=false
```

Example API preview and deployment (run only after the certificate secret exists):

```powershell
# Get the values from the existing internal environment, then preview and deploy DNS.
$domain = az containerapp env show --resource-group <resource-group> --name cae-obo-private-eus --query properties.defaultDomain -o tsv
$ip = az containerapp env show --resource-group <resource-group> --name cae-obo-private-eus --query properties.staticIp -o tsv
az deployment group what-if --resource-group <resource-group> --name private-api-dns `
  --template-file infra\bicep\api-dns.bicep `
  --parameters "environmentDefaultDomain=$domain" "environmentStaticIp=$ip"
az deployment group create --resource-group <resource-group> --name private-api-dns `
  --template-file infra\bicep\api-dns.bicep `
  --parameters "environmentDefaultDomain=$domain" "environmentStaticIp=$ip"

az bicep build --file infra\bicep\api.bicep --stdout | Out-Null
az deployment group what-if `
  --resource-group <resource-group> `
  --name private-phase1-api `
  --template-file infra\bicep\api.bicep `
  --parameters $appParameters
az deployment group create `
  --resource-group <resource-group> `
  --name private-phase1-api `
  --template-file infra\bicep\api.bicep `
  --parameters $appParameters
```

The Entra, allowed-user and SharePoint identifiers have no defaults in either
template; supply them for each deployment as shown. `main.bicep` defaults
`deployApi` to `false` and creates the Foundry account by default. Verify the
target subscription, resource group and private project before deployment.
