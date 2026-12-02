using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;
using Underwriting.Contracts;

namespace Underwriting.HostedAgent;

public interface IHostedResponsesClient
{
    Task<JsonDocument> CreateResponseAsync(
        object input, CancellationToken cancellationToken);
    Task<string> ExecuteToolAsync(
        string requestHandle, string functionName, string callId, string? arguments,
        CancellationToken cancellationToken);
}

public sealed class FoundryResponsesClient(HttpClient httpClient, TokenCredential credential,
    HostedAgentOptions options, ILogger<FoundryResponsesClient> logger) : IHostedResponsesClient
{
    private const int MaxResponseBytes = 1_048_576;
    private static readonly string[] FoundryScopes = ["https://ai.azure.com/.default"];

    public Task<JsonDocument> CreateResponseAsync(
        object input, CancellationToken cancellationToken) =>
        SendFoundryJsonAsync(HttpMethod.Post, options.ResponsesEndpoint, new
        {
            model = options.ModelDeployment,
            instructions = SopSearchFunction.Instructions,
            tools = new[] { SopSearchFunction.Definition },
            tool_choice = "auto",
            input,
            store = false,
            include = new[] { "reasoning.encrypted_content" }
        }, cancellationToken);

    public async Task<string> ExecuteToolAsync(
        string requestHandle, string functionName, string callId, string? arguments,
        CancellationToken cancellationToken)
    {
        var apiScopes = new[] { $"api://{options.ApiClientId}/.default" };
        var token = await credential.GetTokenAsync(new TokenRequestContext(apiScopes), cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, options.ToolExecutorEndpoint)
        {
            Content = JsonContent.Create(new
            {
                FunctionName = functionName,
                CallId = callId,
                Arguments = arguments
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        request.Headers.Add("x-client-tool-request-handle", requestHandle);
        using var response = await httpClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var authenticate = response.Headers.WwwAuthenticate
                .FirstOrDefault(header => header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
                ?.ToString();
            throw new HostedToolExecutorException(response.StatusCode,
                "The trusted SOP tool executor rejected the request.", authenticate);
        }

        var bytes = await ReadLimitedAsync(response, cancellationToken);
        try
        {
            using var json = JsonDocument.Parse(bytes);
            return json.RootElement.GetRawText();
        }
        catch (JsonException)
        {
            throw new HostedAgentException(HttpStatusCode.BadGateway,
                "The trusted SOP tool executor returned an invalid response.");
        }
    }

    private async Task<JsonDocument> SendFoundryJsonAsync(
        HttpMethod method, Uri uri, object body, CancellationToken cancellationToken)
    {
        var token = await credential.GetTokenAsync(new TokenRequestContext(FoundryScopes), cancellationToken);
        using var request = new HttpRequestMessage(method, uri)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        using var response = await httpClient.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await LogFoundryFailureAsync(uri, response, cancellationToken);
            throw new HostedAgentException(HttpStatusCode.BadGateway,
                "Foundry could not complete the hosted agent request.");
        }

        var bytes = await ReadLimitedAsync(response, cancellationToken);
        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            throw new HostedAgentException(HttpStatusCode.BadGateway,
                "Foundry returned an invalid response.");
        }
    }

    private async Task LogFoundryFailureAsync(
        Uri uri, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? errorCode = null;
        string? errorMessage = null;
        var requestId = response.Headers.TryGetValues("x-ms-request-id", out var requestIds)
            ? requestIds.FirstOrDefault()
            : null;
        var bytes = await ReadLimitedAsync(response, cancellationToken);
        try
        {
            using var error = JsonDocument.Parse(bytes);
            if (error.RootElement.TryGetProperty("error", out var details) &&
                details.ValueKind == JsonValueKind.Object)
            {
                if (details.TryGetProperty("code", out var code) &&
                    code.ValueKind == JsonValueKind.String)
                    errorCode = code.GetString();
                if (details.TryGetProperty("message", out var message) &&
                    message.ValueKind == JsonValueKind.String)
                    errorMessage = message.GetString();
            }
        }
        catch (JsonException)
        {
            errorCode = "unparseable_error";
        }

        logger.LogWarning(
            "Foundry request to {EndpointHost} failed with HTTP {StatusCode}. Error code {ErrorCode}; request ID {RequestId}; message {ErrorMessage}",
            uri.Host, (int)response.StatusCode, errorCode, requestId, errorMessage);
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
                throw new HostedAgentException(HttpStatusCode.BadGateway,
                    "The agent response exceeded the supported size.");
            await buffer.WriteAsync(chunk.AsMemory(0, count), cancellationToken);
        }
        return buffer.ToArray();
    }
}

public sealed class HostedAgentException(HttpStatusCode statusCode, string safeMessage)
    : Exception(safeMessage)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}

public sealed class HostedToolExecutorException(
    HttpStatusCode statusCode, string safeMessage, string? wwwAuthenticate)
    : Exception(safeMessage)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
    public string? WwwAuthenticate { get; } = wwwAuthenticate;
}
