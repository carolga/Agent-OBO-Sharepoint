# Entra App Registration and Consent Guide

This guide contains the Entra portal and Microsoft Graph setup procedures for
the two POC applications, the Hosted Agent's callback role, and per-user
consent. For the identity model and reasons behind these settings, see the
[OBO identity and authorization architecture](obo-identity-authorization-architecture.md#registration-and-consent-dependencies).
For Azure provisioning and publishing order, see the
[implementation and deployment plan](implementation-plan.md#deployment-order).
Reuse existing registrations and grants where appropriate; do not create
duplicates or broaden consent without review.

## Before starting

1. In the [Entra admin center](https://entra.microsoft.com/), select the intended directory. Obtain approval to create registrations and, separately, to grant the specific delegated permissions. A subscription Owner role does not itself grant tenant consent.
2. Use an identity permitted to manage these registrations. Granting consent requires an appropriately authorized Entra role **and** a management tool with the required delegated Graph permission. See Microsoft's [delegated grant prerequisites](https://learn.microsoft.com/graph/api/oauth2permissiongrant-post?view=graph-rest-1.0#permissions).
3. Identify the two test users and the browser redirect URIs. Register the private HTTPS UI callback once its FQDN is known. The optional jump VM test UI also needs `http://localhost:5173/auth/callback`.

## 1. Register the API

### Create the registration

In **Identity -> Applications -> App registrations -> New registration**:

1. Name it `obo-sop-poc-api`.
2. Choose **Accounts in this organizational directory only** and register it. Record the **Application (client) ID** and **Directory (tenant) ID** from **Overview**.
3. Leave the API redirect URI empty. This API receives bearer tokens and performs OBO; it is not the interactive browser client.

| Setting | Why |
|---|---|
| Single tenant | This POC is restricted to one Entra tenant; it does not establish that every user in that tenant is authorized. |
| API client ID and tenant ID | Identify the application and authority for configuration and token validation. They are identifiers, not credentials. |
| No API redirect URI | OBO is a server-to-server token exchange, not an interactive redirect to the API. |

See Microsoft's [API registration and exposed scopes](https://learn.microsoft.com/entra/identity-platform/quickstart-configure-app-expose-web-apis) and [OBO flow](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-on-behalf-of-flow).

### Expose the API scope

1. Open **Expose an API** and add the default **Application ID URI** `api://<API-client-id>`.
2. Select **Add a scope**. Set **Scope name** to `access_as_user`, **Who can consent** to **Admins only**, and **State** to **Enabled**.
3. Provide an admin consent display name and description that explain calling the underwriting SOP API on behalf of the signed-in user. These labels describe the request; they do not change the scope's technical value or grant SharePoint access.
4. Record the full scope `api://<API-client-id>/access_as_user`. Do not preauthorize the browser for this delegated flow; the separate hosted-agent application role is described below.

| Setting | Why |
|---|---|
| Application ID URI | Names the API as a resource and prefixes its scopes; it is not the API's network URL. |
| `access_as_user` | Lets the browser request delegated access to this API. The API must validate the token's issuer, tenant, audience, lifetime and required scope. |
| Admins only | Makes administrator consent necessary for this custom scope; this is the POC's governance choice, not a requirement for every API. |
| Enabled | Allows the scope to be requested. Display names/descriptions explain the request but do not grant access. |
| No preauthorized client for the browser flow | The browser uses explicit per-user delegated grants, not broad preauthorization. A distinct application role for the hosted-agent callback is described below; it does not authorize Graph access. |

### Add delegated Graph permission

Under **API permissions -> Add a permission -> Microsoft Graph -> Delegated permissions**, add **Files.Read.All**. Do **not** choose the application permission with the same name.

`Files.Read.All` is a [supported delegated permission for driveItem search](https://learn.microsoft.com/graph/api/search-query?view=graph-rest-1.0); file-content reads also support it, although [Files.Read is the least-privileged permission for a content read alone](https://learn.microsoft.com/graph/api/driveitem-get-content?view=graph-rest-1.0). The POC uses one permission for its planned search and reads. It covers files the signed-in user can access, potentially beyond this library: trusted executor code must verify the approved site and drive and read each result as that user before exposing it.

Adding a permission declares what the API may request; it **does not grant consent** or SharePoint access. The existing API also declares delegated `User.Read` from registration defaults, but the POC grants below do not consent to it. Do not silently add `Sites.Read.All`, Graph application permissions, or an app-only fallback.

### Define the hosted-agent callback app role

The hosted agent must authenticate to the API's `POST /api/tools/search` callback as an application. This is separate from the browser's delegated `access_as_user` scope and from the API's delegated Graph permission:

1. In the API app registration, open **App roles -> Create app role**.
2. Set **Display name** to `Invoke underwriting SOP tool`, **Allowed member types** to **Applications**, **Value** to `ToolExecutor.Invoke`, and **Enabled** to **Yes**. The description should state that this role permits the hosted workload to call only the trusted SOP search executor.
3. After the Foundry hosted-agent workload identity exists, assign this API application permission to that identity and grant the required consent under the tenant's approval policy.
4. Verify an app-only API token contains `roles: ["ToolExecutor.Invoke"]`. The API rejects delegated tokens on the callback route.

Do not grant this role to the browser. Do not add Microsoft Graph application permissions to the Hosted Agent; only the API performs user OBO. Assign this role only after the Hosted Agent identity exists, then validate the callback and delegated user retrieval separately.

### Add a confidential-client credential

For the Azure-hosted API, create an **exportable certificate in Key Vault**
through the private endpoint as described in the
[certificate lifecycle](../infra/bicep/README.md#obo-certificate-lifecycle).
In the API registration, open **Certificates & secrets -> Certificates ->
Upload certificate** and upload only its public `.cer`. Record its
thumbprint and expiry without removing existing credentials. Grant the API
managed identity `Key Vault Secrets User` on the vault and configure
`Poc__CertificateVaultUri`, `Poc__CertificateSecretName`, and optionally
`Poc__CertificateSecretVersion`.

The API reads the PKCS#12 secret into ephemeral process memory and uses its
private key to authenticate itself during OBO. It does not send the key to the
browser or model or persist it to disk. Rotate before expiry; do not commit
keys, PFX files, secrets or tokens. Microsoft recommends
[certificates over client secrets for production](https://learn.microsoft.com/entra/identity-platform/how-to-add-credentials).

## 2. Register the browser client

1. Create a second registration named `obo-sop-poc-web`; choose **Accounts in this organizational directory only**. Record its **Application (client) ID**.
2. Under **Authentication -> Add a platform**, choose **Single-page application** and register `https://<web-app-fqdn>/auth/callback` when the private UI FQDN is known. If using the optional jump VM test UI, also add `http://localhost:5173/auth/callback`.
3. Under **API permissions -> Add a permission -> My APIs**, choose `obo-sop-poc-api`, select delegated `access_as_user`, and add it. If the API is not listed, check directory, scope and app ownership; do not substitute a different API.
4. Leave implicit access-token and ID-token issuance disabled. Do not add a client secret, certificate, native-client redirect, fallback public-client flow or direct Microsoft Graph permission.

| Setting | Why |
|---|---|
| SPA platform and redirect | Entra returns the authorization response to the registered callback; SPA configuration supports the browser token exchange. Use the private UI's exact HTTPS URI. |
| `http://localhost` | Needed only for the optional loopback-only test UI on the jump VM, not for the deployed private UI. |
| Authorization code + PKCE | The browser will use a code verifier to protect the authorization code. **PKCE is implemented by the browser authentication library**, not enabled by merely creating the registration. Microsoft recommends this flow for SPAs. |
| No implicit grant | The planned application uses authorization code with PKCE rather than implicit token issuance. |
| No client credential | A SPA is a public client; a secret or private key in browser code cannot be protected. |
| API scope only | The browser requests a token for the API; the API—not the browser—obtains and uses the Graph token. An ID token is not the API access token. |

See Microsoft's [authorization code and SPA guidance](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-auth-code-flow) and [redirect URI guidance](https://learn.microsoft.com/entra/identity-platform/reply-url).

## 3. Grant consent for the two POC users

**Review before writing:** `Files.Read.All` is sensitive and broader than the POC library. This POC uses grants for its two test users, not tenant-wide consent. The portal's **Grant admin consent for \<tenant\>** action grants for the organization; do not use it to create the two-user-only setup. Review all existing grants and tenant policies first. Do not remove or replace an existing `AllPrincipals` grant without explicit approval and an impact review.

An authorized administrator can create [Microsoft Graph delegated permission grants](https://learn.microsoft.com/graph/api/oauth2permissiongrant-post?view=graph-rest-1.0) with `consentType: Principal`. The management tool needs the documented `DelegatedPermissionGrant.ReadWrite.All` delegated permission and an appropriate role; that is a powerful permission for the **management tool**, not a permission to add to either POC registration. Obtain the necessary tool permission under the organization's approval process.

1. Find the **service principal object IDs** for the browser, API and Microsoft Graph in **Enterprise applications**. The Microsoft Graph application ID is `00000003-0000-0000-c000-000000000000`; its service principal object ID is tenant-specific. Also find each test user's **object ID** in **Users**. An app registration's **Application (client) ID**, its application object ID, and its enterprise application's service principal object ID are different identifiers.
2. Ensure each application has a service principal in the tenant. Inspect existing grants on the browser and API service principals; do not overwrite or duplicate an existing user grant. An administrator using Azure CLI can look up the object IDs as follows:

   ```powershell
   az ad sp show --id "<browser-app-client-id>" --query id --output tsv
   az ad sp show --id "<api-app-client-id>" --query id --output tsv
   az ad sp show --id "00000003-0000-0000-c000-000000000000" --query id --output tsv
   az ad user show --id "<user-a-upn>" --query id --output tsv
   az ad user show --id "<user-b-upn>" --query id --output tsv
   ```

   If a POC app's service principal is missing, an authorized administrator can create it with `az ad sp create --id "<app-client-id>"`, then repeat the lookup. A failed lookup can also indicate insufficient permission; investigate before creating anything.
3. Using an approved Graph management tool, submit the following request once for each row in the table. Substitute the corresponding **service principal object IDs** and the user's object ID, not application client IDs:

```http
POST https://graph.microsoft.com/v1.0/oauth2PermissionGrants
Content-Type: application/json

{
  "clientId": "<client-service-principal-object-id>",
  "resourceId": "<resource-service-principal-object-id>",
  "consentType": "Principal",
  "principalId": "<test-user-object-id>",
  "scope": "<delegated-scope-value>"
}
```

| Client service principal | Resource service principal | `scope` | `principalId` |
|---|---|---|---|
| Browser | API | `access_as_user` | User A |
| Browser | API | `access_as_user` | User B |
| API | Microsoft Graph | `Files.Read.All` | User A |
| API | Microsoft Graph | `Files.Read.All` | User B |

4. Read `GET https://graph.microsoft.com/v1.0/servicePrincipals/<client-service-principal-object-id>/oauth2PermissionGrants` for both clients, following pagination. Confirm the four intended `Principal` grants and inspect any existing `AllPrincipals` or other grants. Per-user consent is not a complete user-access boundary: other grants, user-consent policies, preauthorization, and API authorization can also affect access.
5. The API registration also declares delegated `User.Read`, but the POC's per-user Graph grants contain `Files.Read.All`, not `User.Read`. OBO requests Graph `.default`; verify the resulting token's scopes and effective consent in the target tenant rather than assuming a declared permission was granted.

Consent allows a client to request delegated permissions; it does not override SharePoint permissions. Conversely, SharePoint access alone does not establish Graph consent. See the [permission and consent overview](https://learn.microsoft.com/entra/identity-platform/permissions-consent-overview).

## 4. Review Conditional Access and validate

An authorized administrator should review applicable Conditional Access policies, MFA enrollment and sign-in logs without changing policies or creating bypasses. Policies can depend on user, resource, device, risk and location. The POC API must propagate applicable [claims challenges](https://learn.microsoft.com/entra/identity-platform/claims-challenge) to the browser for interactive handling; the browser must obtain a suitable token and retry. Registration alone does not implement that behavior.

When the application exists, validate these outcomes with **both** users:

1. Browser authorization-code sign-in with PKCE obtains an API-audience token with `access_as_user`; the API rejects wrong issuer, tenant, audience, expired tokens and missing scope.
2. The API uses the user's assertion plus its own credential for OBO and obtains a delegated Graph token. Validate consent and handle interactive claims challenges without logging tokens.
3. Resolve the approved library's drive ID, search, and read content through Graph. User A can retrieve the shared and restricted fixtures; User B can retrieve the shared fixtures but must receive no restricted title, content or citation. Enforce the approved site/drive in the executor.
4. Test denied or absent consent and an applicable Conditional Access challenge; fail closed, and do not fall back to app-only access. Review sign-in logs using the timestamp and correlation ID if interaction is blocked.

## Microsoft Learn references for the GA OBO path

The following links document the standard, generally available Entra OAuth
flows and Microsoft Graph **v1.0** endpoints used in this design. None relies
on a Graph `beta` API, a preview SharePoint integration, or a preview Foundry
knowledge feature. GA status describes the documented platform interface; it
does not certify this repository, tenant configuration, permissions, or a
live deployment.

| Flow step | Microsoft documentation | Application to this POC |
|---|---|---|
| Browser sign-in and API token | [OAuth 2.0 authorization code flow](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-auth-code-flow) | The SPA uses authorization code with PKCE to get an access token for the API. Microsoft recommends supported authentication libraries rather than hand-crafting protocol requests. |
| Expose the API scope | [Configure a web API to expose scopes](https://learn.microsoft.com/entra/identity-platform/quickstart-configure-app-expose-web-apis) | The API registration exposes delegated `access_as_user`, which the browser requests. |
| API confidential-client credential | [Add and manage app credentials](https://learn.microsoft.com/entra/identity-platform/how-to-add-credentials) and [certificate credentials](https://learn.microsoft.com/entra/identity-platform/certificate-credentials) | The API authenticates with its server-side certificate during OBO; this credential is separate from the user's access token and is never sent to the browser or agent. |
| OBO protocol | [OAuth 2.0 On-Behalf-Of flow](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-on-behalf-of-flow) | The API accepts a user token whose audience is the API, exchanges it with its own credential for a delegated downstream token, and calls Graph as that user. OBO represents a user; it is not an app-only flow. |
| OBO implementation in this C# API | [On-behalf-of flows with MSAL.NET](https://learn.microsoft.com/entra/msal/dotnet/acquiring-tokens/web-apps-apis/on-behalf-of-flow) | The .NET API uses MSAL.NET's `AcquireTokenOnBehalfOf` to acquire Graph access for the signed-in user. |
| Search SharePoint files | [Microsoft Graph Search `POST /search/query` (v1.0)](https://learn.microsoft.com/graph/api/search-query?view=graph-rest-1.0) | The API searches with the delegated Graph token. Search results are candidates, not permission to return file content; code checks the configured site and drive and reads each result separately. |
| Read a selected file | [Download driveItem content (v1.0)](https://learn.microsoft.com/graph/api/driveitem-get-content?view=graph-rest-1.0) | The API retrieves the selected file using the same user's delegated access before returning an excerpt or citation. |
| Handle additional authentication requirements | [Claims challenges, claims requests, and client capabilities](https://learn.microsoft.com/entra/identity-platform/claims-challenge) | The API and browser propagate and satisfy applicable claims challenges, such as Conditional Access; they do not bypass policy. |
| Administer per-user delegated consent | [Create a delegated permission grant (Graph v1.0)](https://learn.microsoft.com/graph/api/oauth2permissiongrant-post?view=graph-rest-1.0) | This is an administrative setup API for granting the browser-to-API and API-to-Graph delegated scopes to named users. It is not called by either agent. |
| Assign the hosted callback role | [Grant an app role assignment (Graph v1.0)](https://learn.microsoft.com/graph/api/serviceprincipal-post-approleassignedto?view=graph-rest-1.0) | This is separate administrator setup for the Hosted Agent's `ToolExecutor.Invoke` role on the API. It does not authorize Graph access. |

The POC's use of delegated `Files.Read.All` is a permission choice for its
Graph search and file-read behavior, not a claim that Microsoft requires that
permission for every file-read scenario or that it is least privilege. Review
the permission tables on each Graph endpoint and obtain approval for the
tenant's intended consent scope. No Graph application permission is granted
to either agent.

### Related pattern: agent function calling

Microsoft Learn's [Use function calling with Microsoft Foundry agents](https://learn.microsoft.com/azure/foundry/agents/how-to/tools/function-calling)
shows how to define a tool's name and parameters, handle a model's
`function_call`, and return `function_call_output` so the model can continue.
The model requests the function; trusted application code runs it.

In this POC, the Prompt Agent returns a `search_underwriting_sops` call for
the API to execute. The Hosted Agent runs its own tool loop and sends the
call to the same API through an authenticated callback. In both paths, only
the API performs OBO and reads SharePoint through delegated Microsoft Graph;
the model gets authorized excerpts and citations, not user or Graph tokens.
See the [sequence diagram](../README.md#3-how-the-agents-use-a-function-tool-and-obo)
for both paths.
