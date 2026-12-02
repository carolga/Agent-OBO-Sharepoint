using System.Text.Json;
using Microsoft.Identity.Client;
using Underwriting.Contracts;

namespace Underwriting.Api;

public interface ISopSearchTool
{
    Task<SopSearchOutput> SearchAsync(string query, string userAssertion, CancellationToken cancellationToken,
        string correlationId = "");
    Task VerifyAccessAsync(IReadOnlyCollection<string> itemIds, string userAssertion,
        CancellationToken cancellationToken, string correlationId = "");
}

public sealed class UserSopTool(
    GraphSopRetriever retriever,
    IConfidentialClientApplication confidentialClient,
    ILogger<UserSopTool> logger) : ISopSearchTool
{
    private const int MaxDocuments = 3;
    private const int MaxExcerptCharacters = 1800;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<SopSearchOutput> SearchAsync(
        string query, string userAssertion, CancellationToken cancellationToken, string correlationId = "")
    {
        if (!SopSearchFunction.IsValidQuery(query))
            throw new ArgumentException("The SOP search query is invalid.", nameof(query));
        if (string.IsNullOrWhiteSpace(userAssertion))
            throw new ArgumentException("A validated user assertion is required.", nameof(userAssertion));

        var matches = await retriever.SearchAsync(query,
            (claims, cancellation) => AcquireGraphTokenAsync(userAssertion, claims, cancellation), cancellationToken,
            correlationId);
        var citations = matches.Take(MaxDocuments).Select(result => new SopCitation(
            result.Title,
            result.Url,
            result.Content.Length <= MaxExcerptCharacters
                ? result.Content
                : result.Content[..MaxExcerptCharacters], result.ItemId)).ToArray();
        logger.LogInformation(
            "Agent tool results prepared for correlation {CorrelationId}; sourceCount {SourceCount}; sourceKeys {SourceKeys}.",
            correlationId, citations.Length,
            citations.Select(citation => citation.ItemId).OfType<string>()
                .Select(DiagnosticSourceKey.Create).ToArray());
        return new SopSearchOutput(citations);
    }

    public static string Serialize(SopSearchOutput output) =>
        JsonSerializer.Serialize(output, JsonOptions);

    public Task VerifyAccessAsync(
        IReadOnlyCollection<string> itemIds, string userAssertion, CancellationToken cancellationToken,
        string correlationId = "") =>
        retriever.VerifyAccessAsync(itemIds,
            (claims, cancellation) => AcquireGraphTokenAsync(userAssertion, claims, cancellation), cancellationToken,
            correlationId);

    private async Task<string> AcquireGraphTokenAsync(
        string assertion, string? claims, CancellationToken cancellationToken)
    {
        var request = confidentialClient.AcquireTokenOnBehalfOf(
            ["https://graph.microsoft.com/.default"], new UserAssertion(assertion));
        if (!string.IsNullOrEmpty(claims))
            request = request.WithClaims(claims);
        return (await request.ExecuteAsync(cancellationToken)).AccessToken;
    }
}
