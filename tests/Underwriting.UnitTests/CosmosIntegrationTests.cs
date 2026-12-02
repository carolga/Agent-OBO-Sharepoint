using System.Security.Cryptography;
using System.Text;
using Azure.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Underwriting.Api;

namespace Underwriting.UnitTests;

public sealed class CosmosIntegrationFactAttribute : FactAttribute
{
    public CosmosIntegrationFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STATE_SMOKE_ENDPOINT")) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STATE_SMOKE_KEY_ID")))
            Skip = "Set STATE_SMOKE_ENDPOINT and STATE_SMOKE_KEY_ID to run against private Azure resources.";
    }
}

public class CosmosIntegrationTests
{
    [CosmosIntegrationFact]
    [Trait("Category", "CosmosIntegration")]
    public async Task PrivateCosmosPersistsSessionsAndEncryptedCallbacksAcrossIndependentClients()
    {
        var options = new StateOptions
        {
            Endpoint = Environment.GetEnvironmentVariable("STATE_SMOKE_ENDPOINT")!,
            CallbackKeyId = Environment.GetEnvironmentVariable("STATE_SMOKE_KEY_ID")!
        };
        options.Validate(false);
        var credential = new AzureCliCredential();
        using var first = new CosmosStateStore(options, credential, TimeProvider.System, NullLogger<CosmosStateStore>.Instance);
        using var second = new CosmosStateStore(options, credential, TimeProvider.System, NullLogger<CosmosStateStore>.Instance);
        await first.CheckReadyAsync(default);
        var sessions = new ChatSessionStore(first, TimeProvider.System);
        var otherSessions = new ChatSessionStore(second, TimeProvider.System);
        var user = Guid.NewGuid().ToString("N");
        var lease = await sessions.BeginAsync("state-smoke", user, "hosted", null, default);
        var protector = new CallbackContextProtector(options, credential, NullLogger<CallbackContextProtector>.Instance);
        var callbacks = StateTestSupport.CreateCallbackStore(first, protector);
        var otherCallbacks = StateTestSupport.CreateCallbackStore(second,
            new CallbackContextProtector(options, credential, NullLogger<CallbackContextProtector>.Instance));
        string? handle = null;
        try
        {
            var locked = await Assert.ThrowsAsync<StateStoreException>(
                () => otherSessions.BeginAsync("state-smoke", user, "hosted", lease.Session.Id, default));
            Assert.Equal(409, locked.StatusCode);
            await sessions.CompleteAsync(lease, "Synthetic state persistence question",
                new AgentChatResult("Synthetic state persistence answer", []), default);
            var saved = await otherSessions.GetAsync("state-smoke", user, "hosted", lease.Session.Id, default);
            Assert.Equal("Synthetic state persistence answer", Assert.Single(saved.Turns).Answer);
            var forbidden = await Assert.ThrowsAsync<StateStoreException>(
                () => otherSessions.GetAsync("state-smoke", "another-user", "hosted", lease.Session.Id, default));
            Assert.Equal(404, forbidden.StatusCode);

            handle = await callbacks.CreateAsync(
                new HostedToolContext("synthetic-not-a-real-bearer-token", "state-smoke", user, "integration"), default);
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(handle)));
            var raw = await second.ReadAsync<HostedToolRequestDocument>(StateOptions.CallbacksContainer, id, id, default);
            Assert.NotNull(raw);
            Assert.DoesNotContain("synthetic-not-a-real-bearer-token",
                System.Text.Json.JsonSerializer.Serialize(raw.Value));
            Assert.InRange(raw.Value.Ttl, 1, 120);
            var executions = 0;
            Task<HostedToolOutput> Execute(HostedToolContext context, CancellationToken cancellationToken)
            {
                Assert.Equal("synthetic-not-a-real-bearer-token", context.UserAssertion);
                executions++;
                return Task.FromResult(new HostedToolOutput("""{"documents":[]}""", []));
            }
            await otherCallbacks.ExecuteOnceAsync(handle, "call_smoke", "same-query", Execute, default);
            await callbacks.ExecuteOnceAsync(handle, "call_smoke", "same-query", Execute, default);
            Assert.Equal(1, executions);
        }
        finally
        {
            if (handle is not null)
                await callbacks.RemoveAsync(handle, default);
            await sessions.ReleaseAsync(lease, default);
            await sessions.DeleteAsync("state-smoke", user, "hosted", lease.Session.Id, default);
        }
    }
}
