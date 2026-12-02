using System.Security.Cryptography;
using System.Text;
using Underwriting.Contracts;

namespace Underwriting.Api;

public sealed record SavedSource(string Title, string Url, string ItemId);
public sealed record SavedTurn(
    string Question, string Answer, IReadOnlyList<SavedSource> Sources, long CreatedAt,
    IReadOnlyList<ModelCallUsage>? ModelCalls = null, ModelCostEstimate? Cost = null);

public sealed record ChatSessionDocument : StateDocument
{
    public required string Agent { get; init; }
    public required long CreatedAt { get; init; }
    public required long UpdatedAt { get; init; }
    public IReadOnlyList<SavedTurn> Turns { get; init; } = [];
    public string? LeaseId { get; init; }
    public long LeaseExpiresAt { get; init; }
}

public sealed record ChatSessionLease(ChatSessionDocument Session, string LeaseId);

public sealed class ChatSessionStore(IStateDocumentStore store, TimeProvider clock)
{
    private static readonly TimeSpan LeaseLifetime = TimeSpan.FromMinutes(3);

    public Task<SessionPage> ListAsync(
        string tenant, string user, string agent, string? continuation, CancellationToken cancellationToken)
    {
        Validate(agent, null);
        if (continuation is { Length: > 8192 })
            throw new ArgumentException("The session list continuation is invalid.");
        return store.ListSessionsAsync(Owner(tenant, user, agent), continuation, cancellationToken);
    }

    public async Task<ChatSessionDocument> GetAsync(
        string tenant, string user, string agent, string id, CancellationToken cancellationToken)
    {
        Validate(agent, id);
        return (await store.ReadAsync<ChatSessionDocument>(StateOptions.SessionsContainer,
            id, Owner(tenant, user, agent), cancellationToken))?.Value
            ?? throw new StateStoreException(404, "The session is unavailable or expired.");
    }

    public async Task<ChatSessionLease> BeginAsync(
        string tenant, string user, string agent, string? id, CancellationToken cancellationToken)
    {
        Validate(agent, id);
        var now = clock.GetUtcNow();
        if (id is null)
        {
            id = Guid.NewGuid().ToString("N");
            var document = new ChatSessionDocument
            {
                Id = id,
                PartitionKey = Owner(tenant, user, agent),
                Agent = agent,
                CreatedAt = now.ToUnixTimeSeconds(),
                UpdatedAt = now.ToUnixTimeSeconds(),
                ExpiresAt = now.Add(StateOptions.ChatLifetime).ToUnixTimeSeconds()
            };
            if (!await store.CreateAsync(StateOptions.SessionsContainer, document, cancellationToken))
                throw new StateStoreException(409, "The session could not be created; try again.");
        }

        var item = await store.ReadAsync<ChatSessionDocument>(StateOptions.SessionsContainer,
            id, Owner(tenant, user, agent), cancellationToken)
            ?? throw new StateStoreException(404, "The session is unavailable or expired.");
        if (item.Value.LeaseId is not null && item.Value.LeaseExpiresAt > now.ToUnixTimeSeconds())
            throw new StateStoreException(409, "Another request is using this session. Wait for it to finish.");
        if (item.Value.Turns.Count >= AgentConversation.MaxTurns)
            throw new StateStoreException(409, "This session has reached eight turns. Start a new session.");

        var leaseId = Guid.NewGuid().ToString("N");
        var leased = item.Value with
        {
            LeaseId = leaseId,
            LeaseExpiresAt = now.Add(LeaseLifetime).ToUnixTimeSeconds()
        };
        if (!await store.ReplaceAsync(StateOptions.SessionsContainer, leased, item.ETag, cancellationToken))
            throw new StateStoreException(409, "Another request changed this session. Try again.");
        return new ChatSessionLease(leased, leaseId);
    }

    public async Task<long> CompleteAsync(
        ChatSessionLease lease, string question, AgentChatResult result, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(result.Answer) ||
            result.Answer.Length > AgentConversation.MaxAnswerCharacters ||
            lease.Session.Turns.Sum(turn => turn.Question.Length + turn.Answer.Length) +
            question.Length + result.Answer.Length > AgentConversation.MaxHistoryCharacters)
            throw new StateStoreException(413, "The answer exceeds the saved-session limit. Narrow the question or start a new session.");
        if (result.Sources.Any(source => string.IsNullOrWhiteSpace(source.ItemId)))
            throw new StateStoreException(502, "The answer has a source that cannot be reauthorized for session history.");

        var item = await ReadLeaseAsync(lease, cancellationToken);
        if (item.Value.LeaseExpiresAt <= clock.GetUtcNow().ToUnixTimeSeconds())
            throw new StateStoreException(409, "The session request timed out. Its answer was not saved.");
        var now = clock.GetUtcNow();
        var turn = new SavedTurn(question, result.Answer,
            result.Sources.Select(source => new SavedSource(source.Title, source.Url, source.ItemId!)).ToArray(),
            now.ToUnixTimeSeconds(), result.ModelCalls, result.Cost);
        var updated = item.Value with
        {
            Turns = [.. item.Value.Turns, turn],
            UpdatedAt = now.ToUnixTimeSeconds(),
            ExpiresAt = now.Add(StateOptions.ChatLifetime).ToUnixTimeSeconds(),
            LeaseId = null,
            LeaseExpiresAt = 0
        };
        if (!await store.ReplaceAsync(StateOptions.SessionsContainer, updated, item.ETag, cancellationToken))
            throw new StateStoreException(409, "The session changed before the answer could be saved.");
        return turn.CreatedAt;
    }

    public async Task ReleaseAsync(ChatSessionLease lease, CancellationToken cancellationToken)
    {
        var item = await store.ReadAsync<ChatSessionDocument>(StateOptions.SessionsContainer,
            lease.Session.Id, lease.Session.PartitionKey, cancellationToken);
        if (item is null || item.Value.LeaseId != lease.LeaseId)
            return;
        if (!await store.ReplaceAsync(StateOptions.SessionsContainer,
                item.Value with { LeaseId = null, LeaseExpiresAt = 0 }, item.ETag, cancellationToken))
            throw new StateStoreException(409, "The session changed while its request lock was released.");
    }

    public async Task DeleteAsync(
        string tenant, string user, string agent, string id, CancellationToken cancellationToken)
    {
        Validate(agent, id);
        var item = await store.ReadAsync<ChatSessionDocument>(StateOptions.SessionsContainer,
            id, Owner(tenant, user, agent), cancellationToken)
            ?? throw new StateStoreException(404, "The session is unavailable or expired.");
        if (item.Value.LeaseId is not null && item.Value.LeaseExpiresAt > clock.GetUtcNow().ToUnixTimeSeconds())
            throw new StateStoreException(409, "A request is using this session. Wait before deleting it.");
        if (!await store.DeleteAsync(StateOptions.SessionsContainer, id,
                item.Value.PartitionKey, item.ETag, cancellationToken))
            throw new StateStoreException(409, "The session changed before it could be deleted.");
    }

    private async Task<StateItem<ChatSessionDocument>> ReadLeaseAsync(
        ChatSessionLease lease, CancellationToken cancellationToken)
    {
        var item = await store.ReadAsync<ChatSessionDocument>(StateOptions.SessionsContainer,
            lease.Session.Id, lease.Session.PartitionKey, cancellationToken);
        if (item is null || item.Value.LeaseId != lease.LeaseId)
            throw new StateStoreException(409, "This session request no longer owns its save operation.");
        return item;
    }

    private static string Owner(string tenant, string user, string agent) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{tenant}/{user}/{agent}")));

    private static void Validate(string agent, string? id)
    {
        if (agent is not ("prompt" or "hosted"))
            throw new ArgumentException("Choose the prompt or hosted agent.");
        if (id is not null && (!Guid.TryParseExact(id, "N", out _) || id.Length != 32))
            throw new ArgumentException("The session identifier is invalid.");
    }
}
