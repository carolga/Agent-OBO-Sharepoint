# OBO Identity and Authorization Architecture

This page explains the trust boundaries, token purposes, delegated Graph
access and authorization decisions shared by both agents. The
[function-call and token-flow diagram](diagrams/obo-function-call-token-flow.drawio)
shows the same interaction visually. For registration and consent steps, use
the [Entra setup guide](entra-registration-and-consent-guide.md); for build
and deployment order, use the [implementation plan](implementation-plan.md).

## Default identity and tool flow

Use single-tenant Entra authorization-code sign-in with PKCE in the browser client. The client obtains an access token for the application API, not an ID token and not a token intended for SharePoint or Foundry.

The ASP.NET Core API validates that token and holds the user's assertion in trusted server-side request context. When the model requests `search_underwriting_sops`, the tool executor uses Microsoft Identity Web / MSAL as a confidential middle tier for OBO to obtain a delegated Microsoft Graph token. The API's confidential-client credential authenticates the app; it is separate from the user's assertion. Prefer a supported certificate or federated credential and protected configuration. A managed-identity token by itself is not a user assertion.

Agent endpoint calls are separate: the application invokes either Foundry agent using its workload identity. OBO is performed for the downstream retrieval tool, not to let the model or agent authenticate itself. Resolve actual delegated permissions, consent and resource audiences from the target tenant/API contract before implementing; do not invent scope IDs.

| Credential or context | Audience / receiver | Purpose |
|---|---|---|
| Browser API access token | Application API | Authenticates the underwriter. Validate API audience, tenant, lifetime and delegated scope. |
| Foundry workload token | Prompt/hosted agent endpoint | Authenticates the immediate application workload. It does not represent the user. |
| OBO-acquired delegated Graph token | Microsoft Graph; request `https://graph.microsoft.com/.default` using consented delegated permissions | Represents the signed-in user in the Graph `Authorization` header for search and file reads. Acquire only when executing the function tool. |
| Short-lived tool request handle | Hosted-agent tool-executor callback | Resolves to server-held user assertion/request context. It is opaque, valid for up to two minutes, and allows at most three unique function-call IDs, each executed once; it is not a user token. |
| Preauthenticated file-download URL | Short-lived download endpoint returned by Graph | A bearer capability for a single authorized download, kept in trusted code; never log it or expose it to an agent. |

Do not pass the application API token unchanged to another audience. The delegated Graph token and Foundry workload token are not interchangeable. Do not forward the Graph bearer token to a redirected download URL.

## Prompt agent: OBO-backed function tool

1. The application validates the user token and invokes the prompt agent with its own Foundry workload identity.
2. The prompt agent can return a `function_call` for `search_underwriting_sops` with only a bounded query/category argument.
3. The application validates the call and user/session ownership, acquires the delegated Graph token through OBO and searches for `driveItem` candidates.
4. The executor verifies each candidate belongs to the approved site and library, then reads its content through Microsoft Graph using the same delegated user token. A failed authorization or read must not produce snippets or citations.
5. The application appends the returned response items and matching `function_call_output` to the request-local input array; the next Responses request generates the answer without a persisted Foundry conversation.

The model never sees either token. The app—not the model—executes the function.

The function definition is an agent tool call; it is not the Foundry SharePoint tool. The API executes the call against Microsoft Graph. There is no Foundry IQ knowledge base or directly attached knowledge source in this version of the POC.

## Hosted agent: OBO-backed function tool

1. The application validates the user token, creates a short-lived request context, and invokes the hosted agent using the application workload identity.
2. The hosted agent's own orchestration emits the same function call. Its C# code calls a trusted tool-executor API using the hosted workload identity and opaque request handle.
3. The executor verifies the hosted workload, handle, agent/session and bounded arguments. It resolves the user's validated assertion from server-side context, then performs OBO and Graph retrieval.
4. The executor returns only authorized excerpts/citations. The hosted agent places that result in the matching function output and continues the Responses loop using request-local input history and `store:false`. Bind each callback to a unique function-call ID and enforce a small per-invocation call budget; retries must be idempotent.

Do not forward raw user or Graph bearer tokens to the container. The Cosmos implementation stores only a hash of the opaque handle and an AES-256-GCM encrypted context in a separate two-minute container. A random data key is wrapped by the dedicated Key Vault RSA-3072 key using RSA-OAEP-256; document ID and fixed expiry are authenticated binding data. Key version is retained for rotation. The assertion is unwrapped only after a conditional call reservation and expiry is rechecked immediately before execution. Updates never renew credential validity; cleanup deletes the context, while TTL is only eventual physical cleanup.

The hosted workload uses an app-only API token and `ToolExecutor.Invoke`; delegated tokens are rejected. Only the API identity receives database-scoped Cosmos data access and key-scoped encryption/unwrap access. The hosted identity receives neither. The OBO certificate is separate from the callback key. Never put assertions in agent input, `$HOME`, `/files`, checkpoints, environment variables, logs or traces. Detached/background OBO, refresh-token storage and broader Graph grants are outside this design.

## Microsoft Graph authorization and permission freshness

Microsoft Search runs as the signed-in user and returns security-trimmed candidates, but discovery is index-backed and can lag. Before exposing any candidate's title, citation or content to the agent, enforce the fixed site/library identity and perform a delegated Graph file-content read for that user. Do not treat a search hit alone as proof that its content can still be read.

Use Graph `v1.0` and `Authorization: Bearer <delegated-graph-token>` for both search and file-content requests. For `driveItem` search, delegated `Files.Read.All` is a documented supported permission; it is broader than one library, so the executor must still enforce the approved scope. Determine required consent and verify both users' SharePoint access. Never fall back to application permissions.

Graph `/content` returns a `302` to a short-lived preauthenticated download URL. Treat that URL as a bearer credential: use the HTTPS destination from Graph only in trusted code, do not forward the Graph token, cache or log the URL, and use the SharePoint document URL for citations. Do not cache user-specific results across users or conversations. Test access revocation and indexing delays; this design does not promise instantaneous propagation or cancellation of a previously issued download URL.

## Excluded preview features

The no-preview POC excludes:

- Native Foundry `sharepoint_grounding_preview` tool.
- Remote SharePoint / Copilot Retrieval API knowledge source.
- Microsoft Purview sensitivity-label enforcement and other documented preview-only indexer features.
- Preview REST API versions, including any preview-only token-forwarding, project or agent operation.
- Prerelease .NET packages, including the current Foundry Agent Framework hosting package. Use GA REST APIs or stable packages and defer any operation that requires a preview dependency.

Use Microsoft Graph `v1.0` and explicitly verify each Foundry operation/API version. Implement the documented hosted Responses protocol in ASP.NET Core rather than using a prerelease hosting adapter.

## Session ownership and identity continuity

The API owns chat history in Cosmos with Responses `store:false`, not Foundry
conversations. It derives ownership from the validated `(tid, oid, agent)`,
not from a browser-supplied session ID. Saved turns contain answers and
source references but no bearer tokens or raw tool responses. Before
returning or replaying saved content, the API reauthorizes each source with
the current user's delegated Graph content read; a revoked user must not
receive a saved restricted answer. The browser stores only an
account/agent-scoped session reference.

Hosted callbacks use a separate, encrypted, short-lived context with
logical expiry and replay protection, rather than storing the user assertion
in chat history or sending it to Foundry. Cosmos TTL is cleanup, not
authorization. These are POC controls, not Microsoft platform retention
requirements. See [Agent session state](agent-session-state.md) for precise
partitioning, retention, leases and callback behavior.

The API always invokes Foundry as the workload. It does not use native
SharePoint tool identity passthrough.

## Identity and permission configuration

| Principal | Final configuration |
|---|---|
| Setup/deployment identity | Has the permissions needed to configure Foundry and deploy the application; separate from runtime identities. |
| Browser client | Single-tenant SPA using authorization code with PKCE. Requests only the API's delegated `access_as_user` scope, with exact registered redirect URIs. Has no client secret, certificate, direct Graph permission, native-client redirect, or implicit grant. |
| API confidential client | Single-tenant API exposing `access_as_user`. Uses a protected certificate for OBO and requests delegated Graph `Files.Read.All`; no Graph application permission is used. |
| API workload identity | Invokes Foundry. Its Cosmos permissions are limited to application state, and its Key Vault permissions are limited to the OBO certificate and callback-key operations. It has no Graph application permission. |
| Hosted agent identity | Invokes its Foundry model and calls the executor API using the API's `ToolExecutor.Invoke` application role. It has no Graph, Cosmos DB, or Key Vault access. |
| Underwriters | Use delegated access through the app. SharePoint site/library permissions are evaluated separately for each user. |

### Registration and consent dependencies

The browser and API need separate registrations because the browser is a
public client that cannot protect a credential, while the API is the
confidential middle tier that validates the user assertion and authenticates
itself during OBO. Foundry invocation and the Hosted Agent's callback use
workload identities; neither is a substitute for the signed-in user.

1. **Define the API contract first.** The single-tenant API exposes
   `access_as_user` so the browser has a specific token audience and scope.
   The API also declares delegated Graph `Files.Read.All` for search and file
   reads, and defines `ToolExecutor.Invoke` for application principals.
   Declaring a permission or role does not grant it. The app role authorizes
   only the callback API, never Graph.
2. **Register the SPA against that contract.** The browser requests only
   `access_as_user` with authorization code and PKCE. It has no client
   credential or Graph permission. Register each exact redirect URI: local
   development can use localhost; add the deployed private HTTPS callback
   after the UI FQDN is known.
3. **Consent for users and check content access separately.** Once the
   service principals and two test users exist, grant the browser-to-API
   scope and the API-to-Graph `Files.Read.All` scope per user, not tenant-wide.
   The API also declares a default `User.Read` permission, but it is not in
   these grants. `Files.Read.All` can reach more than the POC library, so the
   executor pins the approved site/drive and performs a delegated file read
   before exposing results. Graph consent does not grant SharePoint access:
   each user's site/library permissions must be checked independently.
4. **Bind protected runtime credentials to the right workloads.** After
   private Key Vault access and the API managed identity exist, the API can
   read its Azure OBO certificate; only the public certificate is registered
   with Entra. The API loads the private key in memory, not on disk. Cosmos
   state and the callback-encryption key are accessible only to the API.
   Once the Hosted Agent workload identity exists, assign it
   `ToolExecutor.Invoke` and the required Foundry invocation access, but no
   Graph, Cosmos DB or Key Vault permissions.
5. **Validate in the target tenant.** Verify token audiences, delegated
   grants and actual SharePoint reads with both users. Conditional Access
   remains tenant-managed; the application propagates applicable claims
   challenges rather than changing policies or adding exclusions.

For the operator steps, see the [Entra registration and consent guide](entra-registration-and-consent-guide.md).
For infrastructure and publishing stages, see the
[implementation and deployment plan](implementation-plan.md#deployment-order).
