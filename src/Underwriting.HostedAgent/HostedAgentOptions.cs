namespace Underwriting.HostedAgent;

public sealed class HostedAgentOptions
{
    public string ProjectEndpoint { get; set; } = "";
    public string ModelDeployment { get; set; } = "";
    public string ToolExecutorBaseUrl { get; set; } = "";
    public string ApiClientId { get; set; } = "";

    public void Validate(bool allowLocalHttp = false)
    {
        if (!Uri.TryCreate(ProjectEndpoint, UriKind.Absolute, out var projectEndpoint) ||
            projectEndpoint.Scheme != Uri.UriSchemeHttps ||
            !projectEndpoint.Host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase) ||
            !projectEndpoint.IsDefaultPort || !string.IsNullOrEmpty(projectEndpoint.UserInfo) ||
            !string.IsNullOrEmpty(projectEndpoint.Query) || !string.IsNullOrEmpty(projectEndpoint.Fragment) ||
            string.IsNullOrWhiteSpace(ModelDeployment) ||
            !Uri.TryCreate(ToolExecutorBaseUrl, UriKind.Absolute, out var toolEndpoint) ||
            !(toolEndpoint.Scheme == Uri.UriSchemeHttps && toolEndpoint.IsDefaultPort ||
              allowLocalHttp && toolEndpoint.Scheme == Uri.UriSchemeHttp && toolEndpoint.IsLoopback) ||
            !string.IsNullOrEmpty(toolEndpoint.UserInfo) ||
            !string.IsNullOrEmpty(toolEndpoint.Query) || !string.IsNullOrEmpty(toolEndpoint.Fragment) ||
            !Guid.TryParse(ApiClientId, out _))
            throw new InvalidOperationException("Hosted agent settings are invalid.");
    }

    public Uri ResponsesEndpoint => new($"{ProjectEndpoint.TrimEnd('/')}/openai/v1/responses");
    public Uri ToolExecutorEndpoint => new($"{ToolExecutorBaseUrl.TrimEnd('/')}/api/tools/search");
}
