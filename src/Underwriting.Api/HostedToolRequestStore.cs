using System.Security.Cryptography;
using System.Text;
using Underwriting.Contracts;

namespace Underwriting.Api;

public sealed record HostedToolContext(
    string UserAssertion, string TenantId, string UserId, string CorrelationId);
public sealed record HostedToolOutput(string Json, IReadOnlyList<SopCitation> Sources);
public sealed record HostedCallState(string Fingerprint, string Status, HostedToolOutput? Output = null);

public sealed record HostedToolRequestDocument : StateDocument
{
    public required ProtectedCallbackContext Context { get; init; }
    public Dictionary<string, HostedCallState> Calls { get; init; } = new(StringComparer.Ordinal);
}

public sealed class HostedToolRequestStore(
    IStateDocumentStore store, ICallbackContextProtector protector, TimeProvider clock,
    ILogger<HostedToolRequestStore> logger)
{
    private const int MaxCallsPerContext = 3;
    private const int MaxWriteAttempts = 12;

    public async Task<string> CreateAsync(HostedToolContext context, CancellationToken cancellationToken)
    {
        var handle = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var id = Hash(handle);
        var expires = clock.GetUtcNow().Add(StateOptions.CallbackLifetime).ToUnixTimeSeconds();
        var encrypted = await protector.ProtectAsync(context, Binding(id, expires), cancellationToken);
        var document = new HostedToolRequestDocument
        {
            Id = id, PartitionKey = id, ExpiresAt = expires, Context = encrypted
        };
        if (!await store.CreateAsync(StateOptions.CallbacksContainer, document, cancellationToken))
            throw new StateStoreException(503, "A unique callback context could not be created.");
        return handle;
    }

    public async Task<string> ExecuteOnceAsync(
        string handle, string callId, string fingerprint,
        Func<HostedToolContext, CancellationToken, Task<HostedToolOutput>> execute,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(callId) || callId.Length > 128 ||
            !callId.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
            throw new HostedToolRequestException(400, "The tool call identifier is invalid.");

        var id = ValidateHandle(handle);
        HostedToolRequestDocument? reserved = null;
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var item = await ReadAsync(id, cancellationToken);
            if (item.Value.Calls.TryGetValue(callId, out var previous))
            {
                if (previous.Fingerprint != fingerprint)
                    throw new HostedToolRequestException(409, "The tool call identifier was reused with different arguments.");
                if (previous.Status == "completed" && previous.Output is not null)
                    return previous.Output.Json;
                throw new HostedToolRequestException(409,
                    previous.Status == "pending" ? "The tool call is already in progress." : "The tool call was already attempted.");
            }
            if (item.Value.Calls.Count >= MaxCallsPerContext)
                throw new HostedToolRequestException(429, "The tool call limit was reached.");
            var calls = new Dictionary<string, HostedCallState>(item.Value.Calls, StringComparer.Ordinal)
            {
                [callId] = new HostedCallState(fingerprint, "pending")
            };
            reserved = item.Value with { Calls = calls };
            if (await store.ReplaceAsync(StateOptions.CallbacksContainer, reserved, item.ETag, cancellationToken))
                break;
            reserved = null;
        }
        if (reserved is null)
            throw new HostedToolRequestException(409, "Concurrent tool calls changed the request. Try again.");

        try
        {
            var context = await protector.UnprotectAsync(
                reserved.Context, Binding(id, reserved.ExpiresAt), cancellationToken);
            if (reserved.ExpiresAt <= clock.GetUtcNow().ToUnixTimeSeconds())
                throw new HostedToolRequestException(410, "The tool request expired before execution.");
            var result = await execute(context, cancellationToken);
            await FinishAsync(id, callId, new HostedCallState(fingerprint, "completed", result), cancellationToken);
            return result.Json;
        }
        catch
        {
            // A failed or interrupted call must not execute again on another replica.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await FinishAsync(id, callId, new HostedCallState(fingerprint, "failed"), cleanup.Token);
            }
            catch (Exception exception) when (
                exception is StateStoreException or HostedToolRequestException or OperationCanceledException)
            {
                logger.LogWarning("A callback attempt could not be finalized: {ErrorType}.", exception.GetType().Name);
            }
            throw;
        }
    }

    public async Task<(IReadOnlyList<SopCitation> Sources, int CompletedToolCalls)> GetOutcomeAsync(
        string handle, CancellationToken cancellationToken)
    {
        var item = await ReadAsync(ValidateHandle(handle), cancellationToken);
        var outputs = item.Value.Calls.Values.Select(call => call.Output).OfType<HostedToolOutput>().ToArray();
        return (outputs.SelectMany(output => output.Sources)
            .DistinctBy(source => source.Url, StringComparer.Ordinal).ToArray(), outputs.Length);
    }

    public async Task RemoveAsync(string handle, CancellationToken cancellationToken)
    {
        var id = ValidateHandle(handle);
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var item = await store.ReadAsync<HostedToolRequestDocument>(
                StateOptions.CallbacksContainer, id, id, cancellationToken);
            if (item is null)
                return;
            if (await store.DeleteAsync(StateOptions.CallbacksContainer, id, id, item.ETag, cancellationToken))
                return;
        }
        throw new StateStoreException(503, "The callback context could not be removed.");
    }

    private async Task FinishAsync(
        string id, string callId, HostedCallState result, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var item = await ReadAsync(id, cancellationToken);
            if (!item.Value.Calls.TryGetValue(callId, out var current) ||
                current.Status != "pending" || current.Fingerprint != result.Fingerprint)
                throw new HostedToolRequestException(409, "The tool call no longer owns its result.");
            var calls = new Dictionary<string, HostedCallState>(item.Value.Calls, StringComparer.Ordinal)
            {
                [callId] = result
            };
            if (await store.ReplaceAsync(StateOptions.CallbacksContainer,
                    item.Value with { Calls = calls }, item.ETag, cancellationToken))
                return;
        }
        throw new StateStoreException(503, "The tool call result could not be saved.");
    }

    private async Task<StateItem<HostedToolRequestDocument>> ReadAsync(string id, CancellationToken cancellationToken) =>
        await store.ReadAsync<HostedToolRequestDocument>(StateOptions.CallbacksContainer, id, id, cancellationToken)
            ?? throw new HostedToolRequestException(410, "The tool request is unknown or expired.");

    private static string ValidateHandle(string handle)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 128)
            throw new HostedToolRequestException(410, "The tool request is unknown or expired.");
        return Hash(handle);
    }

    public static string Fingerprint(string? function, string? arguments) => Hash($"{function}\n{arguments}");
    private static string Binding(string id, long expires) => $"underwriting-callback-v1/{id}/{expires}";
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public sealed class HostedToolRequestException(int statusCode, string safeMessage) : Exception(safeMessage)
{
    public int StatusCode { get; } = statusCode;
}
