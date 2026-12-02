using Underwriting.Contracts;

namespace Underwriting.Api;

public sealed record ChatSessionView(
    string SessionId, string Agent, long ExpiresAt, IReadOnlyList<SavedTurn> Turns,
    ConversationCost ConversationCost);

public sealed class SessionChatService(
    ChatSessionStore sessions, PromptAgentRunner prompt, HostedAgentInvoker hosted,
    ISopSearchTool sopTool, ILogger<SessionChatService> logger)
{
    public async Task<AgentChatResult> RunAsync(
        string agent, AgentChatRequest request, string assertion,
        string tenant, string user, string correlationId, CancellationToken cancellationToken)
    {
        _ = AgentConversation.ToInput([new AgentMessage("user", request.Question)]);
        var lease = await sessions.BeginAsync(tenant, user, agent, request.SessionId, cancellationToken);
        logger.LogInformation(
            "Agent chat started for correlation {CorrelationId}; agent {Agent}; resumed {Resumed}.",
            correlationId, agent, request.SessionId is not null);
        var saved = false;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        operation.CancelAfter(TimeSpan.FromSeconds(110));
        try
        {
            await VerifyHistoryAsync(lease.Session, assertion, correlationId, operation.Token);
            var messages = lease.Session.Turns.SelectMany(turn => new[]
            {
                new AgentMessage("user", turn.Question),
                new AgentMessage("assistant", turn.Answer)
            }).Append(new AgentMessage("user", request.Question)).ToArray();
            var result = agent == "prompt"
                ? await prompt.RunAsync(messages, assertion, operation.Token, correlationId)
                : await hosted.RunAsync(messages, assertion, tenant, user, correlationId, operation.Token);
            result = result with { Cost = ModelCostEstimator.Estimate(result.ModelCalls) };
            var createdAt = await sessions.CompleteAsync(lease, request.Question, result, operation.Token);
            saved = true;
            logger.LogInformation(
                "Agent chat completed for correlation {CorrelationId}; agent {Agent}; sourceCount {SourceCount}.",
                correlationId, agent, result.Sources.Count);
            return result with
            {
                SessionId = lease.Session.Id,
                CreatedAt = createdAt,
                ConversationCost = ModelCostEstimator.Summarize(
                    lease.Session.Turns.Select(turn =>
                        ModelCostEstimator.RestoreBreakdown(turn.Cost, turn.ModelCalls)).Append(result.Cost))
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                "Agent chat failed for correlation {CorrelationId}; agent {Agent}; errorType {ErrorType}.",
                correlationId, agent, exception.GetType().Name);
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Agent chat timed out for correlation {CorrelationId}; agent {Agent}.",
                correlationId, agent);
            throw new StateStoreException(504, "The agent request timed out. Reload the session before retrying.");
        }
        finally
        {
            if (!saved)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await sessions.ReleaseAsync(lease, cleanup.Token);
                }
                catch (Exception exception) when (
                    exception is StateStoreException or OperationCanceledException)
                {
                    logger.LogWarning("The failed chat request's session lock could not be released: {ErrorType}.",
                        exception.GetType().Name);
                }
            }
        }
    }

    public async Task<ChatSessionView> GetAsync(
        string tenant, string user, string agent, string id, string assertion,
        string correlationId, CancellationToken cancellationToken)
    {
        var session = await sessions.GetAsync(tenant, user, agent, id, cancellationToken);
        await VerifyHistoryAsync(session, assertion, correlationId, cancellationToken);
        var turns = session.Turns.Select(turn => turn with
        {
            Cost = ModelCostEstimator.RestoreBreakdown(turn.Cost, turn.ModelCalls)
        }).ToArray();
        return new ChatSessionView(session.Id, session.Agent, session.ExpiresAt, turns,
            ModelCostEstimator.Summarize(turns.Select(turn => turn.Cost)));
    }

    private Task VerifyHistoryAsync(
        ChatSessionDocument session, string assertion, string correlationId, CancellationToken cancellationToken) =>
        sopTool.VerifyAccessAsync(session.Turns.SelectMany(turn => turn.Sources)
            .Select(source => source.ItemId).Distinct(StringComparer.Ordinal).ToArray(),
            assertion, cancellationToken, correlationId);
}
