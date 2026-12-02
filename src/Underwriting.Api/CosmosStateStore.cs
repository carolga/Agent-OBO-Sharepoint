using System.Net;
using System.Text.Json;
using Azure.Core;
using Microsoft.Azure.Cosmos;

namespace Underwriting.Api;

public sealed class StateOptions
{
    public const string SessionsContainer = "sessions";
    public const string CallbacksContainer = "callbacks";
    public static readonly TimeSpan ChatLifetime = TimeSpan.FromHours(24);
    public static readonly TimeSpan CallbackLifetime = TimeSpan.FromMinutes(2);
    public string Endpoint { get; set; } = "";
    public string DatabaseName { get; set; } = "underwriting-sessions";
    public string CallbackKeyId { get; set; } = "";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Endpoint);

    public void Validate(bool isDevelopment)
    {
        if (isDevelopment && !IsConfigured && string.IsNullOrEmpty(CallbackKeyId))
            return;
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != "https" || !endpoint.IsDefaultPort ||
            !endpoint.Host.EndsWith(".documents.azure.com", StringComparison.OrdinalIgnoreCase) ||
            endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
            endpoint.UserInfo.Length != 0 ||
            !Uri.TryCreate(CallbackKeyId, UriKind.Absolute, out var key) ||
            key.Scheme != "https" || !key.IsDefaultPort ||
            !key.Host.EndsWith(".vault.azure.net", StringComparison.OrdinalIgnoreCase) ||
            !key.AbsolutePath.StartsWith("/keys/", StringComparison.Ordinal) ||
            key.AbsolutePath.Trim('/').Split('/').Length is < 2 or > 3 ||
            key.Query.Length != 0 || key.Fragment.Length != 0 || key.UserInfo.Length != 0 ||
            DatabaseName != "underwriting-sessions")
            throw new InvalidOperationException("Private Cosmos state and a dedicated Key Vault callback key must be configured.");
    }
}

public abstract record StateDocument
{
    public required string Id { get; init; }
    public required string PartitionKey { get; init; }
    public required long ExpiresAt { get; init; }
    public int Ttl { get; set; }
}

public sealed record StateItem<T>(T Value, string ETag) where T : StateDocument;
public sealed record SessionSummary(string Id, string Agent, long UpdatedAt, long ExpiresAt);
public sealed record SessionPage(IReadOnlyList<SessionSummary> Sessions, string? Continuation);

public interface IStateDocumentStore
{
    Task<SessionPage> ListSessionsAsync(string partitionKey, string? continuation, CancellationToken cancellationToken);
    Task<StateItem<T>?> ReadAsync<T>(string container, string id, string partitionKey,
        CancellationToken cancellationToken) where T : StateDocument;
    Task<bool> CreateAsync<T>(string container, T document,
        CancellationToken cancellationToken) where T : StateDocument;
    Task<bool> ReplaceAsync<T>(string container, T document, string etag,
        CancellationToken cancellationToken) where T : StateDocument;
    Task<bool> DeleteAsync(string container, string id, string partitionKey, string etag,
        CancellationToken cancellationToken);
}

public sealed class StateStoreException(int statusCode, string safeMessage) : Exception(safeMessage)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class CosmosStateStore : IStateDocumentStore, IDisposable
{
    private readonly StateOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<CosmosStateStore> _logger;
    private readonly Lazy<CosmosClient> _client;

    public CosmosStateStore(StateOptions options, TokenCredential credential,
        TimeProvider clock, ILogger<CosmosStateStore> logger)
    {
        _options = options;
        _clock = clock;
        _logger = logger;
        _client = new Lazy<CosmosClient>(() => new CosmosClient(options.Endpoint, credential,
            new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Gateway,
                ConsistencyLevel = ConsistencyLevel.Strong,
                UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web),
                RequestTimeout = TimeSpan.FromSeconds(15),
                MaxRetryAttemptsOnRateLimitedRequests = 2,
                MaxRetryWaitTimeOnRateLimitedRequests = TimeSpan.FromSeconds(5),
                EnableContentResponseOnWrite = false
            }));
    }

    public async Task<StateItem<T>?> ReadAsync<T>(
        string container, string id, string partitionKey, CancellationToken cancellationToken)
        where T : StateDocument
    {
        try
        {
            var response = await Container(container).ReadItemAsync<T>(
                id, new PartitionKey(partitionKey), cancellationToken: cancellationToken);
            return response.Resource.ExpiresAt <= _clock.GetUtcNow().ToUnixTimeSeconds()
                ? null : new StateItem<T>(response.Resource, response.ETag);
        }

        catch (CosmosException exception) when (
            exception.StatusCode == HttpStatusCode.NotFound && exception.SubStatusCode == 0)
        {
            return null;
        }
        catch (CosmosException exception)
        {
            throw Unavailable(exception);
        }
    }

    public async Task<SessionPage> ListSessionsAsync(
        string partitionKey, string? continuation, CancellationToken cancellationToken)
    {
        try
        {
            var query = new QueryDefinition(
                "SELECT VALUE { \"id\": c.id, \"agent\": c.agent, \"updatedAt\": c.updatedAt, \"expiresAt\": c.expiresAt } " +
                "FROM c WHERE c.expiresAt > @now ORDER BY c.updatedAt DESC")
                .WithParameter("@now", _clock.GetUtcNow().ToUnixTimeSeconds());
            using var iterator = Container(StateOptions.SessionsContainer).GetItemQueryIterator<SessionSummary>(
                query, continuation, new QueryRequestOptions
                {
                    PartitionKey = new PartitionKey(partitionKey),
                    MaxItemCount = 50,
                    ResponseContinuationTokenLimitInKb = 4
                });
            var page = await iterator.ReadNextAsync(cancellationToken);
            return new SessionPage(page.ToArray(), page.ContinuationToken);
        }
        catch (CosmosException exception)
        {
            throw Unavailable(exception);
        }
    }

    public async Task<bool> CreateAsync<T>(
        string container, T document, CancellationToken cancellationToken) where T : StateDocument
    {
        SetTtl(document);
        try
        {
            await Container(container).CreateItemAsync(document, new PartitionKey(document.PartitionKey),
                cancellationToken: cancellationToken);
            return true;
        }
        catch (CosmosException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            return false;
        }
        catch (CosmosException exception)
        {
            throw Unavailable(exception);
        }
    }

    public async Task<bool> ReplaceAsync<T>(
        string container, T document, string etag, CancellationToken cancellationToken)
        where T : StateDocument
    {
        SetTtl(document);
        try
        {
            await Container(container).ReplaceItemAsync(document, document.Id,
                new PartitionKey(document.PartitionKey), new ItemRequestOptions { IfMatchEtag = etag },
                cancellationToken);
            return true;
        }
        catch (CosmosException exception) when (
            exception.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (CosmosException exception)
        {
            throw Unavailable(exception);
        }
    }

    public async Task<bool> DeleteAsync(
        string container, string id, string partitionKey, string etag, CancellationToken cancellationToken)
    {
        try
        {
            await Container(container).DeleteItemAsync<object>(id, new PartitionKey(partitionKey),
                new ItemRequestOptions { IfMatchEtag = etag }, cancellationToken);
            return true;
        }
        catch (CosmosException exception) when (
            exception.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (CosmosException exception)
        {
            throw Unavailable(exception);
        }
    }

    private Container Container(string name)
    {
        if (!_options.IsConfigured)
            throw new StateStoreException(503, "Cosmos session storage is not configured.");
        return _client.Value.GetContainer(_options.DatabaseName, name);
    }

    public async Task CheckReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Container(StateOptions.SessionsContainer).ReadContainerAsync(cancellationToken: cancellationToken);
            await Container(StateOptions.CallbacksContainer).ReadContainerAsync(cancellationToken: cancellationToken);
        }
        catch (CosmosException exception)
        {
            throw Unavailable(exception);
        }
    }

    private void SetTtl(StateDocument document) =>
        document.Ttl = (int)Math.Clamp(
            document.ExpiresAt - _clock.GetUtcNow().ToUnixTimeSeconds(), 1, int.MaxValue);

    private StateStoreException Unavailable(CosmosException exception)
    {
        _logger.LogWarning("Cosmos state operation failed: HTTP {StatusCode}, activity {ActivityId}.",
            (int)exception.StatusCode, exception.ActivityId);
        return new StateStoreException(503, "Session storage is unavailable. The request was not saved; try again.");
    }

    public void Dispose()
    {
        if (_client.IsValueCreated)
            _client.Value.Dispose();
    }
}
