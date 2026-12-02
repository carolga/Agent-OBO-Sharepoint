using System.Net;
using System.Text;
using Underwriting.Api;
using Microsoft.Extensions.Logging.Abstractions;

namespace Underwriting.UnitTests;

public class GraphSopRetrieverTests
{
    private static readonly PocSettings Settings = new()
    {
        SiteId = "tenant.sharepoint.com,site,web",
        LibraryDriveId = "approved-drive",
        LibraryUrl = "https://tenant.sharepoint.com/underwriters%20SOP"
    };

    [Fact]
    public async Task HistoryReauthorizationRequiresFreshDelegatedContentRead()
    {
        var requests = new List<string>();
        using var graph = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal("fresh-user-token", request.Headers.Authorization?.Parameter);
            requests.Add(request.RequestUri!.AbsolutePath);
            return request.RequestUri.AbsolutePath.EndsWith("/content")
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : Json("""{"id":"item","name":"sop.txt","webUrl":"https://tenant.sharepoint.com/underwriters%20SOP/sop.txt","parentReference":{"driveId":"approved-drive"},"file":{},"size":12}""");
        }));
        using var download = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Must not download.")));
        var retriever = new GraphSopRetriever(graph, download, Settings, NullLogger<GraphSopRetriever>.Instance);
        var error = await Assert.ThrowsAsync<GraphFailure>(() => retriever.VerifyAccessAsync(
            ["item"], (_, _) => Task.FromResult("fresh-user-token"), default));
        Assert.Equal(403, error.StatusCode);
        Assert.Equal("/v1.0/drives/approved-drive/items/item/content", requests[^1]);
        Assert.DoesNotContain(requests, path => path.Contains("search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReturnsOnlyVerifiedFileAfterDelegatedReadWithoutForwardingToken()
    {
        var downloads = 0;
        using var graph = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal("graph-token", request.Headers.Authorization?.Parameter);
            return request.RequestUri!.AbsolutePath switch
            {
                var p when p.EndsWith("/drives") => Json("""{"value":[{"id":"approved-drive","webUrl":"https://tenant.sharepoint.com/underwriters%20SOP"}]}"""),
                "/v1.0/search/query" => Json("""{"value":[{"hitsContainers":[{"hits":[{"resource":{"id":"item","parentReference":{"driveId":"approved-drive"}}},{"resource":{"id":"other","parentReference":{"driveId":"other-drive"}}}]}]}]}"""),
                "/v1.0/drives/approved-drive/items/item" => Json("""{"id":"item","name":"sop.txt","webUrl":"https://tenant.sharepoint.com/underwriters%20SOP/Shared/sop.txt","parentReference":{"driveId":"approved-drive"},"file":{},"size":12}"""),
                "/v1.0/drives/approved-drive/items/item/content" => Redirect("https://tenant.sharepoint.com/download?secret=hidden"),
                _ => throw new InvalidOperationException("Unexpected Graph request.")
            };
        }));
        using var download = new HttpClient(new StubHandler(request =>
        {
            downloads++;
            Assert.Null(request.Headers.Authorization);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("test content") };
        }));
        var retriever = new GraphSopRetriever(graph, download, Settings, NullLogger<GraphSopRetriever>.Instance);
        var results = await retriever.SearchAsync("income", (_, _) => Task.FromResult("graph-token"), default);
        var result = Assert.Single(results);
        Assert.Equal("sop.txt", result.Title);
        Assert.Equal("test content", result.Content);
        Assert.DoesNotContain("secret", result.Url);
        Assert.Equal(1, downloads);
    }

    [Fact]
    public async Task DeniedFileReadFailsWithoutReturningItsTitleOrContent()
    {
        using var graph = new HttpClient(new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("/drives") => Json("""{"value":[{"id":"approved-drive","webUrl":"https://tenant.sharepoint.com/underwriters%20SOP"}]}"""),
            "/v1.0/search/query" => Json("""{"value":[{"hitsContainers":[{"hits":[{"resource":{"id":"item","parentReference":{"driveId":"approved-drive"}}}]}]}]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        }));
        using var download = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Must not download.")));
        var retriever = new GraphSopRetriever(graph, download, Settings, NullLogger<GraphSopRetriever>.Instance);
        var error = await Assert.ThrowsAsync<GraphFailure>(() =>
            retriever.SearchAsync("income", (_, _) => Task.FromResult("token"), default));
        Assert.Equal(403, error.StatusCode);
        Assert.DoesNotContain("item", error.SafeMessage);
    }

    [Fact]
    public async Task RetriesGraphOnceWithClaimsAndFreshDelegatedToken()
    {
        const string claims = "{\"access_token\":{\"acrs\":{\"value\":\"c1\"}}}";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(claims));
        var calls = 0;
        using var graph = new HttpClient(new StubHandler(request =>
        {
            calls++;
            if (calls == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                response.Headers.TryAddWithoutValidation("WWW-Authenticate",
                    $"Bearer authorization_uri=\"https://login.microsoftonline.com/tenant/oauth2/authorize\", error=\"insufficient_claims\", claims=\"{encoded}\"");
                return response;
            }
            if (calls == 2)
            {
                Assert.Equal("fresh", request.Headers.Authorization?.Parameter);
                return Json("""{"value":[{"id":"approved-drive","webUrl":"https://tenant.sharepoint.com/underwriters%20SOP"}]}""");
            }
            Assert.Equal("fresh", request.Headers.Authorization?.Parameter);
            return Json("""{"value":[{"hitsContainers":[]}]}""");
        }));
        using var download = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Must not download.")));
        var retriever = new GraphSopRetriever(graph, download, Settings, NullLogger<GraphSopRetriever>.Instance);
        var challenges = new List<string?>();
        var results = await retriever.SearchAsync("income", (challenge, _) =>
        {
            challenges.Add(challenge);
            return Task.FromResult(challenge is null ? "initial" : "fresh");
        }, default);
        Assert.Empty(results);
        Assert.Equal([null, claims], challenges);
    }

    [Fact]
    public async Task RepeatedClaimsChallengeIsReturnedAfterOneRetry()
    {
        const string claims = "{\"access_token\":{\"acrs\":{\"value\":\"c1\"}}}";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(claims));
        var calls = 0;
        using var graph = new HttpClient(new StubHandler(_ =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            response.Headers.TryAddWithoutValidation("WWW-Authenticate",
                $"Bearer authorization_uri=\"https://login.microsoftonline.com/tenant/oauth2/authorize\", error=\"insufficient_claims\", claims=\"{encoded}\"");
            return response;
        }));
        using var download = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Must not download.")));
        var retriever = new GraphSopRetriever(graph, download, Settings, NullLogger<GraphSopRetriever>.Instance);
        var error = await Assert.ThrowsAsync<GraphClaimsChallenge>(() =>
            retriever.SearchAsync("income", (_, _) => Task.FromResult("token"), default));
        Assert.Equal(claims, error.Claims);
        Assert.Equal(2, calls);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Redirect(string url)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(url);
        return response;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
