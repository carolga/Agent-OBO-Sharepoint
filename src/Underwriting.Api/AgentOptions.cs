namespace Underwriting.Api;

public sealed class AgentOptions
{
    public string ProjectEndpoint { get; set; } = "";
    public string PromptAgentName { get; set; } = "underwriting-sop-prompt";
    public string HostedAgentName { get; set; } = "underwriting-sop-hosted";

    public void Validate()
    {
        if (!Uri.TryCreate(ProjectEndpoint, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps ||
            !endpoint.Host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase) ||
            !endpoint.IsDefaultPort || !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment) ||
            !IsAgentName(PromptAgentName) || !IsAgentName(HostedAgentName))
            throw new InvalidOperationException("Foundry agent settings are invalid.");
    }

    public Uri PromptResponsesEndpoint =>
        new($"{ProjectEndpoint.TrimEnd('/')}/openai/v1/responses");

    public Uri HostedResponsesEndpoint =>
        new($"{ProjectEndpoint.TrimEnd('/')}/agents/{Uri.EscapeDataString(HostedAgentName)}/endpoint/protocols/openai/responses?api-version=v1");

    private static bool IsAgentName(string name) =>
        name.Length is > 0 and <= 64 &&
        name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
