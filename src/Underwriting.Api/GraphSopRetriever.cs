using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Identity.Client;

namespace Underwriting.Api;

public sealed record SopResult(string Title, string Url, string Content, string? ItemId = null);

public sealed class GraphFailure(int statusCode, string safeMessage) : Exception(safeMessage)
{
    public int StatusCode { get; } = statusCode;
    public string SafeMessage { get; } = safeMessage;
}

public sealed class GraphClaimsChallenge(string claims) : Exception("Additional sign-in is required.")
{
    public string Claims { get; } = claims;
}

public sealed class GraphSopRetriever(HttpClient graph, HttpClient download, PocSettings settings,
    ILogger<GraphSopRetriever> logger)
{
    private const int MaxBytes = 65536;
    private static readonly Uri GraphRoot = new("https://graph.microsoft.com/v1.0/");
    private readonly Uri _library = new(settings.LibraryUrl.TrimEnd('/'));

    public async Task VerifyAccessAsync(
        IReadOnlyCollection<string> itemIds,
        Func<string?, CancellationToken, Task<string>> acquireToken,
        CancellationToken cancellationToken,
        string correlationId = "")
    {
        if (itemIds.Count == 0)
            return;
        Task<string> AcquireToken(string? claims, CancellationToken tokenCancellation) =>
            AcquireDelegatedGraphTokenAsync(acquireToken, claims, correlationId, tokenCancellation);
        var token = new TokenState(await AcquireToken(null, cancellationToken));
        foreach (var itemId in itemIds.Distinct(StringComparer.Ordinal))
            _ = await ReadFileAsync(settings.LibraryDriveId, itemId, AcquireToken, token, cancellationToken,
                correlationId);
        logger.LogInformation(
            "History source reauthorization completed for correlation {CorrelationId}; verifiedSourceCount {SourceCount}.",
            correlationId, itemIds.Distinct(StringComparer.Ordinal).Count());
    }

    public async Task<IReadOnlyList<SopResult>> SearchAsync(
        string query, Func<string?, CancellationToken, Task<string>> acquireToken, CancellationToken cancellation,
        string correlationId = "")
    {
        if (!SearchQuery.IsValid(query))
            throw new ArgumentException("Invalid search query.", nameof(query));
        Task<string> AcquireToken(string? claims, CancellationToken tokenCancellation) =>
            AcquireDelegatedGraphTokenAsync(acquireToken, claims, correlationId, tokenCancellation);
        var token = new TokenState(await AcquireToken(null, cancellation));
        var drivesUri = new Uri(GraphRoot, $"sites/{Uri.EscapeDataString(settings.SiteId)}/drives");
        var driveId = await FindDriveAsync(drivesUri, AcquireToken, token, cancellation, correlationId);

        var payload = JsonSerializer.Serialize(new
        {
            requests = new[]
            {
                new
                {
                    entityTypes = new[] { "driveItem" },
                    query = new { queryString = $"{query.Trim()} Path:\"{_library.AbsoluteUri}/*\"" },
                    from = 0,
                    size = 25
                }
            }
        });
        using var search = await SendGraphAsync(HttpMethod.Post, new Uri(GraphRoot, "search/query"),
            payload, AcquireToken, token, cancellation, correlationId);
        using var body = await ReadJsonAsync(search, cancellation);
        var results = new List<SopResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (!body.RootElement.TryGetProperty("value", out var responses) || responses.ValueKind != JsonValueKind.Array)
            throw new GraphFailure(502, "Graph returned an unexpected search response.");
        foreach (var response in responses.EnumerateArray())
        {
            if (!response.TryGetProperty("hitsContainers", out var containers) || containers.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var container in containers.EnumerateArray())
            {
                if (!container.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var hit in hits.EnumerateArray())
                {
                    if (!hit.TryGetProperty("resource", out var item) || item.ValueKind != JsonValueKind.Object)
                        throw new GraphFailure(502, "Graph returned an unverifiable search result.");
                    if (!item.TryGetProperty("parentReference", out var parent) || parent.ValueKind != JsonValueKind.Object)
                        throw new GraphFailure(502, "Graph returned a result without library identity.");
                    var itemDrive = ReadString(parent, "driveId");
                    if (itemDrive is null)
                        throw new GraphFailure(502, "Graph returned a result without library identity.");
                    if (!string.Equals(itemDrive, driveId, StringComparison.Ordinal))
                        continue;
                    var site = ReadString(parent, "siteId");
                    if (site is not null && !string.Equals(site, settings.SiteId, StringComparison.OrdinalIgnoreCase))
                        throw new GraphFailure(502, "Graph returned an inconsistent site identity.");
                    var id = ReadString(item, "id")
                        ?? throw new GraphFailure(502, "Graph returned a result without a verifiable file ID.");
                    if (seen.Add(id))
                        results.Add(await ReadFileAsync(driveId, id, AcquireToken, token, cancellation,
                            correlationId));
                    if (results.Count == 10)
                    {
                        LogSearchCompleted(correlationId, results.Count);
                        return results;
                    }
                }
            }
        }
        LogSearchCompleted(correlationId, results.Count);
        return results;
    }

    private async Task<string> FindDriveAsync(Uri uri, Func<string?, CancellationToken, Task<string>> acquire,
        TokenState token, CancellationToken cancellation, string correlationId)
    {
        var matches = new List<string>();
        for (var page = 0; page < 10; page++)
        {
            using var response = await SendGraphAsync(HttpMethod.Get, uri, null, acquire, token, cancellation,
                correlationId);
            using var body = await ReadJsonAsync(response, cancellation);
            if (!body.RootElement.TryGetProperty("value", out var drives) || drives.ValueKind != JsonValueKind.Array)
                throw new GraphFailure(502, "Graph returned an unexpected library listing.");
            foreach (var drive in drives.EnumerateArray())
            {
                var url = ReadString(drive, "webUrl");
                if (url is not null && IsLibraryUrl(url, false))
                    matches.Add(ReadString(drive, "id") ?? throw new GraphFailure(502, "The library has no drive ID."));
            }
            var next = ReadString(body.RootElement, "@odata.nextLink");
            if (next is null)
            {
                if (matches.Count != 1 ||
                    !string.Equals(matches[0], settings.LibraryDriveId, StringComparison.Ordinal))
                    throw new GraphFailure(403, "The approved SharePoint library could not be uniquely resolved for this user.");
                logger.LogDebug("Resolved the approved SharePoint library for correlation {CorrelationId}.",
                    correlationId);
                return matches[0];
            }
            if (!Uri.TryCreate(next, UriKind.Absolute, out uri!) || !IsGraphUri(uri))
                throw new GraphFailure(502, "Graph returned an invalid pagination link.");
        }
        throw new GraphFailure(502, "The SharePoint library listing exceeded the page limit.");
    }

    private async Task<SopResult> ReadFileAsync(string driveId, string itemId,
        Func<string?, CancellationToken, Task<string>> acquire, TokenState token, CancellationToken cancellation,
        string correlationId)
    {
        var itemPath = $"drives/{Uri.EscapeDataString(driveId)}/items/{Uri.EscapeDataString(itemId)}";
        using var metadata = await SendGraphAsync(HttpMethod.Get,
            new Uri(GraphRoot, itemPath + "?$select=id,name,webUrl,parentReference,file,size"),
            null, acquire, token, cancellation, correlationId);
        using var body = await ReadJsonAsync(metadata, cancellation);
        var item = body.RootElement;
        var name = ReadString(item, "name");
        var url = ReadString(item, "webUrl");
        if (ReadString(item, "id") != itemId || name is null || url is null ||
            !item.TryGetProperty("parentReference", out var parent) ||
            ReadString(parent, "driveId") != driveId || !IsLibraryUrl(url, true) ||
            !item.TryGetProperty("file", out _) ||
            !name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            throw new GraphFailure(502, "A search result could not be verified as a supported file in the approved library.");
        if (item.TryGetProperty("size", out var size) && size.TryGetInt64(out var length) && length > MaxBytes)
            throw new GraphFailure(422, "A matching document exceeds the supported size.");

        using var response = await SendGraphAsync(HttpMethod.Get, new Uri(GraphRoot, itemPath + "/content"),
            null, acquire, token, cancellation, correlationId, allowRedirect: true);
        var location = response.Headers.Location;
        if (response.StatusCode != HttpStatusCode.Found || location is null || !location.IsAbsoluteUri ||
            location.Scheme != Uri.UriSchemeHttps ||
            !location.IsDefaultPort || !string.IsNullOrEmpty(location.UserInfo) ||
            !string.Equals(location.Host, _library.Host, StringComparison.OrdinalIgnoreCase))
            throw new GraphFailure(502, "Graph returned an unsupported file download response.");
        using var request = new HttpRequestMessage(HttpMethod.Get, location);
        using var file = await download.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        if (!file.IsSuccessStatusCode)
            throw new GraphFailure(502, "An authorized file could not be downloaded.");
        if (file.Content.Headers.ContentLength > MaxBytes)
            throw new GraphFailure(422, "A matching document exceeds the supported size.");
        await using var stream = await file.Content.ReadAsStreamAsync(cancellation);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, cancellation)) > 0)
        {
            if (buffer.Length + count > MaxBytes)
                throw new GraphFailure(422, "A matching document exceeds the supported size.");
            buffer.Write(chunk, 0, count);
        }
        try
        {
            var text = new UTF8Encoding(false, true).GetString(buffer.ToArray()).TrimStart('\uFEFF');
            logger.LogInformation(
                "Delegated Graph file content read completed for correlation {CorrelationId}; sourceKey {SourceKey}.",
                correlationId, DiagnosticSourceKey.Create(itemId));
            return new SopResult(name, url, text, itemId);
        }
        catch (DecoderFallbackException)
        {
            throw new GraphFailure(422, "A matching document is not valid UTF-8 text.");
        }
    }

    private async Task<HttpResponseMessage> SendGraphAsync(HttpMethod method, Uri uri, string? json,
        Func<string?, CancellationToken, Task<string>> acquire, TokenState token, CancellationToken cancellation,
        string correlationId, bool allowRedirect = false)
    {
        if (!IsGraphUri(uri))
            throw new GraphFailure(502, "An invalid Graph endpoint was rejected.");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
            if (json is not null)
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await graph.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                var claims = WwwAuthenticateParameters.GetClaimChallengeFromResponseHeaders(response.Headers);
                if (ClaimsChallenge.IsValid(claims))
                {
                    logger.LogInformation(
                        "Graph returned a claims challenge for correlation {CorrelationId}; operation {Operation}.",
                        correlationId, GraphOperation(uri));
                    response.Dispose();
                    if (attempt != 0)
                        throw new GraphClaimsChallenge(claims!);
                    token.Value = await acquire(claims, cancellation);
                    continue;
                }
            }
            if (response.IsSuccessStatusCode || (allowRedirect && response.StatusCode == HttpStatusCode.Found))
                return response;
            var status = response.StatusCode;
            logger.LogWarning(
                "Graph request failed for correlation {CorrelationId}; operation {Operation}; statusCode {StatusCode}.",
                correlationId, GraphOperation(uri), (int)status);
            response.Dispose();
            throw new GraphFailure(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? 403 : 502,
                status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? "Graph denied access; verify the user's consent and SharePoint permissions."
                    : "Graph could not complete the request.");
        }
        throw new GraphFailure(403, "Graph authorization failed after a claims challenge.");
    }

    private async Task<string> AcquireDelegatedGraphTokenAsync(
        Func<string?, CancellationToken, Task<string>> acquire,
        string? claims,
        string correlationId,
        CancellationToken cancellationToken)
    {
        try
        {
            var token = await acquire(claims, cancellationToken);
            logger.LogInformation(
                "Delegated Graph token acquisition completed for correlation {CorrelationId}.",
                correlationId);
            return token;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                "Delegated Graph token acquisition failed for correlation {CorrelationId}; errorType {ErrorType}.",
                correlationId, exception.GetType().Name);
            throw;
        }
    }

    private void LogSearchCompleted(string correlationId, int sourceCount) =>
        logger.LogInformation(
            "Graph SOP search completed for correlation {CorrelationId}; verifiedSourceCount {SourceCount}.",
            correlationId, sourceCount);

    private static string GraphOperation(Uri uri)
    {
        if (uri.AbsolutePath.EndsWith("/search/query", StringComparison.Ordinal))
            return "Search";
        if (uri.AbsolutePath.EndsWith("/content", StringComparison.Ordinal))
            return "ContentRead";
        return uri.AbsolutePath.Contains("/items/", StringComparison.Ordinal)
            ? "FileMetadataRead"
            : "LibraryListing";
    }

    private bool IsLibraryUrl(string value, bool file)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, _library.Host, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        var root = Uri.UnescapeDataString(_library.AbsolutePath).TrimEnd('/');
        var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/');
        return file ? path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)
            : string.Equals(path, root, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGraphUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        string.Equals(uri.Host, "graph.microsoft.com", StringComparison.OrdinalIgnoreCase) &&
        uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
        uri.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal);

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellation) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellation), cancellationToken: cancellation);

    private sealed class TokenState(string value)
    {
        public string Value { get; set; } = value;
    }
}
