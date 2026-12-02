# Entra OBO Agent POC: SharePoint SOPs

This teaching POC compares two Microsoft Foundry agents answering questions
about **synthetic home-loan underwriting SOPs** in SharePoint. Both agents use
the signed-in user's delegated Microsoft Graph access: a user who cannot read
an SOP should not receive its content or citation from the agent. The POC is
read-only assistance, not loan approval, applicant scoring, or a substitute
for an organization's policy owner.

**Start here:** Read [how the agents use a function tool and OBO](#3-how-the-agents-use-a-function-tool-and-obo),
then [find the implementation](#6-poc-source-map). To try the agents, use the
[example questions](#2-what-you-can-try) and follow
[Azure deployment and access steps](#8-deploy-and-run-in-azure). For the full
private-environment sequence, see the
[implementation and deployment plan](docs/implementation-plan.md#deployment-order)
and [Bicep stages](infra/bicep/README.md#staged-deployment).

## 1. What this POC demonstrates

- One ordinary **Prompt Agent** and one **C# Hosted Agent**, with the same
  instructions, `search_underwriting_sops` function schema, and trusted
  retrieval API.
- Entra on-behalf-of (OBO) token exchange: the API reads SharePoint through
  Graph as the signed-in user, not as the agent.
- An application-enforced site/library boundary in addition to the user's
  SharePoint permissions. Agents receive excerpts and citations, never
  bearer tokens or private keys.
- Application-owned conversation state with access rechecked when saved
  sources are resumed. See [architecture](docs/architecture.md) for the
  security and retention design.

## 2. What you can try

Sign in to the browser UI, choose **Prompt** or **Hosted**, and ask, for
example, "What does the approved SOP say about gift funds?" Inspect the
citations and compare answers for two approved users with different access
to the synthetic SOPs. Resume a saved conversation to see how source access
is rechecked. Follow the [Entra setup validation steps](docs/entra-registration-and-consent-guide.md#4-review-conditional-access-and-validate)
before interpreting a missing result as access denial: Graph search indexing
can lag.

Try these questions against both agents:

- "Find the approved SOP for verifying self-employment income for a home loan."
- "What documentation does the current SOP require for gift funds?"
- "Where is the procedure for escalating an underwriting exception?"
- "Which SOP applies to a condominium review for this loan program?"

## 3. How the agents use a function tool and OBO

```text
Underwriter -> browser --API access token--> trusted ASP.NET Core API
  Prompt path: API -> Prompt Agent -> function_call -> API executor
  Hosted path: API -> Hosted Agent -> function_call -> protected API callback
              (workload identity + short-lived handle) -> API executor

  Both paths: API executor --user assertion + API certificate--> MSAL OBO
              -> delegated Graph token -> search AND read SharePoint files
              -> authorized excerpts/citations -> function_call_output
              -> agent answer -> browser
```

The following sequence shows where the two agent paths differ and where they
share the API-owned OBO and retrieval path:

```mermaid
sequenceDiagram
    actor User as Underwriter
    participant UI as Browser
    participant API as Trusted API
    participant Prompt as Prompt Agent
    participant Hosted as Hosted Agent
    participant Entra as Microsoft Entra ID
    participant Graph as Microsoft Graph
    participant SP as SharePoint

    User->>UI: Sign in and ask a question
    UI->>Entra: Sign in with authorization code and PKCE
    Entra-->>UI: Access token for the API
    UI->>API: Question and API access token
    Note over API: Validate token, caller, and approved user
    alt Prompt Agent
        API->>Prompt: Request a response
        Prompt-->>API: function_call: search_underwriting_sops
        Note over API: Validate and execute the function call
    else Hosted Agent
        Note over API: Protect the user assertion and create a short-lived handle
        API->>Hosted: Invoke with handle, without the user token
        Hosted->>API: Tool callback with workload token and handle
        Note over API: Validate callback and execute the function call
    end
    API->>Entra: OBO exchange using user assertion and API certificate
    Entra-->>API: Delegated Graph token
    API->>Graph: Search for candidates as the user
    Graph->>SP: Find user-accessible items
    SP-->>Graph: Search candidates
    Graph-->>API: Candidate results
    Note over API: Check the approved site and drive
    API->>Graph: Read selected files as the user
    Graph->>SP: Request permitted content
    SP-->>Graph: Permitted content
    Graph-->>API: File content
    Note over API: Prepare authorized excerpts and citations
    alt Prompt Agent
        API->>Prompt: function_call_output
        Prompt-->>API: Answer
    else Hosted Agent
        API-->>Hosted: Tool output
        Hosted->>Hosted: Submit function_call_output to model
        Hosted-->>API: Answer
    end
    API-->>UI: Answer and citations
    UI-->>User: Display response
```

The browser signs the user in with Entra and sends an **access token intended
for the API**. The API validates the token's tenant, audience, scope, caller,
and approved user. A model can *request* the `search_underwriting_sops`
function, but it does not execute the function or perform OBO.

- **Prompt Agent:** Foundry runs the Prompt Agent. When its response contains
  a function call, `PromptAgentRunner` in the API validates the call and
  arguments, runs `UserSopTool`, and sends `function_call_output` back to
  Foundry for the answer.
- **Hosted Agent:** The C# runtime runs its own function-call loop. It calls
  the API's protected `/api/tools/search` endpoint using its workload
  identity, the `ToolExecutor.Invoke` role, and a short-lived request handle.
  The API keeps the validated user's assertion in protected callback state;
  the hosted runtime receives the handle, **not the assertion or Graph token**.
  The API returns authorized tool output to the hosted runtime to finish
  the answer.

In **both** cases, the *same API-owned executor* uses MSAL.NET
`AcquireTokenOnBehalfOf` with the user's assertion and the API's certificate
to obtain a **delegated** Graph token. Graph searches for candidates and
reads selected files as that user; trusted code restricts results to the
configured site and drive and returns only authorized excerpts and citations.
Consent, SharePoint access, and Conditional Access still apply. The hosted
agent's application identity authorizes its callback to the API; it is **not**
an app-only Graph identity or a replacement for the user's OBO flow.

The platform documentation behind this path is
[Entra OBO](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-on-behalf-of-flow),
[MSAL.NET OBO](https://learn.microsoft.com/entra/msal/dotnet/acquiring-tokens/web-apps-apis/on-behalf-of-flow),
[Graph Search v1.0](https://learn.microsoft.com/graph/api/search-query?view=graph-rest-1.0),
and [Graph file reads v1.0](https://learn.microsoft.com/graph/api/driveitem-get-content?view=graph-rest-1.0).
See the [GA OBO reference list](docs/entra-registration-and-consent-guide.md#microsoft-learn-references-for-the-ga-obo-path)
for SPA auth, scopes, certificates, consent, claims challenges, and role
assignments. This design does **not** use a native Foundry SharePoint tool,
Foundry knowledge source, or Graph application permission for file access.

## 4. How the two agents differ

| | Prompt Agent | Hosted Agent |
|---|---|---|
| Agent definition | `agent.json` plus embedded shared instructions and tool schema, published as a Foundry version | C# runtime deployed as a Foundry Hosted Agent |
| Function-call loop | API invokes the Foundry Prompt Agent and executes returned calls | Hosted C# runtime invokes the model and calls back to the API |
| User-delegated retrieval | API-owned `UserSopTool` | The **same** API-owned `UserSopTool`, via the protected callback |

Both use the same search contract. Changing the Markdown instructions or
schema in source does not update a deployed agent until that agent is
republished. See [agent configuration ownership](docs/architecture.md#agent-layout-and-configuration-ownership).

## 5. Azure infrastructure at a glance

| Component | Purpose |
|---|---|
| Foundry project, model deployment, Prompt and Hosted Agents | Agent inference and function-call orchestration |
| Internal Container Apps environment | Hosts the browser UI and ASP.NET Core API on a private network |
| Entra registrations and identities | Browser-to-API delegated scope, API OBO credential, hosted callback role, and Azure workload access |
| Premium Azure Container Registry | Stores the API and UI container images |
| Key Vault | Stores the API OBO certificate and a **separate** callback encryption key |
| Cosmos DB | Stores bounded application chat history and short-lived callback coordination |
| VNet, private endpoints/DNS, Bastion and jump VM | Private service access, image-push path, and test access |
| SharePoint library | Holds approved SOPs and enforces each user's document access |

The Bicep templates stage these resources, but reference an **existing**
Premium registry and RBAC-enabled Key Vault. Bicep does not publish the
agents or configure every Entra grant. See the
[Azure architecture diagram](docs/diagrams/azure-architecture.drawio) and
[infrastructure guide](infra/bicep/README.md).

## 6. POC source map

| Path | What to look for |
|---|---|
| `src\Underwriting.Web` | Browser sign-in, agent selection, chat and activity UI |
| `src\Underwriting.Api` | Token validation, Prompt Agent loop, hosted callback, OBO/Graph retrieval, sessions and state |
| `src\Underwriting.Contracts\AgentAssets` | Shared agent instructions (`.md`) and function-tool schema (`.json`), embedded by the contracts project |
| `src\Underwriting.PromptAgent.Publisher` | C# publisher and `agent.json` manifest for the ordinary Prompt Agent |
| `src\Underwriting.HostedAgent` | C# Hosted Agent runtime and its function-call loop |
| `infra\bicep` | Private Bicep templates, deployment safeguards and helpers |
| `infra\terraform` | Unvalidated alternative for a **separate** environment; not the live POC deployment path |
| `fixtures\synthetic-sops` | Synthetic SOP test documents |
| `tests\Underwriting.UnitTests` | .NET behavior tests, including simulated agent responses |
| `src\Underwriting.Web\src\*.test.js` | Browser-side tests |
| `docs` | Architecture, identity, session state, deployment order and Microsoft references |
| `azure.yaml` | Root azd service definition for the Hosted Agent |
| `.github\workflows` | CI checks; no Azure deployment |

## 7. Prerequisites

**For local tests only:** .NET 10 SDK and Node.js 22. These tests use
simulated services and need no Azure credentials.

**For a working POC:** an authorized Entra tenant with the API and SPA app
registrations, approved delegated consent for the two test users, their
SharePoint permissions and library IDs, a usable API OBO certificate,
a reachable Foundry project/model and deployed agents, API/UI images and
private Azure connectivity. Chat also needs Cosmos DB and the Key Vault
callback key. Provisioning needs subscription/RBAC and Entra approvals,
model quota, Azure CLI/Bicep, azd, image tooling and budget review.
Subscription ownership alone does not grant tenant consent. See the
[Entra registration and consent guide](docs/entra-registration-and-consent-guide.md)
and [deployment order](docs/implementation-plan.md#deployment-order).

Configuration is split: Bicep takes explicit parameters for the API and
infrastructure; UI values are supplied as image build arguments; and azd
uses `.azure` for the Hosted Agent. An ignored root `.env` is a local
reference **not automatically loaded** by these tools. Treat SharePoint
site and drive values as environment-specific and verify them before use.

## 8. Deploy and run in Azure

1. Follow the [deployment order](docs/implementation-plan.md#deployment-order)
   and [Entra registration and consent guide](docs/entra-registration-and-consent-guide.md).
   Deploy the private infrastructure, API and UI in stages using the
   [Bicep guide](infra/bicep/README.md#staged-deployment).
2. Publish the Prompt Agent and Hosted Agent separately from Bicep as
   described in the [deployment plan](docs/implementation-plan.md#deployment-order).
   After the Hosted Agent's identity exists, authorize its callback role.
3. From an approved VNet-connected client, open the deployed private HTTPS
   UI and sign in as an approved test user. Alternatively, use the
   [jump VM through Bastion](infra/bicep/README.md#browser-testing-from-rdp).
   Try both agents with the [example questions](#2-what-you-can-try) and
   validate access for both users.

The UI, API and Foundry endpoints are private. Publishing agents and
accessing the UI require appropriate private connectivity and permissions;
local application hosting is not part of this deployment path. A healthy API
alone does not prove live OBO or document access.

**Optional: run local checks without Azure** from the repository root:

```powershell
dotnet test tests\Underwriting.UnitTests\Underwriting.UnitTests.csproj
Push-Location src\Underwriting.Web
npm ci
npm test
npm run build
Pop-Location
```

## 9. Boundaries and verification

All document examples are synthetic. `Files.Read.All` delegated consent can
cover more than this library, so the trusted API must enforce its own site
and drive restriction. Search discovery is indexed; a missing hit alone
does not prove denial. Recheck user access on file reads and saved-session
resume. A healthy API or agent endpoint does not prove a live OBO exchange.
Validate tenant consent, SharePoint access, and live OBO behavior in the target
environment before relying on the application. Inference estimates are not
Azure invoices; the [architecture](docs/architecture.md#model-usage-and-estimates)
explains the estimate and its limitations.

## 10. Start here and further reading

| Guide | Go there for |
|---|---|
| [Architecture](docs/architecture.md) and [OBO function-call and token flow](docs/diagrams/obo-function-call-token-flow.drawio) | System boundaries, agent paths and design decisions |
| [Agent session state](docs/agent-session-state.md) and [Draw.io diagram](docs/diagrams/agent-session-state.drawio) | Chat history, per-user partitioning, retention and hosted callbacks |
| [OBO identity and authorization architecture](docs/obo-identity-authorization-architecture.md) | Tokens, consent, user and workload identities |
| [Implementation and deployment plan](docs/implementation-plan.md) | Application work and ordered private deployment |
| [Entra registration and consent guide](docs/entra-registration-and-consent-guide.md) | Portal/Graph setup steps and GA OBO references |
| [Private Bicep infrastructure](infra/bicep/README.md) | Bicep stages, networking and deployment safeguards |
| [Microsoft references](docs/microsoft-references.md) | GA/preview distinctions and platform guidance |

## License

This project is licensed under the [MIT License](LICENSE).
