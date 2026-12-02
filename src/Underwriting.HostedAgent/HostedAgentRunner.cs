using System.Net;
using System.Text.Json;
using Underwriting.Contracts;

namespace Underwriting.HostedAgent;

public sealed class HostedAgentRunner(IHostedResponsesClient foundry)
{
    private const int MaxRounds = 4;
    private const int MaxToolCalls = 3;

    public async Task<JsonElement> RunAsync(
        string question, string requestHandle, CancellationToken cancellationToken)
        => await RunAsync([new AgentMessage("user", question)], requestHandle, cancellationToken);

    public async Task<JsonElement> RunAsync(
        IReadOnlyList<AgentMessage> messages, string requestHandle, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestHandle) || requestHandle.Length > 128)
            throw new HostedAgentException(HttpStatusCode.BadRequest,
                "The hosted agent request is invalid.");

        var callIds = new HashSet<string>(StringComparer.Ordinal);
        var callsSeen = 0;
        var input = AgentConversation.ToInput(messages);
        var modelCalls = new List<ModelCallUsage>();

        for (var round = 0; round < MaxRounds; round++)
        {
            using var response = await foundry.CreateResponseAsync(input, cancellationToken);
            modelCalls.Add(ModelUsage.ReadResponse(response.RootElement));
            var calls = ReadFunctionCalls(response.RootElement);
            if (calls.Count == 0)
            {
                if (ReadString(response.RootElement, "status") != "completed")
                    throw new HostedAgentException(HttpStatusCode.BadGateway,
                        "Foundry returned an incomplete agent response.");
                return ModelUsage.AttachToHostedResponse(response.RootElement, modelCalls);
            }

            if (round == MaxRounds - 1)
                throw new HostedAgentException(HttpStatusCode.BadGateway,
                    "The hosted agent exceeded the supported function-call rounds.");

            var outputs = new List<object>(calls.Count);
            foreach (var call in calls)
            {
                if (call.CallId is null ||
                    !call.CallId.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
                    throw new HostedAgentException(HttpStatusCode.BadGateway,
                        "Foundry returned an invalid function-call identifier.");

                string output;
                if (!callIds.Add(call.CallId))
                {
                    output = """{"error":"duplicate_function_call"}""";
                }
                else if (callsSeen++ >= MaxToolCalls)
                {
                    output = """{"error":"function_call_limit_reached"}""";
                }
                else if (call.Name != Underwriting.Contracts.SopSearchFunction.Name)
                {
                    output = """{"error":"unsupported_function"}""";
                }
                else
                {
                    output = await foundry.ExecuteToolAsync(
                        requestHandle, call.Name, call.CallId, call.Arguments, cancellationToken);
                }
                outputs.Add(new { type = "function_call_output", call_id = call.CallId, output });
            }

            foreach (var item in response.RootElement.GetProperty("output").EnumerateArray())
                input.Add(item.Clone());
            input.AddRange(outputs);
        }

        throw new HostedAgentException(HttpStatusCode.BadGateway,
            "The hosted agent did not complete a response.");
    }

    private static List<FunctionCall> ReadFunctionCalls(JsonElement response)
    {
        var calls = new List<FunctionCall>();
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return calls;

        foreach (var item in output.EnumerateArray())
        {
            if (ReadString(item, "type") == "function_call")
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
