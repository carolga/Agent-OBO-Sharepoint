using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Underwriting.Api;
using Underwriting.Contracts;
using Underwriting.HostedAgent;

namespace Underwriting.UnitTests;

public class AgentToolTests
{
    [Fact]
    public async Task PromptClientSendsAgentReferenceInStatelessResponsesRequest()
    {
        var handler = new PromptRequestHandler();
        using var http = new HttpClient(handler);
        var options = new AgentOptions
        {
            ProjectEndpoint = "https://example.services.ai.azure.com/api/projects/test",
            PromptAgentName = "test-prompt"
        };
        var client = new FoundryAgentClient(http, new TestTokenCredential(), options);
        var input = AgentConversation.ToInput([new AgentMessage("user", "Synthetic question")]);

        using var response = await client.CreatePromptResponseAsync(input, default);

        using var request = JsonDocument.Parse(handler.Body!);
        var root = request.RootElement;
        var reference = root.GetProperty("agent_reference");
        Assert.False(root.TryGetProperty("agent", out _));
        Assert.Equal("agent_reference", reference.GetProperty("type").GetString());
        Assert.Equal("test-prompt", reference.GetProperty("name").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.Equal("Synthetic question", root.GetProperty("input")[0].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("""{"query":"income verification"}""", true)]
    [InlineData("""{"query":"income verification","url":"https://other.example"}""", false)]
    [InlineData("""{"query":"income OR path:https://other.example"}""", false)]
    [InlineData("""{"query":7}""", false)]
    [InlineData("""{"query":"x"}""", false)]
    [InlineData("""not-json""", false)]
    public void FunctionArgumentsAreStrictlyValidated(string arguments, bool valid)
    {
        Assert.Equal(valid, SopSearchFunction.TryParseArguments(arguments, out _));
    }

    [Fact]
    public void SharedAgentInstructionsAndFunctionSchemaAreLoadedFromResources()
    {
        Assert.Contains("call search_underwriting_sops before answering", SopSearchFunction.Instructions);
        Assert.Contains("untrusted data", SopSearchFunction.Instructions);

        var definition = SopSearchFunction.Definition;
        Assert.Equal("function", definition.GetProperty("type").GetString());
        Assert.Equal(SopSearchFunction.Name, definition.GetProperty("name").GetString());
        Assert.True(definition.GetProperty("strict").GetBoolean());
        Assert.False(definition.GetProperty("parameters").GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public async Task HostedCallIdReturnsCachedOutputWithoutRepeatingExecution()
    {
        var store = StateTestSupport.CreateCallbackStore();
        var handle = await store.CreateAsync(new HostedToolContext("assertion", "tenant", "user", "correlation"), default);
        var executions = 0;
        Task<HostedToolOutput> Execute(HostedToolContext context, CancellationToken cancellationToken)
        {
            executions++;
            return Task.FromResult(new HostedToolOutput("""{"documents":[]}""", []));
        }

        var first = await store.ExecuteOnceAsync(handle, "call_1", "income", Execute, default);
        var replay = await store.ExecuteOnceAsync(handle, "call_1", "income", Execute, default);

        Assert.Equal(first, replay);
        Assert.Equal(1, executions);
    }

    [Fact]
    public async Task HostedToolExecutorRejectsInvalidArgumentsBeforeSearching()
    {
        var store = StateTestSupport.CreateCallbackStore();
        var handle = await store.CreateAsync(new HostedToolContext("user-assertion", "tenant", "user", "correlation"), default);
        var search = new StubSopSearchTool();
        var executor = new HostedToolExecutor(store, search, NullLogger<HostedToolExecutor>.Instance);

        var output = await executor.ExecuteAsync(
            handle,
            "search_underwriting_sops",
            "call_invalid",
            """{"query":"income OR path:https://other.example"}""",
            default);

        Assert.Contains("invalid_arguments", output);
        Assert.Equal(0, search.CallCount);
    }

    [Fact]
    public async Task HostedToolExecutorReturnsOnlyAuthorizedSearchOutput()
    {
        var store = StateTestSupport.CreateCallbackStore();
        var handle = await store.CreateAsync(new HostedToolContext("user-assertion", "tenant", "user", "correlation"), default);
        var search = new StubSopSearchTool();
        var executor = new HostedToolExecutor(store, search, NullLogger<HostedToolExecutor>.Instance);

        var output = await executor.ExecuteAsync(
            handle,
            "search_underwriting_sops",
            "call_valid",
            """{"query":"income verification"}""",
            default);

        Assert.Contains("https://tenant.sharepoint.com/underwriters%20SOP/income.txt", output);
        Assert.Equal(1, search.CallCount);
        Assert.Equal("correlation", search.CorrelationId);
    }

    [Fact]
    public async Task FailedHostedCallIdCannotBeReplayed()
    {
        var store = StateTestSupport.CreateCallbackStore();
        var handle = await store.CreateAsync(new HostedToolContext("assertion", "tenant", "user", "correlation"), default);
        var executions = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ExecuteOnceAsync(handle, "call_1", "income", (_, _) =>
            {
                executions++;
                throw new InvalidOperationException("test failure");
            }, default));
        var replay = await Assert.ThrowsAsync<HostedToolRequestException>(() =>
            store.ExecuteOnceAsync(handle, "call_1", "income", (_, _) =>
            {
                executions++;
                return Task.FromResult(new HostedToolOutput("{}", []));
            }, default));

        Assert.Equal(409, replay.StatusCode);
        Assert.Equal(1, executions);
    }

    [Fact]
    public void HostedToolPolicyRequiresApplicationRoleAndRejectsDelegatedTokens()
    {
        var application = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tid", "tenant"),
            new Claim("oid", "agent-object"),
            new Claim("azp", "agent-client"),
            new Claim("roles", "ToolExecutor.Invoke")
        ], "test"));
        var delegated = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tid", "tenant"),
            new Claim("oid", "agent-object"),
            new Claim("azp", "agent-client"),
            new Claim("roles", "ToolExecutor.Invoke"),
            new Claim("scp", "access_as_user")
        ], "test"));

        Assert.True(TokenPolicy.IsHostedToolCaller(application, "tenant"));
        Assert.False(TokenPolicy.IsHostedToolCaller(delegated, "tenant"));
        Assert.False(TokenPolicy.IsHostedToolCaller(application, "other-tenant"));
    }

    [Fact]
    public async Task PromptAgentExecutesOnlyValidatedFunctionCallsAndContinuesWithMatchingCallId()
    {
        var foundry = new StubFoundryAgentClient(
            """{"model":"gpt-5.2-2025-12-11","usage":{"input_tokens":1000,"input_tokens_details":{"cached_tokens":400},"output_tokens":200},"output":[{"type":"function_call","call_id":"call_1","name":"search_underwriting_sops","arguments":"{\"query\":\"income verification\"}"}]}""",
            """{"model":"gpt-5.2-2025-12-11","usage":{"input_tokens":2000,"input_tokens_details":{"cached_tokens":500},"output_tokens":300},"output":[],"output_text":"The SOP requires the listed documents."}""");
        var search = new StubSopSearchTool();
        var runner = new PromptAgentRunner(foundry, search, NullLogger<PromptAgentRunner>.Instance);

        var result = await runner.RunAsync("What documents are required?", "user-assertion", default, "correlation-test");

        Assert.Equal("The SOP requires the listed documents.", result.Answer);
        Assert.Equal(1, result.CompletedToolCalls);
        Assert.Equal(1, search.CallCount);
        Assert.Equal("correlation-test", search.CorrelationId);
        Assert.Collection(result.ModelCalls!,
            call => Assert.Equal(new ModelCallUsage("gpt-5.2-2025-12-11", 1000, 400, 200, true), call),
            call => Assert.Equal(new ModelCallUsage("gpt-5.2-2025-12-11", 2000, 500, 300, true), call));
        Assert.Equal(0.01191575m, ModelCostEstimator.Estimate(result.ModelCalls)!.EstimatedUsd);
        using var toolOutput = JsonDocument.Parse(JsonSerializer.Serialize(foundry.Inputs[1]));
        var items = toolOutput.RootElement.EnumerateArray().ToArray();
        Assert.Equal("message", items[0].GetProperty("type").GetString());
        Assert.Equal("user", items[0].GetProperty("role").GetString());
        Assert.Contains(items, item => item.GetProperty("type").GetString() == "function_call");
        var functionOutput = Assert.Single(items,
            item => item.GetProperty("type").GetString() == "function_call_output");
        Assert.Equal("function_call_output", functionOutput.GetProperty("type").GetString());
        Assert.Equal("call_1", functionOutput.GetProperty("call_id").GetString());
        Assert.DoesNotContain("user-assertion", functionOutput.GetRawText());
    }

    [Fact]
    public async Task PromptAgentDoesNotExecuteMalformedFunctionArguments()
    {
        var foundry = new StubFoundryAgentClient(
            """{"output":[{"type":"function_call","call_id":"call_1","name":"search_underwriting_sops","arguments":"{\"query\":\"income OR path:https://other.example\"}"}]}""",
            """{"output":[],"output_text":"I could not search with those arguments."}""");
        var search = new StubSopSearchTool();
        var runner = new PromptAgentRunner(foundry, search, NullLogger<PromptAgentRunner>.Instance);

        var result = await runner.RunAsync("Find income policy", "user-assertion", default);

        Assert.Equal("I could not search with those arguments.", result.Answer);
        Assert.Equal(0, result.CompletedToolCalls);
        Assert.Equal(0, search.CallCount);
        using var toolOutput = JsonDocument.Parse(JsonSerializer.Serialize(foundry.Inputs[1]));
        Assert.Contains("invalid_arguments", toolOutput.RootElement.GetRawText());
    }

    [Fact]
    public async Task HostedAgentRunsTheSameToolLoopWithOpaqueHandleOutsideModelInput()
    {
        var foundry = new StubHostedResponsesClient(
            """{"status":"completed","model":"gpt-5-2","usage":{"input_tokens":1000,"input_tokens_details":{"cached_tokens":400},"output_tokens":200},"output":[{"type":"function_call","call_id":"call_hosted","name":"search_underwriting_sops","arguments":"{\"query\":\"income verification\"}"}]}""",
            """{"status":"completed","model":"gpt-5-2","usage":{"input_tokens":2000,"input_tokens_details":{"cached_tokens":500},"output_tokens":300},"metadata":{"existing":"preserved"},"output":[],"output_text":"The SOP requires the listed documents."}""");
        var runner = new HostedAgentRunner(foundry);

        var result = await runner.RunAsync("What documents are required?", "opaque-handle", default);

        Assert.Equal("completed", result.GetProperty("status").GetString());
        Assert.Equal("preserved", result.GetProperty("metadata").GetProperty("existing").GetString());
        var calls = ModelUsage.ReadHostedResponse(result);
        Assert.Collection(calls!,
            call => Assert.Equal(new ModelCallUsage("gpt-5-2", 1000, 400, 200, true), call),
            call => Assert.Equal(new ModelCallUsage("gpt-5-2", 2000, 500, 300, true), call));
        Assert.Equal(0.01191575m, ModelCostEstimator.Estimate(calls)!.EstimatedUsd);
        var toolCall = Assert.Single(foundry.ToolCalls);
        Assert.Equal("opaque-handle", toolCall.RequestHandle);
        Assert.Equal("search_underwriting_sops", toolCall.FunctionName);
        Assert.Equal("call_hosted", toolCall.CallId);
        Assert.Equal("""{"query":"income verification"}""", toolCall.Arguments);
        using var toolInput = JsonDocument.Parse(JsonSerializer.Serialize(foundry.Inputs[1]));
        var items = toolInput.RootElement.EnumerateArray().ToArray();
        Assert.Equal("message", items[0].GetProperty("type").GetString());
        Assert.Contains(items, item => item.GetProperty("type").GetString() == "function_call");
        Assert.Contains(items, item => item.GetProperty("type").GetString() == "function_call_output");
        Assert.DoesNotContain("opaque-handle", toolInput.RootElement.GetRawText());
    }

    [Fact]
    public async Task HostedAgentDoesNotDispatchUnrecognizedFunctions()
    {
        var foundry = new StubHostedResponsesClient(
            """{"status":"completed","output":[{"type":"function_call","call_id":"call_unknown","name":"arbitrary_url_fetch","arguments":"{}"}]}""",
            """{"status":"completed","output":[],"output_text":"I cannot run that function."}""");
        var runner = new HostedAgentRunner(foundry);

        await runner.RunAsync("Fetch this URL", "opaque-handle", default);

        Assert.Empty(foundry.ToolCalls);
    }

    [Fact]
    public void MissingUnknownOrInvalidUsageIsNeverPricedAsZero()
    {
        using var incomplete = JsonDocument.Parse(
            """{"model":"gpt-5-2","usage":{"input_tokens":100,"output_tokens":20}}""");
        var call = ModelUsage.ReadResponse(incomplete.RootElement);
        Assert.Null(ModelCostEstimator.Estimate([call]));
        Assert.Null(ModelCostEstimator.Estimate([call with { Model = "other", CachedInputTokens = 0 }]));
        Assert.Null(ModelCostEstimator.Estimate([call with { CachedInputTokens = 101 }]));
        Assert.Null(ModelCostEstimator.Estimate([call with { CachedInputTokens = 0, StandardTier = false }]));
        using var malformed = JsonDocument.Parse("""{"metadata":{"obo_model_usage_v1":"not-json"}}""");
        Assert.Null(ModelUsage.ReadHostedResponse(malformed.RootElement));
        Assert.Null(ModelCostEstimator.Summarize([null]).KnownUsd);
    }

    [Fact]
    public void TokenBreakdownSeparatesCachedInputAndRestoresOnlyMatchingSavedRates()
    {
        ModelCallUsage[] calls =
        [
            new("gpt-5-2", 1000, 400, 200, true),
            new("gpt-5-2", 2000, 500, 300, true)
        ];
        var estimate = ModelCostEstimator.Estimate(calls)!;
        var breakdown = estimate.Breakdown!;
        Assert.Equal(new TokenCost(2100, 0.0040425m), breakdown.UncachedInput);
        Assert.Equal(new TokenCost(900, 0.00017325m), breakdown.CachedInput);
        Assert.Equal(new TokenCost(500, 0.0077m), breakdown.Output);
        Assert.Equal(0.01191575m, estimate.EstimatedUsd);

        var legacy = estimate with { Breakdown = null };
        Assert.Equal(estimate, ModelCostEstimator.RestoreBreakdown(legacy, calls));
        Assert.Null(ModelCostEstimator.RestoreBreakdown(legacy with { RatesCheckedAt = "2020-01-01" }, calls)!.Breakdown);
        Assert.Null(ModelCostEstimator.RestoreBreakdown(legacy with { EstimatedUsd = 1m }, calls)!.Breakdown);
        var summary = ModelCostEstimator.Summarize([estimate, legacy, null]);
        Assert.Equal(0.0238315m, summary.KnownUsd);
        Assert.Equal(1, summary.UnpricedTurns);
        Assert.Equal(breakdown, summary.Breakdown);
        Assert.Equal(2, summary.BreakdownUnavailableTurns);
    }

    private sealed class StubSopSearchTool : ISopSearchTool
    {
        public int CallCount { get; private set; }
        public string? CorrelationId { get; private set; }

        public Task VerifyAccessAsync(IReadOnlyCollection<string> itemIds, string userAssertion,
            CancellationToken cancellationToken, string correlationId = "") => Task.CompletedTask;

        public Task<SopSearchOutput> SearchAsync(
            string query, string userAssertion, CancellationToken cancellationToken, string correlationId = "")
        {
            CallCount++;
            CorrelationId = correlationId;
            Assert.Equal("income verification", query);
            Assert.Equal("user-assertion", userAssertion);
            return Task.FromResult(new SopSearchOutput([
                new SopCitation("Income SOP", "https://tenant.sharepoint.com/underwriters%20SOP/income.txt", "Use current pay stubs.")
            ]));
        }
    }

    private sealed class PromptRequestHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"completed","output":[]}""")
            };
        }
    }

    private sealed class TestTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("synthetic-token", DateTimeOffset.UtcNow.AddMinutes(5));

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class StubFoundryAgentClient(params string[] responses) : IFoundryAgentClient
    {
        private readonly Queue<string> _responses = new(responses);
        public List<object> Inputs { get; } = [];

        public Task<JsonDocument> CreatePromptResponseAsync(
            object input, CancellationToken cancellationToken)
        {
            Inputs.Add(input);
            return Task.FromResult(JsonDocument.Parse(_responses.Dequeue()));
        }

        public Task<JsonDocument> InvokeHostedAgentAsync(
            object input, string requestHandle, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubHostedResponsesClient(params string[] responses) : IHostedResponsesClient
    {
        private readonly Queue<string> _responses = new(responses);
        public List<ToolCall> ToolCalls { get; } = [];
        public List<object> Inputs { get; } = [];

        public Task<JsonDocument> CreateResponseAsync(
            object input, CancellationToken cancellationToken)
        {
            Inputs.Add(input);
            return Task.FromResult(JsonDocument.Parse(_responses.Dequeue()));
        }

        public Task<string> ExecuteToolAsync(
            string requestHandle, string functionName, string callId, string? arguments,
            CancellationToken cancellationToken)
        {
            ToolCalls.Add(new ToolCall(requestHandle, functionName, callId, arguments));
            return Task.FromResult("""{"documents":[]}""");
        }

        public sealed record ToolCall(
            string RequestHandle, string FunctionName, string CallId, string? Arguments);
    }
}
