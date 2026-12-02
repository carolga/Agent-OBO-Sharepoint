# Microsoft References and Applicability

Platform availability, model lifecycle and package status can change. Recheck the linked Microsoft documentation and target-region availability before deployment.

## GA features used by the plan

| Reference | What it establishes | POC implication |
|---|---|---|
| [Foundry hosted agents](https://learn.microsoft.com/azure/foundry/agents/concepts/hosted-agents) | Foundry hosted-agent service is GA; describes container contract, identities, endpoint, sessions, Responses protocol and operations. | Hosted agent is in scope. Use only a stable protocol/API surface and stable packages. |
| [Foundry Hosted Agents / Agent Framework integration](https://learn.microsoft.com/agent-framework/hosting/foundry-hosted-agent) | States the hosted service is GA but the .NET `Microsoft.Agents.AI.Foundry.Hosting` package is installed with `--prerelease`. | Do not use this prerelease package; implement the documented stable hosted Responses contract with ASP.NET Core, or defer until a stable package is available. |
| [Foundry function calling](https://learn.microsoft.com/azure/foundry/agents/how-to/tools/function-calling) | Model requests a function; the application runs it and returns a matching `function_call_output`. | Implement the same allow-listed function loop for the prompt agent and hosted agent; OBO occurs in trusted executor code. |
| [Entra OBO flow](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-on-behalf-of-flow) | Confidential middle tier exchanges a user assertion for a downstream delegated token, subject to audience, permissions, consent and policy. | Application code performs OBO after a validated function request; model and hosted code never receive tokens. |
| [Microsoft Graph Search API overview](https://learn.microsoft.com/graph/api/resources/search-api-overview?view=graph-rest-1.0) | Delegated search runs as the signed-in user, applies item access control, and documents `Files.Read.All` as a supported scope for `driveItem` search. | Search for candidates with the OBO user token; enforce the approved library scope in trusted code. |
| [Search SharePoint files with Microsoft Graph](https://learn.microsoft.com/graph/search-concept-files) | Documents `driveItem` search and example site/drive identifiers in results. | Verify candidate site and library identities before exposing results; resolve missing metadata or reject the candidate. |
| [Download driveItem content](https://learn.microsoft.com/graph/api/driveitem-get-content?view=graph-rest-1.0) | Graph `v1.0` reads files with delegated permissions and returns a redirect to a short-lived preauthenticated download URL. | Read each candidate as the user; never forward the Graph token, log the download URL or use it as a citation. |
| [Claims challenges](https://learn.microsoft.com/entra/identity-platform/claims-challenge) | Explains Conditional Access and Continuous Access Evaluation claims challenges, interactive claims requests and client capabilities. | Support applicable claims challenges and reauthentication; do not bypass tenant policies. |
| [Hosted agent runtime contract](https://learn.microsoft.com/azure/foundry/agents/concepts/hosted-agent-contract) | Documented hosted HTTP protocol contract, health endpoints, port and runtime request context. | Provides the contract for a minimal stable ASP.NET Core adapter; verify the exact supported endpoint/protocol version. |
| [Agent Service regions, models and tools](https://learn.microsoft.com/azure/foundry/agents/concepts/limits-quotas-regions) | Lists supported regions and model/tool compatibility. | East US supports agents, Responses and function tools; validate the selected model and hosted runtime before deployment. |
| [Model deployment types](https://learn.microsoft.com/azure/foundry/foundry-models/concepts/deployment-types) | Processing geography depends on deployment type; US Data Zone processing can occur anywhere in the US. | Use the selected US Data Zone boundary rather than assuming processing stays in the East US project region. |
| [Model retirement schedule](https://learn.microsoft.com/azure/foundry/openai/concepts/model-retirement-schedule) | Lists model lifecycle and retirement dates. | GPT-5.2 `2025-12-11` is GA and currently scheduled to retire June 8, 2027; reassess before a longer-lived rollout. |
| [Model quotas](https://learn.microsoft.com/azure/foundry/openai/quotas-limits) | Describes model quota pools and rate limits. | Recheck the selected model's US Data Zone quota and capacity before deployment; quota is not a spending limit. |
| [Agent Service pricing](https://azure.microsoft.com/pricing/details/foundry-agent-service/) | Model consumption and hosted-agent compute can incur charges. | Estimate costs and obtain approval before provisioning or running agents. |
| [Azure Retail Prices API](https://learn.microsoft.com/rest/api/cost-management/retail-prices/azure-retail-prices) | Provides public retail rates by region and meter. | Use current public rates only as estimates; validate subscription pricing and include hosted compute and infrastructure costs. |
| [SharePoint service description](https://learn.microsoft.com/office365/servicedescriptions/sharepoint-online-service-description/sharepoint-online-service-description) | Organization users need a license that includes SharePoint. | Verify and approve licensing for both test users before assigning access. |

## Microsoft-recommended patterns called out in this design

These are recommendations or documented identity patterns from Microsoft sources above; they are distinct from the POC's specific architecture and deployment choices.

| Microsoft guidance | How this POC applies it |
|---|---|
| Microsoft recommends authorization code with PKCE for SPAs rather than implicit token issuance. | The browser registration uses SPA redirect configuration, and the planned client uses authorization code + PKCE. The registration alone does not implement PKCE. |
| Microsoft recommends certificate credentials over client secrets for production confidential clients. | The API uses a Key Vault certificate for its hosted OBO credential; the separate non-exportable certificate remains local-development-only. |
| Microsoft documents OBO for a confidential middle tier that calls a downstream API on behalf of a user. | The API performs Graph OBO only after validating the user's API token and a bounded function request. Tokens are never passed to the model. |
| Microsoft documents claims challenges as the way a client handles applicable Conditional Access or Continuous Access Evaluation requirements. | The API/browser preserves applicable challenges for interactive handling; the POC does not change or bypass Conditional Access. |

Using a delegated Graph token, enforcing a fixed library, requiring fresh content reads, using `store:false` and selecting an app-owned Cosmos schema/retention are POC architecture decisions, not blanket Microsoft recommendations.

## Microsoft-documented delegation and state alternatives

| Reference | Documented pattern and this POC's choice |
|---|---|
| [Foundry OBO guidance](https://learn.microsoft.com/azure/foundry/agents/how-to/use-on-behalf-of-flow) | Documents managed delegation through a toolbox and an explicit alternative where the backend calls the downstream API and returns data. This POC follows that backend alternative so agents never receive user tokens. |
| [Configure user delegation](https://learn.microsoft.com/azure/foundry/agents/how-to/configure-user-delegation) | Custom MCP `AgentOnBehalfOfUser` with AgentBlueprint is preview. Do not infer that every managed-delegation mechanism is preview; this particular surface is excluded. |
| [Standard Agent Setup](https://learn.microsoft.com/azure/foundry/agents/concepts/standard-agent-setup) | Cosmos is an official customer-managed Foundry storage option. This change instead uses a separate application database; it does not replace the current Foundry project/setup. |
| [Hosted agent state store](https://learn.microsoft.com/azure/foundry/agents/concepts/agent-state-store) | Optional hosted-agent durable state is populated by agent/framework writes; it does not automatically persist this API's history or callback map. |
| [Responses API](https://learn.microsoft.com/azure/foundry/openai/how-to/responses) | Documents `store:false`, manual input-array chaining and encrypted reasoning. Persisting sanitized completed turns in our application is compatible with stateless model requests. |
| [Agent FAQ](https://learn.microsoft.com/azure/foundry/agents/faq) | Distinguishes Basic Microsoft-managed storage from Standard customer-managed storage. `store:false` is not a statement that all platform telemetry has zero retention. |
| [Cosmos consistency](https://learn.microsoft.com/azure/cosmos-db/consistency-levels) | Strong reads return the latest committed version. Chosen here to preserve callback-source/history correctness across independent API replica clients, rather than relying on client-local session tokens. |
| [Cosmos TTL](https://learn.microsoft.com/azure/cosmos-db/nosql/time-to-live) | Container/item TTL provides eventual cleanup. Application expiry checks remain mandatory for the two-minute credential lifetime. |

The 24-hour idle history, eight-turn limit, two-minute encrypted callback context and two-replica target are specific POC choices. They are not Microsoft-prescribed retention periods or a claim that Cosmos alone makes OBO secure.

## Preview features explicitly excluded

These Microsoft features are not used in the POC:

- [Native Foundry SharePoint tool](https://learn.microsoft.com/azure/foundry/agents/how-to/tools/sharepoint): `sharepoint_grounding_preview`.
- [Remote SharePoint knowledge source](https://learn.microsoft.com/azure/search/agentic-knowledge-source-how-to-sharepoint-remote): Copilot Retrieval API-backed preview.
- Preview-only Microsoft Purview sensitivity-label enforcement for indexed documents.
- Any API operation that requires a preview version, and any prerelease NuGet package.

References may explain why a feature is excluded; mentioning it does not put it in scope.

## Important GA constraints

- Microsoft's [SharePoint ACL ingestion documentation](https://learn.microsoft.com/azure/search/search-indexer-sharepoint-access-control-lists#limitations) states that tenants with Conditional Access enabled are unsupported for that indexed path. This POC uses delegated Graph retrieval and does not change or bypass Conditional Access.
- Graph delegated access is limited by the user's permissions, but `Files.Read.All` can cover more than the chosen library. Enforce the application's approved site/library scope separately.
- Microsoft Search discovery is index-backed and can lag. A separate delegated file read is required before exposing results; test permission changes without promising instantaneous propagation.
- The Foundry hosting integration package can remain prerelease even when the hosted service is GA. The POC uses only stable APIs and packages.

## Distinguish requirements from design choices

| Classification | Examples |
|---|---|
| Microsoft-documented GA facts | Hosted-agent service GA; Graph `v1.0` delegated search and file reads; OBO token exchange and claims challenges; indexed SharePoint ACL limitations. |
| POC configuration | Single-tenant Entra, .NET 10 / C#, one prompt agent plus one hosted agent, read-only underwriting SOP assistance, no preview features, delegated Graph instead of indexed SharePoint. |
| POC architecture decisions | Both agents use the same `search_underwriting_sops` function; prompt loop executes it in the API; hosted loop calls a trusted executor with an opaque request handle; API performs OBO and Graph retrieval. |
