using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Identity.Client;
using Microsoft.Identity.Web;
using Microsoft.Net.Http.Headers;
using Underwriting.Api;

var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration.GetSection("Poc").Get<PocSettings>()
    ?? throw new InvalidOperationException("POC settings are required.");
settings.Validate();
var tenantId = builder.Configuration["AzureAd:TenantId"]
    ?? throw new InvalidOperationException("Tenant ID is required.");
var clientId = builder.Configuration["AzureAd:ClientId"]
    ?? throw new InvalidOperationException("API client ID is required.");
if (!Guid.TryParse(tenantId, out _))
    throw new InvalidOperationException("AzureAd:TenantId must be configured as a tenant GUID.");
if (!Guid.TryParse(clientId, out _))
    throw new InvalidOperationException("AzureAd:ClientId must be configured as an application GUID.");
var agentOptions = builder.Configuration.GetSection("Agents").Get<AgentOptions>()
    ?? throw new InvalidOperationException("Foundry agent settings are required.");
agentOptions.Validate();
var stateOptions = builder.Configuration.GetSection("State").Get<StateOptions>() ?? new StateOptions();
stateOptions.Validate(builder.Environment.IsDevelopment());
if (!builder.Environment.IsDevelopment() && !settings.UsesKeyVaultCertificate)
    throw new InvalidOperationException("A Key Vault certificate is required outside Development.");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64 * 1024);

builder.Services.AddMicrosoftIdentityWebApiAuthentication(builder.Configuration, "AzureAd");
builder.Services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
{
    options.MapInboundClaims = false;
});
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("PocUser", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context => TokenPolicy.IsAllowed(context.User, tenantId, settings));
    });
    options.AddPolicy("HostedTool", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context => TokenPolicy.IsHostedToolCaller(context.User, tenantId));
    });
});

var tokenCredential = new DefaultAzureCredential();
var certificate = await OboCertificateLoader.LoadAsync(
    settings, tokenCredential, builder.Environment.IsDevelopment());
var confidentialClient = ConfidentialClientApplicationBuilder.Create(clientId)
    .WithAuthority($"https://login.microsoftonline.com/{tenantId}")
    .WithCertificate(certificate)
    .WithClientCapabilities(["cp1"])
    .Build();
var graph = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(30)
};
var download = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(30)
};
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(agentOptions);
builder.Services.AddSingleton(stateOptions);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(certificate);
builder.Services.AddSingleton(confidentialClient);
builder.Services.AddSingleton<TokenCredential>(tokenCredential);
builder.Services.AddHttpClient<FoundryAgentClient>(client => client.Timeout = TimeSpan.FromSeconds(90));
builder.Services.AddSingleton<IFoundryAgentClient>(
    serviceProvider => serviceProvider.GetRequiredService<FoundryAgentClient>());
builder.Services.AddSingleton<UserSopTool>();
builder.Services.AddSingleton<ISopSearchTool>(
    serviceProvider => serviceProvider.GetRequiredService<UserSopTool>());
builder.Services.AddSingleton<HostedToolRequestStore>();
builder.Services.AddSingleton<CosmosStateStore>();
builder.Services.AddSingleton<IStateDocumentStore>(
    serviceProvider => serviceProvider.GetRequiredService<CosmosStateStore>());
builder.Services.AddSingleton<ICallbackContextProtector, CallbackContextProtector>();
builder.Services.AddSingleton<ChatSessionStore>();
builder.Services.AddSingleton<SessionChatService>();
builder.Services.AddSingleton<HostedToolExecutor>();
builder.Services.AddSingleton<PromptAgentRunner>();
builder.Services.AddSingleton<HostedAgentInvoker>();
builder.Services.AddSingleton(serviceProvider => new GraphSopRetriever(
    graph, download, settings, serviceProvider.GetRequiredService<ILogger<GraphSopRetriever>>()));

var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Path.StartsWithSegments("/api"))
        context.Response.Headers["X-Correlation-ID"] = context.TraceIdentifier;
    await next();
});
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/readiness", async (CosmosStateStore state, CancellationToken cancellationToken) =>
{
    try
    {
        await state.CheckReadyAsync(cancellationToken);
        return Results.Ok(new { status = "ready" });
    }
    catch (StateStoreException exception)
    {
        return Results.Json(new { error = exception.Message }, statusCode: 503);
    }
});

app.MapGet("/api/search", async (HttpContext context, string? q, GraphSopRetriever retriever,
    IConfidentialClientApplication client, CancellationToken cancellationToken) =>
{
    if (!SearchQuery.IsValid(q))
        return Results.BadRequest(new { error = "Enter 2 to 80 letters, numbers, or spaces." });

    var authorization = context.Request.Headers.Authorization.ToString();
    if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        return Results.Unauthorized();
    var assertion = authorization["Bearer ".Length..].Trim();

    async Task<string> AcquireGraphToken(string? claims, CancellationToken cancellation)
    {
        var request = client.AcquireTokenOnBehalfOf(
            ["https://graph.microsoft.com/.default"], new UserAssertion(assertion));
        if (!string.IsNullOrEmpty(claims))
            request = request.WithClaims(claims);
        return (await request.ExecuteAsync(cancellation)).AccessToken;
    }

    try
    {
        var results = await retriever.SearchAsync(q!, AcquireGraphToken, cancellationToken, context.TraceIdentifier);
        return Results.Ok(results);
    }
    catch (MsalUiRequiredException ex) when (ClaimsChallenge.IsValid(ex.Claims))
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(ex.Claims));
        context.Response.Headers.WWWAuthenticate =
            $"Bearer authorization_uri=\"https://login.microsoftonline.com/{tenantId}/oauth2/authorize\", error=\"insufficient_claims\", claims=\"{encoded}\"";
        return Results.Json(new { error = "Additional sign-in is required." }, statusCode: 401);
    }
    catch (GraphClaimsChallenge ex)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(ex.Claims));
        context.Response.Headers.WWWAuthenticate =
            $"Bearer authorization_uri=\"https://login.microsoftonline.com/{tenantId}/oauth2/authorize\", error=\"insufficient_claims\", claims=\"{encoded}\"";
        return Results.Json(new { error = "Additional sign-in is required." }, statusCode: 401);
    }
    catch (MsalUiRequiredException)
    {
        return Results.Json(new { error = "Consent or additional sign-in is required; contact the tenant administrator." }, statusCode: 403);
    }
    catch (GraphFailure ex)
    {
        return Results.Json(new { error = ex.SafeMessage }, statusCode: ex.StatusCode);
    }
    catch (MsalException)
    {
        return Results.Json(new { error = "Unable to acquire a delegated Graph token." }, statusCode: 502);
    }
    catch (HttpRequestException ex)
    {
        app.Logger.LogWarning("Graph or SharePoint request failed: {ErrorType}", ex.HttpRequestError);
        return Results.Json(new { error = "The Graph or SharePoint service could not be reached." }, statusCode: 502);
    }
    catch (JsonException)
    {
        return Results.Json(new { error = "Graph returned an unexpected response." }, statusCode: 502);
    }
}).RequireAuthorization("PocUser");

app.MapAgentEndpoints(tenantId);
app.Run();
