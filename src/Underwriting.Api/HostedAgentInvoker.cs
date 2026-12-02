using System.Net;
using System.Text.Json;
using Underwriting.Contracts;

namespace Underwriting.Api;

public sealed class HostedAgentInvoker(
    IFoundryAgentClient foundry,
    HostedToolRequestStore requestStore,
    ILogger<HostedAgentInvoker> logger)
{
    public async Task<AgentChatResult> RunAsync(
        IReadOnlyList<AgentMessage> messages,
        string userAssertion,
        string tenantId,
        string userId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var input = AgentConversation.ToInput(messages);
        var handle = await requestStore.CreateAsync(new HostedToolContext(
            userAssertion, tenantId, userId, correlationId), cancellationToken);
        var succeeded = false;
        try
        {
            using var response = await foundry.InvokeHostedAgentAsync(input, handle, cancellationToken);
            var answer = AgentConversation.ReadAnswer(response.RootElement);
            if (string.IsNullOrWhiteSpace(answer))
                throw new FoundryServiceException(HttpStatusCode.BadGateway,
                    "The hosted agent returned no completed answer.");
            var (sources, completedToolCalls) = await requestStore.GetOutcomeAsync(handle, cancellationToken);
            succeeded = true;
            logger.LogInformation(
                "Hosted agent response completed for correlation {CorrelationId}; sourceCount {SourceCount}.",
                correlationId, sources.Count);
            var calls = ModelUsage.ReadHostedResponse(response.RootElement) ??
                [ModelUsage.ReadResponse(response.RootElement) with
                {
                    InputTokens = null, CachedInputTokens = null, OutputTokens = null
                }];
            return new AgentChatResult(answer, sources, CompletedToolCalls: completedToolCalls,
                ModelCalls: calls);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await requestStore.RemoveAsync(handle, cleanup.Token);
            }
            catch (Exception exception) when (
                exception is StateStoreException or OperationCanceledException)
            {
                logger.LogWarning("Callback context cleanup failed; expiry still applies: {ErrorType}.",
                    exception.GetType().Name);
                if (succeeded)
                    throw new StateStoreException(503, "The callback could not be finalized. Reload the session before retrying.");
            }
        }
    }
}
