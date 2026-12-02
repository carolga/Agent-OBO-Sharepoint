using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Underwriting.Contracts;

namespace Underwriting.PromptAgent.Publisher;

public sealed record PromptAgentManifest(string? Name, string? ModelDeploymentEnvironmentVariable);

public sealed record PromptAgentPublishSettings(Uri ProjectEndpoint, string AgentName, string ModelDeployment)
{
    public static PromptAgentPublishSettings FromEnvironment(PromptAgentManifest manifest)
    {
        var modelVariable = manifest.ModelDeploymentEnvironmentVariable;
        if (string.IsNullOrWhiteSpace(modelVariable))
            throw new InvalidOperationException("The manifest must name the model deployment environment variable.");

        return Create(manifest, Environment.GetEnvironmentVariable("AZURE_AI_PROJECT_ENDPOINT"),
            Environment.GetEnvironmentVariable(modelVariable));
    }

    public static PromptAgentPublishSettings Create(PromptAgentManifest manifest, string? projectEndpoint, string? model)
    {
        if (string.IsNullOrWhiteSpace(manifest.Name) ||
            !Regex.IsMatch(manifest.Name, @"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$",
                RegexOptions.CultureInvariant))
            throw new InvalidOperationException("The manifest must contain a valid Foundry agent name.");
        if (!Uri.TryCreate(projectEndpoint, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps || !endpoint.IsDefaultPort ||
            !endpoint.Host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) ||
            !string.IsNullOrEmpty(endpoint.Fragment) ||
            !Regex.IsMatch(endpoint.AbsolutePath, @"^/api/projects/[^/]+/?$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("AZURE_AI_PROJECT_ENDPOINT must be a valid HTTPS Foundry project endpoint.");
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException(
                $"Set the model deployment environment variable '{manifest.ModelDeploymentEnvironmentVariable}'.");

        return new PromptAgentPublishSettings(endpoint, manifest.Name, model.Trim());
    }
}

public sealed record PublishedPromptAgent(string Name, string Version);
public sealed record PromptAgentComparison(string Name, string Version, IReadOnlyList<string> Differences)
{
    public bool Matches => Differences.Count == 0;
}

public sealed class PromptAgentPublisher(HttpClient httpClient, TokenCredential credential)
{
    private static readonly string[] FoundryScopes = ["https://ai.azure.com/.default"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<PublishedPromptAgent> PublishAsync(
        PromptAgentPublishSettings settings, CancellationToken cancellationToken)
    {
        var endpoint = new Uri($"{settings.ProjectEndpoint.AbsoluteUri.TrimEnd('/')}/agents/" +
            $"{Uri.EscapeDataString(settings.AgentName)}/versions?api-version=v1");
        var token = await credential.GetTokenAsync(new TokenRequestContext(FoundryScopes), cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new { definition = CreateDefinition(settings) })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw CreateRequestException("publish", response);

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (!root.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() != settings.AgentName ||
            !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(version.GetString()))
            throw new InvalidOperationException("Foundry returned an invalid agent version response; check the project before retrying.");
        return new PublishedPromptAgent(name.GetString()!, version.GetString()!);
    }

    public async Task<PromptAgentComparison> CompareAsync(
        PromptAgentPublishSettings settings, string version, CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(version, @"^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant))
            throw new ArgumentException("The Foundry agent version must be a non-empty version identifier.", nameof(version));

        var endpoint = new Uri($"{settings.ProjectEndpoint.AbsoluteUri.TrimEnd('/')}/agents/" +
            $"{Uri.EscapeDataString(settings.AgentName)}/versions/{Uri.EscapeDataString(version)}?api-version=v1");
        var token = await credential.GetTokenAsync(new TokenRequestContext(FoundryScopes), cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw CreateRequestException("read", response);

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (!root.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() != settings.AgentName ||
            !root.TryGetProperty("version", out var remoteVersion) ||
            remoteVersion.ValueKind != JsonValueKind.String || remoteVersion.GetString() != version ||
            !root.TryGetProperty("definition", out var remoteDefinition) ||
            remoteDefinition.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(
                "Foundry returned an invalid agent version response; check the project and version before retrying.");

        var localDefinition = CreateDefinition(settings);
        var differences = new List<string>();
        CompareStringProperty("kind", localDefinition, remoteDefinition, differences);
        CompareStringProperty("model", localDefinition, remoteDefinition, differences);
        CompareStringProperty("instructions", localDefinition, remoteDefinition, differences);
        if (!HasEqualProperty("tools", localDefinition, remoteDefinition))
            differences.Add("tools");

        return new PromptAgentComparison(name.GetString()!, remoteVersion.GetString()!, differences);
    }

    private static JsonElement CreateDefinition(PromptAgentPublishSettings settings) =>
        JsonSerializer.SerializeToElement(new
        {
            kind = "prompt",
            model = settings.ModelDeployment,
            instructions = SopSearchFunction.Instructions,
            tools = new[] { SopSearchFunction.Definition }
        }, JsonOptions);

    private static void CompareStringProperty(
        string property, JsonElement expected, JsonElement actual, ICollection<string> differences)
    {
        if (!HasEqualProperty(property, expected, actual))
            differences.Add(property);
    }

    private static bool HasEqualProperty(string property, JsonElement expected, JsonElement actual) =>
        expected.TryGetProperty(property, out var expectedValue) &&
        actual.TryGetProperty(property, out var actualValue) &&
        (expectedValue.ValueKind == JsonValueKind.String
            ? actualValue.ValueKind == JsonValueKind.String &&
              expectedValue.GetString() == actualValue.GetString()
            : JsonElement.DeepEquals(expectedValue, actualValue));

    private static HttpRequestException CreateRequestException(string operation, HttpResponseMessage response)
    {
        var details = new List<string>();
        AddSafeHeader(response, "x-ms-error-code", "error code", details);
        AddSafeHeader(response, "x-ms-request-id", "request ID", details);
        var suffix = details.Count == 0 ? "" : $" ({string.Join(", ", details)})";
        return new HttpRequestException(
            $"Foundry rejected the Prompt Agent {operation} request with HTTP {(int)response.StatusCode}{suffix}.",
            null, response.StatusCode);
    }

    private static void AddSafeHeader(
        HttpResponseMessage response, string headerName, string label, ICollection<string> details)
    {
        if (response.Headers.TryGetValues(headerName, out var values))
        {
            var value = values.FirstOrDefault();
            if (value is not null && Regex.IsMatch(value, @"^[A-Za-z0-9_.-]{1,80}$", RegexOptions.CultureInvariant))
                details.Add($"{label} {value}");
        }
    }
}
