using Underwriting.Contracts;

namespace Underwriting.Api;

public sealed class HostedToolExecutor(
    HostedToolRequestStore requestStore,
    ISopSearchTool sopTool,
    ILogger<HostedToolExecutor> logger)
{
    public async Task<string> ExecuteAsync(
        string handle,
        string? functionName,
        string? callId,
        string? arguments,
        CancellationToken cancellationToken)
    {
        var supportedFunction = functionName == SopSearchFunction.Name;
        var validArguments = SopSearchFunction.TryParseArguments(arguments, out var query);
        return await requestStore.ExecuteOnceAsync(
            handle,
            callId ?? "",
            HostedToolRequestStore.Fingerprint(functionName, arguments),
            async (context, cancellation) =>
            {
                logger.LogInformation(
                    "Hosted agent tool callback received for correlation {CorrelationId}; supportedFunction {SupportedFunction}; argumentsValid {ArgumentsValid}.",
                    context.CorrelationId, supportedFunction, validArguments);
                if (!supportedFunction)
                    return new HostedToolOutput("""{"error":"unsupported_function"}""", []);
                if (!validArguments)
                    return new HostedToolOutput("""{"error":"invalid_arguments"}""", []);

                var search = await sopTool.SearchAsync(
                    query, context.UserAssertion, cancellation, context.CorrelationId);
                logger.LogInformation(
                    "Hosted agent tool execution completed for correlation {CorrelationId}; sourceCount {SourceCount}.",
                    context.CorrelationId, search.Documents.Count);
                return new HostedToolOutput(UserSopTool.Serialize(search), search.Documents);
            },
            cancellationToken);
    }
}
