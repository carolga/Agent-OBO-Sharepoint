using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Underwriting.Api;

namespace Underwriting.UnitTests;

internal static class StateTestSupport
{
    public static HostedToolRequestStore CreateCallbackStore(
        IStateDocumentStore? documents = null, ICallbackContextProtector? protector = null,
        TimeProvider? clock = null) =>
        new(documents ?? new MemoryStateDocuments(), protector ?? new TestCallbackProtector(),
            clock ?? TimeProvider.System, NullLogger<HostedToolRequestStore>.Instance);
}

internal sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan interval) => _now += interval;
}

internal sealed class MemoryStateDocuments(TimeProvider? clock = null) : IStateDocumentStore
{
    private readonly Dictionary<(string, string, string), (string Json, string ETag)> _items = [];
    private readonly object _sync = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    public string Serialized => JsonSerializer.Serialize(_items.Values.Select(value => value.Json));

    public Task<SessionPage> ListSessionsAsync(string partitionKey, string? continuation, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            var sessions = _items.Where(item => item.Key.Item1 == StateOptions.SessionsContainer &&
                    item.Key.Item2 == partitionKey)
                .Select(item => JsonSerializer.Deserialize<ChatSessionDocument>(item.Value.Json)!)
                .Where(item => item.ExpiresAt > _clock.GetUtcNow().ToUnixTimeSeconds())
                .OrderByDescending(item => item.UpdatedAt)
                .Select(item => new SessionSummary(item.Id, item.Agent, item.UpdatedAt, item.ExpiresAt))
                .ToArray();
            return Task.FromResult(new SessionPage(sessions, null));
        }
    }

    public Task<StateItem<T>?> ReadAsync<T>(
        string container, string id, string partitionKey, CancellationToken cancellationToken)
        where T : StateDocument
    {
        lock (_sync)
        {
            if (!_items.TryGetValue((container, partitionKey, id), out var item))
                return Task.FromResult<StateItem<T>?>(null);
            var value = JsonSerializer.Deserialize<T>(item.Json)!;
            return Task.FromResult(value.ExpiresAt <= _clock.GetUtcNow().ToUnixTimeSeconds()
                ? null : new StateItem<T>(value, item.ETag));
        }
    }

    public Task<bool> CreateAsync<T>(
        string container, T document, CancellationToken cancellationToken) where T : StateDocument
    {
        lock (_sync)
            return Task.FromResult(_items.TryAdd((container, document.PartitionKey, document.Id),
                (JsonSerializer.Serialize(document), Guid.NewGuid().ToString())));
    }

    public Task<bool> ReplaceAsync<T>(
        string container, T document, string etag, CancellationToken cancellationToken) where T : StateDocument
    {
        lock (_sync)
        {
            var key = (container, document.PartitionKey, document.Id);
            if (!_items.TryGetValue(key, out var item) || item.ETag != etag)
                return Task.FromResult(false);
            _items[key] = (JsonSerializer.Serialize(document), Guid.NewGuid().ToString());
            return Task.FromResult(true);
        }
    }

    public Task<bool> DeleteAsync(
        string container, string id, string partitionKey, string etag, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            var key = (container, partitionKey, id);
            return Task.FromResult(_items.TryGetValue(key, out var item) &&
                item.ETag == etag && _items.Remove(key));
        }
    }
}

internal sealed class TestCallbackProtector : ICallbackContextProtector
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    public Task<ProtectedCallbackContext> ProtectAsync(
        HostedToolContext context, string binding, CancellationToken cancellationToken)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(context);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var ciphertext = new byte[plaintext.Length];
        using var aes = new AesGcm(_key, tag.Length);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.UTF8.GetBytes(binding));
        return Task.FromResult(new ProtectedCallbackContext("test-key", [], nonce, tag, ciphertext));
    }

    public Task<HostedToolContext> UnprotectAsync(
        ProtectedCallbackContext context, string binding, CancellationToken cancellationToken)
    {
        var plaintext = new byte[context.Ciphertext.Length];
        using var aes = new AesGcm(_key, context.Tag.Length);
        aes.Decrypt(context.Nonce, context.Ciphertext, context.Tag, plaintext, Encoding.UTF8.GetBytes(binding));
        return Task.FromResult(JsonSerializer.Deserialize<HostedToolContext>(plaintext)!);
    }
}
