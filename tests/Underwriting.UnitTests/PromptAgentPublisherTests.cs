using System.Net;
using System.Text.Json;
using Azure.Core;
using Underwriting.Contracts;
using Underwriting.PromptAgent.Publisher;

namespace Underwriting.UnitTests;

public class PromptAgentPublisherTests
{
    private static readonly PromptAgentManifest Manifest = new("underwriting-sop-prompt", "MODEL_NAME");

    [Fact]
    public async Task PublishesSharedInstructionsAndToolAsPromptDefinition()
    {
        var handler = new StubHandler("""{"name":"underwriting-sop-prompt","version":"4"}""");
        using var http = new HttpClient(handler);
        var publisher = new PromptAgentPublisher(http, new TestCredential());
        var settings = PromptAgentPublishSettings.Create(
            Manifest, "https://example.services.ai.azure.com/api/projects/test", "gpt-5-2");

        var result = await publisher.PublishAsync(settings, default);

        Assert.Equal("4", result.Version);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("https://example.services.ai.azure.com/api/projects/test/agents/underwriting-sop-prompt/versions?api-version=v1", handler.Url);
        using var request = JsonDocument.Parse(handler.Body!);
        var definition = request.RootElement.GetProperty("definition");
        Assert.Equal("prompt", definition.GetProperty("kind").GetString());
        Assert.Equal("gpt-5-2", definition.GetProperty("model").GetString());
        Assert.Equal(SopSearchFunction.Instructions, definition.GetProperty("instructions").GetString());
        Assert.True(JsonElement.DeepEquals(SopSearchFunction.Definition, definition.GetProperty("tools")[0]));
    }

    [Theory]
    [InlineData(null, "gpt-5-2")]
    [InlineData("https://example.services.ai.azure.com/api/projects/test", null)]
    [InlineData("https://example.com/api/projects/test", "gpt-5-2")]
    [InlineData("https://example.services.ai.azure.com/api/projects/test?redirect=1", "gpt-5-2")]
    public void RejectsMissingOrUnsafeConfiguration(string? endpoint, string? model)
    {
        Assert.Throws<InvalidOperationException>(() => PromptAgentPublishSettings.Create(Manifest, endpoint, model));
    }

    [Fact]
    public async Task FailsWhenFoundryRejectsPublishing()
    {
        var handler = new StubHandler("not published", HttpStatusCode.Forbidden, requestId: "request-123");
        using var http = new HttpClient(handler);
        var publisher = new PromptAgentPublisher(http, new TestCredential());
        var settings = PromptAgentPublishSettings.Create(
            Manifest, "https://example.services.ai.azure.com/api/projects/test", "gpt-5-2");

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => publisher.PublishAsync(settings, default));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Contains("request ID request-123", error.Message);
        Assert.DoesNotContain("not published", error.Message);
    }

    [Fact]
    public async Task ComparesSelectedLocalFieldsWithTheRequestedRemoteVersion()
    {
        var response = VersionResponse("4", "gpt-5-2");
        var handler = new StubHandler(response);
        using var http = new HttpClient(handler);
        var publisher = new PromptAgentPublisher(http, new TestCredential());
        var settings = PromptAgentPublishSettings.Create(
            Manifest, "https://example.services.ai.azure.com/api/projects/test", "gpt-5-2");

        var result = await publisher.CompareAsync(settings, "4", default);

        Assert.True(result.Matches);
        Assert.Empty(result.Differences);
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal(
            "https://example.services.ai.azure.com/api/projects/test/agents/underwriting-sop-prompt/versions/4?api-version=v1",
            handler.Url);
    }

    [Fact]
    public async Task ReportsDefinitionDriftWithoutPrintingPromptContent()
    {
        var handler = new StubHandler(VersionResponse("4", "other-model"));
        using var http = new HttpClient(handler);
        var publisher = new PromptAgentPublisher(http, new TestCredential());
        var settings = PromptAgentPublishSettings.Create(
            Manifest, "https://example.services.ai.azure.com/api/projects/test", "gpt-5-2");

        var result = await publisher.CompareAsync(settings, "4", default);

        Assert.False(result.Matches);
        Assert.Equal(["model"], result.Differences);
    }

    [Fact]
    public async Task RejectsUnsafeVersionIdentifiersBeforeMakingARequest()
    {
        var handler = new StubHandler("{}");
        using var http = new HttpClient(handler);
        var publisher = new PromptAgentPublisher(http, new TestCredential());
        var settings = PromptAgentPublishSettings.Create(
            Manifest, "https://example.services.ai.azure.com/api/projects/test", "gpt-5-2");

        await Assert.ThrowsAsync<ArgumentException>(() => publisher.CompareAsync(settings, "../latest", default));
        Assert.Null(handler.Method);
    }

    private static string VersionResponse(string version, string model) => JsonSerializer.Serialize(new
    {
        name = "underwriting-sop-prompt",
        version,
        definition = new
        {
            kind = "prompt",
            model,
            instructions = SopSearchFunction.Instructions,
            tools = new[] { SopSearchFunction.Definition }
        }
    });

    private sealed class StubHandler(
        string response,
        HttpStatusCode status = HttpStatusCode.OK,
        string? requestId = null) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? Url { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Url = request.RequestUri!.ToString();
            if (request.Content is not null)
                Body = await request.Content.ReadAsStringAsync(cancellationToken);
            var result = new HttpResponseMessage(status) { Content = new StringContent(response) };
            if (requestId is not null)
                result.Headers.TryAddWithoutValidation("x-ms-request-id", requestId);
            return result;
        }
    }

    private sealed class TestCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("test-token", DateTimeOffset.UtcNow.AddMinutes(5));

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
