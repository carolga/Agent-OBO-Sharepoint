using Azure.Core;
using Azure.Identity;
using System.Text.Json;
using Underwriting.Contracts;
using Underwriting.HostedAgent;

var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.GetSection("HostedAgent").Get<HostedAgentOptions>()
    ?? throw new InvalidOperationException("Hosted agent settings are required.");
options.Validate(builder.Environment.IsDevelopment());
// JSON escaping can expand the bounded 64K-character history sixfold.
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 512 * 1024);
// The Foundry base image's default URL is not the Responses contract port.
builder.WebHost.UseUrls(builder.Environment.IsDevelopment()
    ? builder.Configuration["urls"] ?? "http://0.0.0.0:8088"
    : "http://0.0.0.0:8088");

builder.Services.AddSingleton(options);
builder.Services.AddSingleton<TokenCredential>(_ => builder.Environment.IsDevelopment()
    ? new DefaultAzureCredential()
    : new ManagedIdentityCredential(new ManagedIdentityCredentialOptions()));
builder.Services.AddHttpClient<FoundryResponsesClient>(client =>
    client.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton<IHostedResponsesClient>(
    serviceProvider => serviceProvider.GetRequiredService<FoundryResponsesClient>());
builder.Services.AddSingleton<HostedAgentRunner>();

var app = builder.Build();
app.MapGet("/readiness", () => Results.Ok(new { status = "ready" }));
app.MapPost("/responses", async (
    HttpContext context,
    HttpRequest request,
    HostedAgentRunner runner,
    CancellationToken cancellationToken) =>
{
    JsonDocument document;
    try
    {
        document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { error = "The hosted agent request is invalid." });
    }
    using (document)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("input", out var input))
            return Results.BadRequest(new { error = "A text input is required." });

        var handle = context.Request.Headers["x-client-tool-request-handle"].ToString();
        try
        {
            var response = await runner.RunAsync(AgentConversation.Parse(input), handle, cancellationToken);
            return Results.Json(response);
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (HostedToolExecutorException exception)
        {
            if (!string.IsNullOrWhiteSpace(exception.WwwAuthenticate))
                context.Response.Headers.WWWAuthenticate = exception.WwwAuthenticate;
            return Results.Json(new { error = exception.Message },
                statusCode: (int)exception.StatusCode);
        }
        catch (HostedAgentException exception)
        {
            return Results.Json(new { error = exception.Message },
                statusCode: (int)exception.StatusCode);
        }
    }
});

app.Run();
