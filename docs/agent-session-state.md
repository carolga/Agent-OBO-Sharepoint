# Agent session state

The POC API owns chat history for both the Prompt and Hosted Agents. It uses
the private Cosmos DB database `underwriting-sessions` for two different kinds
of state: completed chats and short-lived Hosted Agent tool callbacks.
Neither is a Foundry conversation or Foundry's Hosted Agent durable state.

[Open the two-page Draw.io diagram](diagrams/agent-session-state.drawio) ·
[Architecture](architecture.md#cosmos-session-and-callback-design) ·
[OBO function-call and token flow](diagrams/obo-function-call-token-flow.drawio)

## Browser session and activity display

The chat workspace separates agent chat, direct document search and request
activity. Saved turns show the server save time in the browser's locale. The
activity panel keeps at most 12 recent API responses in memory, including HTTP
status, elapsed time, the server correlation ID when available, and completed
retrieval calls for chat. It does not record prompts, document contents,
tokens or request handles, and clears on reload or account switch.

## What is stored, where, and for how long

| Location | Stored data | Retention and access |
|---|---|---|
| Browser `sessionStorage` (chat feature) | One selected session ID per MSAL `homeAccountId` and agent. Transcript and session list are rendered in memory, not persisted as chat history in the browser. MSAL has a separate authentication cache in `sessionStorage`. | Tab-scoped browser state, not the server's 24-hour timer. A missing browser reference does not delete the Cosmos document. |
| Cosmos `sessions` | One document per session: random ID, agent, creation/update/expiry times, lease metadata, and completed turns. Each turn has the question, final answer, timestamp, citation titles/URLs/Graph item IDs, and available model usage and estimated cost. | **24 hours from creation or the last successful turn save.** Listing, resuming, failed turns and lease writes do not extend it. A first request that fails after creating the document can leave an empty session. |
| Cosmos `callbacks` | One document per Hosted Agent invocation: encrypted assertion and context (tenant, user and correlation ID), call IDs, fingerprints and status, and temporary successful tool output and citations. | **Fixed two minutes from context creation**, even on a write or replay. The API attempts deletion when the hosted invocation exits; expiry still applies if cleanup fails. Prompt Agent calls do not use this container. |
| Foundry Responses inputs | The API replays prior user/assistant text and sends the current question. Each function-call loop carries its current-turn outputs in memory; the Prompt path also requests encrypted reasoning for continuation. | Both paths use `store:false` and no Foundry conversation. This does not disable all platform retention or telemetry. |

Saved chat documents do **not** contain bearer or refresh tokens, raw tool
responses, or model reasoning. Final answers may still quote source content;
they are protected by rechecking access before returning or replaying history.
The transient callback document can contain tool excerpts in its cached output;
application-layer envelope encryption applies to the **callback context**, not
the cached output.

## How chat sessions are isolated and resumed

1. **Derive ownership server-side.** The API takes validated Entra `tid`
   (tenant ID) and `oid` (user object ID) from the caller and validates the
   route's agent (`prompt` or `hosted`). The Cosmos `/partitionKey` is
   `HEX(SHA256(UTF8("tid/oid/agent")))`, where the quoted components are the
   actual values. A random GUID identifies the session within that partition.
   The same user has separate Prompt and Hosted partitions, and knowing a
   session ID does not grant access. This is application-enforced isolation,
   not a separate database or Cosmos identity per user.
2. **List metadata; reauthorize content.** The API queries the caller's
   partition for unexpired sessions, newest update first, with continuation
   paging. It returns only ID, agent, update and expiry. The browser lists
   both agent types. Resume and follow-up use the **current** user assertion
   for OBO and read each distinct saved Graph item ID in the configured drive.
   If any required read fails, the API does not return the saved transcript or
   replay it to either agent. Listing does not perform those content reads.
3. **Save only a successful turn.** The API uses a **3-minute lease** backed
   by Cosmos ETags so concurrent turns cannot overwrite each other. The
   **110-second deadline** starts after lease acquisition and covers history
   checks, agent execution and saving. The save must still own the unexpired
   lease. A failed request attempts to release the lease; if cleanup fails,
   the lease still expires. Limits are **8 completed turns**, **2,000
   characters per question**, **8,000 per answer**, and **64,000 total
   question/answer characters**. No silent truncation or rollover.
4. **Distinguish New, Delete and expiry.** New clears the selected browser
   reference so the next question starts a new session. The old session remains
   listable until deleted or expired. Delete removes the owned Cosmos item
   with an ETag check and rejects an active lease. Missing, expired or
   out-of-scope sessions return `404`; contention returns `409`.

All chat routes are under `/api/agents/{agent}`:
`POST /chat` starts or continues, `GET /sessions` lists,
`GET /sessions/{sessionId}` resumes, and `DELETE /sessions/{sessionId}` deletes.

## How Hosted Agent callbacks survive multiple API replicas

1. The invoking API generates a random **32-byte** opaque handle. For
   `callbacks`, both document ID and `/partitionKey` are the SHA-256 hex hash
   of the handle string, **not** the session or user partition. The Hosted
   Agent receives the handle but not the user's assertion or Graph token.
2. The API encrypts the context with a fresh AES-256-GCM key and binds the
   ciphertext to the hashed handle and absolute expiry. A dedicated Key Vault
   RSA-3072 key (`obo-callback-state`) wraps the AES key using RSA-OAEP-256.
   This is separate from the API's Entra OBO certificate.
3. An API replica accepts `POST /api/tools/search` only from a workload
   authorized for `ToolExecutor.Invoke`. It checks the handle, reserves the
   call using an ETag, unwraps the context, and checks expiry again before OBO.
   There are at most **three unique call IDs** per handle. A completed call
   with the same ID and request fingerprint returns the cached output without
   rerunning OBO or Graph; changed arguments, pending calls and failed attempts
   return `409`. Unknown or expired handles return `410`; exceeding the budget
   returns `429`.
4. After the Hosted Agent returns, the invoking API reads completed callbacks
   for citations before saving the chat turn. It attempts to remove the
   callback item on success or failure. If cleanup fails after a successful
   hosted response, the API returns `503` rather than saving that turn.

## Storage, expiry and access controls

- Both containers use `/partitionKey`. The private serverless Cosmos DB
  account uses Strong consistency so a replica reading the callback outcome
  sees completed writes from another replica. Session queries index
  `updatedAt` and `expiresAt`; callbacks do not need content-path indexes.
- Defaults are `86400` seconds for `sessions` and `120` seconds for
  `callbacks`. Cosmos TTL counts from the item's last modification, so the API
  derives an item TTL from the **remaining time** to its absolute `expiresAt`
  on every write. Reads/lists enforce logical expiry independently of eventual
  physical deletion. TTL is not an authorization control or an exact physical
  erasure guarantee.
- Cosmos uses a private endpoint, with public access and account-key
  authentication disabled. The API managed identity has data access scoped
  to the application database and crypto permissions on the dedicated
  callback key. The Hosted Agent identity has neither; it uses the API.
- The private Foundry account has an account-level `Agents` capability host
  for its agent subnet, but the POC project has no project-level capability
  host or customer-owned capability settings. This application's Cosmos
  database is **not** Foundry Standard BYO storage.

## Source map and Microsoft Learn

| Topic | POC implementation | Microsoft documentation |
|---|---|---|
| Session identity, lease and access checks | [ChatSessionStore](../src/Underwriting.Api/ChatSessionStore.cs), [SessionChatService](../src/Underwriting.Api/SessionChatService.cs), [GraphSopRetriever](../src/Underwriting.Api/GraphSopRetriever.cs) | [Cosmos partitioning](https://learn.microsoft.com/azure/cosmos-db/partitioning), [ETag concurrency](https://learn.microsoft.com/azure/cosmos-db/database-transactions-optimistic-concurrency), [Entra OBO](https://learn.microsoft.com/entra/identity-platform/v2-oauth2-on-behalf-of-flow), [Graph file reads](https://learn.microsoft.com/graph/api/driveitem-get-content?view=graph-rest-1.0) |
| Browser and API operations | [Browser UI](../src/Underwriting.Web/src/main.js), [AgentEndpoints](../src/Underwriting.Api/AgentEndpoints.cs), [conversation limits](../src/Underwriting.Contracts/AgentConversation.cs) | [Responses API](https://learn.microsoft.com/azure/foundry/openai/how-to/responses) |
| Callback lifecycle and encryption | [HostedAgentInvoker](../src/Underwriting.Api/HostedAgentInvoker.cs), [HostedToolRequestStore](../src/Underwriting.Api/HostedToolRequestStore.cs), [CallbackContextProtector](../src/Underwriting.Api/CallbackContextProtector.cs) | [Key Vault key operations](https://learn.microsoft.com/azure/key-vault/keys/about-keys-details) |
| Cosmos infrastructure and expiry | [CosmosStateStore](../src/Underwriting.Api/CosmosStateStore.cs), [state.bicep](../infra/bicep/state.bicep), [Bicep guide](../infra/bicep/README.md#application-session-storage) | [Cosmos TTL](https://learn.microsoft.com/azure/cosmos-db/nosql/time-to-live), [consistency levels](https://learn.microsoft.com/azure/cosmos-db/consistency-levels) |
| Foundry storage alternatives | [POC reference notes](microsoft-references.md#microsoft-documented-delegation-and-state-alternatives) | [Capability hosts](https://learn.microsoft.com/azure/foundry/agents/concepts/capability-hosts), [Standard Agent Setup](https://learn.microsoft.com/azure/foundry/agents/concepts/standard-agent-setup), [Hosted Agent durable state](https://learn.microsoft.com/azure/foundry/agents/concepts/agent-state-store) |

The retention periods, partition keys, limits, and choice to own session state
are POC design decisions, not Microsoft defaults or recommendations.
