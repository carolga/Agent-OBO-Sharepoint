using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Net.Http.Json;
using Azure.Core;
using Microsoft.Identity.Client;
using Microsoft.Identity.Web;
using Underwriting.Contracts;

namespace Underwriting.Api;

public sealed record AgentChatResult(
    string Answer, IReadOnlyList<SopCitation> Sources, string? SessionId = null,
    int CompletedToolCalls = 0, long? CreatedAt = null,
    IReadOnlyList<ModelCallUsage>? ModelCalls = null, ModelCostEstimate? Cost = null,
    ConversationCost? ConversationCost = null);

public sealed class FoundryServiceException(
    HttpStatusCode statusCode, string safeMessage, string? claimsChallenge = null)
    : Exception(safeMessage)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string? ClaimsChallenge { get; } = claimsChallenge;
}

public interface IFoundryAgentClient
{
    Task<JsonDocument> CreatePromptResponseAsync(
        object input, CancellationToken cancellationToken);
    Task<JsonDocument> InvokeHostedAgentAsync(
        object input, string requestHandle, CancellationToken cancellationToken);
}

public sealed class FoundryAgentClient(
    HttpClient httpClient,
    TokenCredential credential,
    AgentOptions options) : IFoundryAgentClient
{
    private const int MaxResponseBytes = 1_048_576;
    private static readonly string[] Scopes = ["https://ai.azure.com/.default"];

    public async Task<JsonDocument> CreatePromptResponseAsync(
        object input, CancellationToken cancellationToken) =>
        await SendJsonAsync(HttpMethod.Post, options.PromptResponsesEndpoint, new
        {
            agent_reference = new { type = "agent_reference", name = options.PromptAgentName },
            input,
            store = false,
            include = new[] { "reasoning.encrypted_content" }
        }, null, cancellationToken);

    public async Task<JsonDocument> InvokeHostedAgentAsync(
        object input, string requestHandle, CancellationToken cancellationToken) =>
        await SendJsonAsync(HttpMethod.Post, options.HostedResponsesEndpoint, new
        {
            input,
            store = false
        }, requestHandle, cancellationToken);

    private async Task<JsonDocument> SendJsonAsync(
        HttpMethod method, Uri endpoint, object body, string? requestHandle, CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(method, endpoint, body, requestHandle, cancellationToken);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw await CreateServiceExceptionAsync(response, cancellationToken);

        var bytes = await ReadLimitedAsync(response, cancellationToken);
        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            throw new FoundryServiceException(HttpStatusCode.BadGateway,
                "Foundry returned an invalid response.");
        }
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method, Uri endpoint, object? body, string? requestHandle, CancellationToken cancellationToken)
    {
        var token = await credential.GetTokenAsync(new TokenRequestContext(Scopes), cancellationToken);
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        if (requestHandle is not null)
            request.Headers.Add("x-client-tool-request-handle", requestHandle);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return request;
    }

    private static async Task<FoundryServiceException> CreateServiceExceptionAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var claims = WwwAuthenticateParameters.GetClaimChallengeFromResponseHeaders(response.Headers);
        var challenge = ClaimsChallenge.IsValid(claims) ? claims : null;
        var status = response.StatusCode;
        var message = status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? "Foundry rejected the agent request; verify the workload identity's project access."
            : "Foundry could not complete the agent request.";
        _ = await ReadLimitedAsync(response, cancellationToken);
        return new FoundryServiceException(status, message, challenge);
    }

    private static async Task<byte[]> ReadLimitedAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + count > MaxResponseBytes)
                throw new FoundryServiceException(HttpStatusCode.BadGateway,
                    "Foundry returned a response that exceeded the supported size.");
            await buffer.WriteAsync(chunk.AsMemory(0, count), cancellationToken);
        }
        return buffer.ToArray();
    }
}

public sealed class PromptAgentRunner(
    IFoundryAgentClient foundry,
    ISopSearchTool sopTool,
    ILogger<PromptAgentRunner> logger)
{
    private const int MaxFunctionCalls = 3;
    private const int MaxRounds = 4;

    public async Task<AgentChatResult> RunAsync(
        string question, string userAssertion, CancellationToken cancellationToken, string correlationId = "")
        => await RunAsync([new AgentMessage("user", question)], userAssertion, cancellationToken, correlationId);

    public async Task<AgentChatResult> RunAsync(
        IReadOnlyList<AgentMessage> messages, string userAssertion, CancellationToken cancellationToken,
        string correlationId = "")
    {
        var sources = new Dictionary<string, SopCitation>(StringComparer.Ordinal);
        var callIds = new HashSet<string>(StringComparer.Ordinal);
        var callsSeen = 0;
        var completedToolCalls = 0;
        var input = AgentConversation.ToInput(messages);
        var modelCalls = new List<ModelCallUsage>();

        for (var round = 0; round < MaxRounds; round++)
        {
            using var response = await foundry.CreatePromptResponseAsync(input, cancellationToken);
            modelCalls.Add(ModelUsage.ReadResponse(response.RootElement));
            var calls = ReadFunctionCalls(response.RootElement);
            if (calls.Count == 0)
            {
                var answer = AgentConversation.ReadAnswer(response.RootElement);
                if (string.IsNullOrWhiteSpace(answer))
                    throw new FoundryServiceException(HttpStatusCode.BadGateway,
                        "Foundry returned neither an answer nor a function call.");
                logger.LogInformation(
                    "Prompt agent response completed for correlation {CorrelationId}; sourceCount {SourceCount}.",
                    correlationId, sources.Count);
                return new AgentChatResult(answer, sources.Values.ToArray(), CompletedToolCalls: completedToolCalls,
                    ModelCalls: modelCalls);
            }
            logger.LogInformation(
                "Prompt agent function calls received for correlation {CorrelationId}; callCount {CallCount}.",
                correlationId, calls.Count);

            if (round == MaxRounds - 1)
                throw new FoundryServiceException(HttpStatusCode.BadGateway,
                    "The agent exceeded the supported function-call rounds.");

            var outputs = new List<object>(calls.Count);
            foreach (var call in calls)
            {
                if (call.CallId is null ||
                    !call.CallId.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
                    throw new FoundryServiceException(HttpStatusCode.BadGateway,
                        "Foundry returned an invalid function-call identifier.");

                string output;
                if (!callIds.Add(call.CallId))
                {
                    output = """{"error":"duplicate_function_call"}""";
                }
                else if (callsSeen++ >= MaxFunctionCalls)
                {
                    output = """{"error":"function_call_limit_reached"}""";
                }
                else if (call.Name != SopSearchFunction.Name)
                {
                    output = """{"error":"unsupported_function"}""";
                }
                else if (!SopSearchFunction.TryParseArguments(call.Arguments, out var query))
                {
                    output = """{"error":"invalid_arguments"}""";
                }
                else
                {
                    var result = await sopTool.SearchAsync(query, userAssertion, cancellationToken, correlationId);
                    completedToolCalls++;
                    foreach (var citation in result.Documents)
                        sources.TryAdd(citation.Url, citation);
                    output = UserSopTool.Serialize(result);
                }

                outputs.Add(new { type = "function_call_output", call_id = call.CallId, output });
            }

            foreach (var item in response.RootElement.GetProperty("output").EnumerateArray())
                input.Add(item.Clone());
            input.AddRange(outputs);
            logger.LogInformation(
                "Prompt agent function outputs submitted for correlation {CorrelationId}; outputCount {OutputCount}.",
                correlationId, outputs.Count);
        }

        throw new FoundryServiceException(HttpStatusCode.BadGateway,
            "The agent did not complete a response.");
    }

    private static List<FunctionCall> ReadFunctionCalls(JsonElement response)
    {
        var calls = new List<FunctionCall>();
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return calls;

        foreach (var item in output.EnumerateArray())
        {
            if (ReadString(item, "type") != "function_call")
                continue;
            calls.Add(new FunctionCall(
                ReadString(item, "call_id"),
                ReadString(item, "name"),
                ReadString(item, "arguments")));
        }
        return calls;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed record FunctionCall(string? CallId, string? Name, string? Arguments);
}
