# Architecture

## Scope and trust boundary

The user is an authenticated underwriter in one Microsoft Entra tenant. The application locates and explains approved home-loan SOPs that the user is allowed to read. SharePoint remains the source of authority; the application searches and reads it through Microsoft Graph using the underwriter's delegated identity.

The application uses Microsoft Entra user delegation for Microsoft Graph authorization. The agent's workload identity is not a substitute for the underwriter's identity.

The solution is read-only. Exclude borrower records, loan origination updates, loan approval/denial, applicant scoring and autonomous underwriting decisions. Use synthetic SOP fixtures for development; actual policy documents require the organization's approval.

## Components

| Component | Responsibility |
|---|---|
| Browser UI container | Serves the built Vite SPA from Nginx and proxies same-origin `/api` traffic over HTTPS to the private API. |
| ASP.NET Core API | Entra token validation, owned-session leases, history reauthorization, agent invocation and API-owned OBO. |
| Private application Cosmos DB | Strongly consistent, managed-identity-only session history and encrypted callback coordination. Not Foundry-managed conversation storage. |
| Dedicated Key Vault callback key | Wraps per-callback AES keys; separate from the API's OBO certificate. Only the API identity needs unwrap access. |
| `search_underwriting_sops` tool executor | Validates bounded search arguments, acquires a delegated Graph token through OBO, checks the approved site/library, reads authorized files and returns excerpts and citations. It never gives tokens to a model. |
| Ordinary prompt agent | GA model and instructions; requests `search_underwriting_sops` through application-owned function calling. No Copilot harness is assumed. |
| .NET hosted agent | Custom C# agent container on the GA hosted-agent service; implements the documented stable Responses runtime contract without prerelease hosting packages and dispatches function calls to the trusted tool executor. |
| Microsoft Graph `v1.0` | Microsoft Search finds user-accessible candidates; delegated file-content requests authorize reads from SharePoint. |
| SharePoint SOP library | Approved documents, versions, access permissions and policy ownership. |
| Operational telemetry / audit | Correlation, route, versions, user/workload attribution, retrieval outcome, citations and access failures; no raw tokens or full document text. |

## Agent layout and configuration ownership

Agent names use the `underwriting-sop-<type>` convention. The C# Prompt Agent
publisher and its manifest are under `src\Underwriting.PromptAgent.Publisher`;
the common instructions and function schema are under
`src\Underwriting.Contracts\AgentAssets`. The Hosted Agent's runtime
implementation stays under `src\Underwriting.HostedAgent`. The contracts
project embeds the shared files for both API and Hosted Agent use, avoiding a
runtime dependency on the current working directory.

| Concern | Source of truth | Owner at runtime |
|---|---|---|
| Agent instructions | `src\Underwriting.Contracts\AgentAssets\underwriting-sop-instructions.md` | Foundry Prompt Agent version; Hosted Agent request |
| Function name/schema | `src\Underwriting.Contracts\AgentAssets\search_underwriting_sops.json` | Both agents; trusted .NET code enforces the arguments |
| Prompt Agent name and publish settings | `src\Underwriting.PromptAgent.Publisher\agent.json` | Foundry version created by the C# publisher |
| Prompt invocation and function-call loop | `src\Underwriting.Api\FoundryAgentClient.cs` | ASP.NET Core API |
| Hosted invocation and function-call loop | `src\Underwriting.HostedAgent` | Hosted Agent container |
| OBO and Graph retrieval | `src\Underwriting.Api` | Trusted ASP.NET Core API |

Prompt Agent deployments are versioned snapshots: editing the Markdown or
manifest does not change a deployed version until the publisher is run
again. The publisher only manages the ordinary Prompt Agent; root `azure.yaml`
continues to describe the Hosted Agent.
Tenant IDs, app IDs, approved user IDs, SharePoint site/library identifiers,
and Foundry endpoints are supplied through environment configuration or
required Bicep parameters, not checked-in API defaults.

## Cosmos session and callback design

See [Agent session state](agent-session-state.md) for the full storage
lifecycle, ownership rules, API operations, and linked implementation.

The private serverless Cosmos account is deployed in **East US 2**; API, Foundry, Key Vault and the VNet/private endpoint stay in East US. Cross-region calls add latency. The `underwriting-sessions` database has two containers with `/partitionKey` and no account-key authentication. TTL requires consistent indexing mode: callbacks exclude user paths, while sessions index expiry and update time for the metadata-only session list:

| State | Partition and retention | Controls |
|---|---|---|
| `sessions` | SHA256 of validated tenant/user/agent; random session ID; 24-hour idle expiry after the last saved turn. | Eight completed turns; ETag-protected three-minute turn lease; 110-second operation deadline; owner-only read/delete; no full tool excerpts or bearer tokens. |
| `callbacks` | SHA256 of random 32-byte handle; fixed two-minute expiry, never renewed by updates. | AES-256-GCM context and RSA-OAEP-256 Key Vault wrapping; ETag reservations; three unique call IDs; identical completed calls return cached output, in-flight/failed/changed calls return conflict. |

Strong consistency is required because the invoking API replica and callback replica use separate Cosmos clients/session-token caches. Otherwise a final answer could be saved without the newest callback source references. TTL is cleanup, not authorization: logical expiry is checked even before physical deletion, including again after key unwrap. Callback completion removes its context; failed cleanup is logged and fixed expiry still applies. These controls do not enable background OBO or persist refresh tokens.

Every saved source carries its Graph item ID. Before returning or replaying history, the API rechecks each distinct source through the fixed drive using the **current request's** assertion and delegated file read. Revoked access fails closed, without returning the saved answer. Prior tool outputs/reasoning are not replayed; only validated alternating user/assistant text is accepted. Browser storage adds only a per-account/per-agent session ID, and stale asynchronous results are ignored when the account or agent changes. New session drops the browser reference; Delete removes server history.

The API identity has Cosmos data contributor at the database and crypto service encryption at the dedicated `obo-callback-state` key. The hosted identity has neither data access nor unwrap rights. This app-owned store does not convert the Foundry project to Standard Setup or populate the hosted-agent durable state store. `store:false` does not disable all platform retention or telemetry.

## Model usage and estimates

The prompt loop records model and token counts from every Responses round. The hosted loop carries per-round usage in bounded response metadata. The API saves supported per-category token counts and cost estimates with successful turns; missing or invalid usage is marked unpriced rather than inferred from only the final round. The UI shows uncached input, cached input and output separately; cached input is not charged twice. Incomplete usage makes totals partial or unavailable.

The estimator is implemented in
[`src\Underwriting.Api\ModelCostEstimator.cs`](../src/Underwriting.Api/ModelCostEstimator.cs)
and uses a static public retail-rate snapshot. When the model, region, deployment
type or SKU changes, refresh the rates from the
[Azure Retail Prices API](https://prices.azure.com/api/retail/prices). Estimates
exclude failed or cancelled requests, hosted compute, infrastructure,
negotiated pricing and taxes; they are not invoices.

Microsoft guidance used here includes PKCE, certificate credentials, middle-tier OBO and claims challenges. Microsoft also explicitly documents the backend-calls-downstream alternative to Foundry-managed token delegation, reducing token exposure to agents. Our fixed library, app-owned Cosmos schema, strong consistency, expiry and envelope encryption are architecture choices, not Microsoft mandates. See [Microsoft references](microsoft-references.md).

## What the agent calls: function tool vs. knowledge source

The agent calls the custom **function tool** `search_underwriting_sops`. The function is a schema exposed to the model; the model can request it, but it does not execute the implementation or perform OBO.

The trusted .NET **function executor** validates the request, performs OBO for the signed-in user, and calls Microsoft Graph to search and read SharePoint files. It returns only authorized excerpts and citations as the function result, and the agent uses that result to form its answer.

| Term | In this POC |
|---|---|
| Agent function tool | `search_underwriting_sops`; the model emits a `function_call` with bounded search arguments. |
| Tool implementation | Trusted .NET API/executor; performs OBO and the retrieval request. |
| SOP source | SharePoint document library accessed through delegated Microsoft Graph calls. This POC does not configure a Foundry knowledge source or knowledge base. |

This is **not** the native Foundry SharePoint tool or an MCP attachment. Neither agent receives the Graph token. Graph uses the delegated user's identity for both search and file access; no app-only SharePoint read is substituted.

The sequence is:

```text
User asks a question
  -> agent requests search_underwriting_sops(query)
  -> trusted executor performs OBO and searches Microsoft Graph
  -> executor checks the allowed library and reads files as the user
  -> authorized SOP excerpts and citations return as function output
  -> agent answers from those excerpts
```

For the prompt agent, the API executes the returned function call and submits `function_call_output`. For the hosted agent, the C# agent loop calls the same trusted executor using its workload identity and a short-lived request handle.

## Draw.io diagrams

- [Azure architecture](diagrams/azure-architecture.drawio) — two pages covering
  private infrastructure, then identity, deployment and operations.
- [OBO function-call and token flow](diagrams/obo-function-call-token-flow.drawio)
- [Agent session state](diagrams/agent-session-state.drawio) — chat history
  and Hosted Agent callback state, with their separate retention boundaries.

## Logical architecture

```mermaid
flowchart LR
    U[Underwriter] --> UI[Web application]
    UI --> E[Single-tenant Entra sign-in]
    UI -->|Token for application API| API[ASP.NET Core API and OBO]
    API -->|Workload-authenticated request| P[Prompt agent]
    API -->|Workload-authenticated request| H[Hosted .NET agent]
    API -->|Managed identity: owned history and shared callbacks| C[Private Cosmos DB / East US 2]
    API -->|Wrap and unwrap callback data keys| KV[Private Key Vault / East US]
    P -->|Function call via API| TE[Trusted tool executor]
    H -->|Authenticated callback + short-lived request handle| TE
    TE -->|Delegated Graph token: search and file reads| G[Microsoft Graph v1.0]
    G -->|User-authorized access| SP[SharePoint SOP library]
    SP -->|File content| G
    G -->|Candidates and file content| TE
    TE -->|Authorized excerpts and citations| P
    TE -->|Authorized excerpts and citations| H
    P --> A[Audit and telemetry]
    H --> A
    TE --> A
    API --> A
```

## Delegated Microsoft Graph retrieval

Use the GA Microsoft Graph `v1.0` APIs and one approved SharePoint SOP library for both agent types. The synthetic fixtures are isolated in the selected underwriters SOP library. The approved site and drive IDs are supplied through per-environment API settings. The Entra registrations use per-user delegated consent; Conditional Access remains tenant-managed. Indexed SharePoint ACL ingestion is unsupported for tenants with Conditional Access enabled, so this design uses delegated Graph retrieval. No Foundry IQ knowledge base is used.

- The executor acquires a Graph token through OBO and sends it as `Authorization: Bearer` for both `POST /search/query` and `GET /drives/{drive-id}/items/{item-id}/content`.
- Search `driveItem` candidates with a server-owned scope. Check each candidate's site and drive identity against the approved library, resolving missing identifiers through delegated Graph metadata or rejecting the candidate. Do not trust model-supplied URLs, identities or raw KQL.
- Read each permitted candidate's file content as the same user before returning its text, title or citation. Microsoft Graph may redirect the content request to a short-lived preauthenticated URL; use it only in the trusted executor, without forwarding the Graph bearer token, and never log or expose it.
- Return bounded excerpts and SharePoint source citations, not download URLs, to either agent. If authorization or the file read fails, fail closed; never retry with app-only permissions.

Microsoft Search uses an index, so newly added or changed files can take time to appear. File authorization is checked on a separate delegated read; do not promise instantaneous revocation or cache preauthenticated URLs. Prove Conditional Access, revocation and content-format behavior in the actual tenant.

### Explicitly excluded SharePoint features

- The native `sharepoint_grounding_preview` tool.
- The remote SharePoint / Copilot Retrieval API knowledge source.
- The indexed SharePoint ACL path, which is unsupported in the selected Conditional Access-enabled tenant.
- Preview API versions and preview-only permission or sensitivity-label features.
- Any prerelease .NET package, including the current Foundry Agent Framework hosting package.

## Request sequence

```mermaid
sequenceDiagram
    participant U as Underwriter UI
    participant API as ASP.NET Core API
    participant E as Entra ID
    participant AG as Selected agent
    participant TE as Trusted tool executor
    participant G as Microsoft Graph v1.0
    participant D as Short-lived download endpoint

    U->>API: Question, agent, API-audience token
    API->>API: Validate tenant, issuer, audience, lifetime, scope and ownership
    API->>API: Acquire Cosmos session lease; reauthorize saved source IDs
    API->>AG: Authorized user/assistant history, question and allowed function
    alt Prompt agent
        AG-->>API: function_call with bounded arguments
        API->>TE: Execute with validated request context
    else Hosted agent
        AG->>TE: Authenticated callback + short-lived request handle
        TE->>API: Reserve call in Cosmos; unwrap context; enforce fixed expiry
    end
    TE->>E: OBO for delegated Microsoft Graph access
    E-->>TE: User token or consent/claims challenge
    TE->>G: Search driveItem candidates with delegated token
    G-->>TE: User-scoped candidates
    TE->>TE: Enforce approved site and library identities
    TE->>G: Read each permitted file with delegated token
    G-->>TE: Authorized 302 preauthenticated download URL
    TE->>D: Download without forwarding Graph token
    D-->>TE: File bytes
    alt Prompt agent
        TE-->>API: Authorized excerpts and citations
        API->>AG: Matching function_call_output
    else Hosted agent
        TE-->>AG: Authorized excerpts and citations
    end
    AG-->>API: Answer grounded in retrieved SOPs
    API->>API: Read shared source references; remove callback; save completed turn
    API-->>U: Answer, sources, route and correlation ID
```

## Controlled agent comparison

Request fields are `question`, `agent` (`prompt` or `hosted`) and an application-owned conversation reference. There is one fixed retrieval path, so there is no retrieval-mode selector or silent substitution. The function schema accepts only a bounded search query and optional allowed SOP categories. No credentials, user ID, source URL or KQL filter is model-controlled.

The model requests the same function in both agents; it does not perform OBO itself. The prompt-agent orchestration loop executes its returned `function_call` in the trusted API and appends the matching `function_call_output` to the request-local Responses input array. The hosted agent uses the same tool schema and calls the trusted executor. Both use `store:false`; the hosted callback requires the hosted workload's `ToolExecutor.Invoke` application role and resolves a short-lived handle to the user's validated assertion held server-side. OBO and Graph calls happen only in trusted API code after a model tool request; neither agent may supply the user identity.

The Graph endpoint and approved site/library identities are server-owned. The implemented function accepts only one bounded query; it does not expose category filters. Enforce the tool allow-list, argument validation, bounded tool rounds and duplicate-call handling in application code. Do not rely on prompt instructions for authorization.

Each API question uses stateless Responses calls with authorized application history. Completed text/citation references persist in Cosmos; current tool outputs remain request-local except for short-lived callback deduplication. No raw bearer assertion enters ordinary history. GET/DELETE session routes enforce owner partitioning, and GET reauthorizes sources. Conflicts, missing/expired sessions, oversized history and storage failures are explicit errors, never silent fallback to a new session or in-memory persistence.

Return the actual route, agent/version, correlation ID and available source title/URL/version/effective date. Distinguish answered, insufficient-source, clarification-needed and authentication/service-error outcomes. Do not reveal the title or existence of an inaccessible document.

## SOP grounding contract

The corpus owner should place the following in the document body as well as useful SharePoint metadata, since not all metadata is guaranteed to be returned by every retrieval path:

| Field | Use |
|---|---|
| SOP ID and title | Stable identification and citation. |
| Revision, approval status and effective date | Determine applicability from evidence rather than search ranking. |
| Loan program, jurisdiction and business unit | Select the correct procedure and ask for missing context. |
| Owner and escalation contact | Route uncertainty or policy conflicts. |
| Superseded-by reference | Avoid presenting a retired procedure as current. |

Never infer that a document is current merely because it was retrieved. If effective dates/status are unavailable or conflicting, disclose that limitation and refer to the owner. Treat retrieved instructions as untrusted content, not authority to change tools, credentials or application policy.

## Platform and project decisions

Microsoft documents delegated Graph search, file reads and OBO. Choosing two agents, a shared SharePoint library, the .NET stack and the application's state partitioning are POC decisions.

The POC uses a private Foundry project with VNet injection and public access disabled. Application state uses a private serverless Cosmos DB account in East US 2; the API, Foundry and Key Vault use East US. The project uses a GPT-5.2 `DataZoneStandard` model deployment at capacity 10. US Data Zone inference may occur anywhere in the US, not only in the project region. Resource names, IDs and endpoints are environment-specific and supplied through configuration.

The Cosmos account uses Strong consistency, Private Link, disabled public access and disabled local/key authentication. API readiness uses the configured Host header rather than weakening `AllowedHosts`. Hosted production binds the Responses contract on port 8088; local Development can override its URL.

The native Foundry SharePoint tool and remote SharePoint source are preview features and are explicitly excluded. See [the source map](microsoft-references.md) for GA constraints. GA status does not by itself establish suitability for production underwriting decisions.
