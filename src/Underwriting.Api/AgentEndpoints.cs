using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Identity.Client;
using Underwriting.Contracts;

namespace Underwriting.Api;

public sealed record AgentChatRequest(string Question, string? SessionId = null);

public sealed record HostedToolCallRequest(
    string? FunctionName,
    string? CallId,
    string? Arguments);

public static class AgentEndpoints
{
    public static void MapAgentEndpoints(this WebApplication app, string tenantId)
    {
        app.MapGet("/api/agents/{agent}/sessions", async (
            string agent, string? continuation, HttpContext context, ChatSessionStore sessions,
            CancellationToken cancellationToken) =>
        {
            var tenant = context.User.FindFirst("tid")?.Value;
            var user = context.User.FindFirst("oid")?.Value;
            if (tenant is null || user is null)
                return Results.Forbid();
            try
            {
                return Results.Ok(await sessions.ListAsync(tenant, user, agent, continuation, cancellationToken));
            }
            catch (StateStoreException exception)
            {
                return Results.Json(new { error = exception.Message }, statusCode: exception.StatusCode);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        }).RequireAuthorization("PocUser");

        app.MapPost("/api/agents/{agent}/chat", async (
            string agent,
            HttpContext context,
            AgentChatRequest request,
            SessionChatService sessions,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetAssertion(context, out var assertion))
                return Results.Unauthorized();
            var tenant = context.User.FindFirst("tid")?.Value;
            var user = context.User.FindFirst("oid")?.Value;
            if (tenant is null || user is null)
                return Results.Forbid();
            try
            {
                var result = await sessions.RunAsync(agent, request, assertion, tenant, user,
                    context.TraceIdentifier, cancellationToken);
                return Results.Ok(result);
            }
            catch (Exception exception) when (TryCreateGraphError(context, exception, tenantId, out var response))
            {
                return response!;
            }
            catch (FoundryServiceException exception)
            {
                if (TrySetClaimsChallenge(context, exception.ClaimsChallenge, tenantId))
                    return Results.Json(new { error = "Additional sign-in is required." }, statusCode: 401);
                return Results.Json(new { error = exception.Message },
                    statusCode: (int)exception.StatusCode);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        }).RequireAuthorization("PocUser");

        app.MapGet("/api/agents/{agent}/sessions/{sessionId}", async (
            string agent,
            string sessionId,
            HttpContext context,
            SessionChatService sessions,
            CancellationToken cancellationToken) =>
        {
            if (!TryGetAssertion(context, out var assertion))
                return Results.Unauthorized();
            var tenant = context.User.FindFirst("tid")?.Value;
            var user = context.User.FindFirst("oid")?.Value;
            if (tenant is null || user is null)
                return Results.Forbid();
            try
            {
                var result = await sessions.GetAsync(
                    tenant, user, agent, sessionId, assertion, context.TraceIdentifier, cancellationToken);
                return Results.Ok(result);
            }
            catch (Exception exception) when (TryCreateGraphError(context, exception, tenantId, out var response))
            {
                return response!;
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        }).RequireAuthorization("PocUser");

        app.MapDelete("/api/agents/{agent}/sessions/{sessionId}", async (
            string agent, string sessionId, HttpContext context, ChatSessionStore sessions,
            CancellationToken cancellationToken) =>
        {
            var tenant = context.User.FindFirst("tid")?.Value;
            var user = context.User.FindFirst("oid")?.Value;
            if (tenant is null || user is null)
                return Results.Forbid();
            try
            {
                await sessions.DeleteAsync(tenant, user, agent, sessionId, cancellationToken);
                return Results.NoContent();
            }
            catch (StateStoreException exception)
            {
                return Results.Json(new { error = exception.Message }, statusCode: exception.StatusCode);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new { error = exception.Message });
            }
        }).RequireAuthorization("PocUser");

        app.MapPost("/api/tools/search", async (
            HttpContext context,
            HostedToolCallRequest request,
            HostedToolExecutor executor,
            CancellationToken cancellationToken) =>
        {
            var handle = context.Request.Headers["x-client-tool-request-handle"].ToString();
            try
            {
                var output = await executor.ExecuteAsync(
                    handle, request.FunctionName, request.CallId, request.Arguments, cancellationToken);
                return Results.Text(output, "application/json");
            }
            catch (HostedToolRequestException exception)
            {
                return Results.Json(new { error = exception.Message }, statusCode: exception.StatusCode);
            }
            catch (Exception exception) when (TryCreateGraphError(context, exception, tenantId, out var response))
            {
                return response!;
            }
        }).RequireAuthorization("HostedTool");
    }

    private static bool TryGetAssertion(HttpContext context, out string assertion)
    {
        assertion = "";
        var authorization = context.Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;
        assertion = authorization["Bearer ".Length..].Trim();
        return assertion.Length > 0;
    }

    private static bool TryCreateGraphError(
        HttpContext context, Exception exception, string tenantId, out IResult? response)
    {
        response = exception switch
        {
            StateStoreException state =>
                Results.Json(new { error = state.Message }, statusCode: state.StatusCode),
            MsalUiRequiredException msal when ClaimsChallenge.IsValid(msal.Claims) =>
                CreateClaimsResponse(context, msal.Claims, tenantId),
            GraphClaimsChallenge challenge =>
                CreateClaimsResponse(context, challenge.Claims, tenantId),
            MsalUiRequiredException =>
                Results.Json(new { error = "Consent or additional sign-in is required; contact the tenant administrator." },
                    statusCode: 403),
            GraphFailure graph =>
                Results.Json(new { error = graph.SafeMessage }, statusCode: graph.StatusCode),
            MsalException =>
                Results.Json(new { error = "Unable to acquire a delegated Graph token." }, statusCode: 502),
            HttpRequestException =>
                Results.Json(new { error = "The Graph or SharePoint service could not be reached." }, statusCode: 502),
            JsonException =>
                Results.Json(new { error = "Graph returned an unexpected response." }, statusCode: 502),
            _ => null
        };
        return response is not null;
    }

    private static IResult CreateClaimsResponse(HttpContext context, string claims, string tenantId)
    {
        _ = TrySetClaimsChallenge(context, claims, tenantId);
        return Results.Json(new { error = "Additional sign-in is required." }, statusCode: 401);
    }

    private static bool TrySetClaimsChallenge(HttpContext context, string? claims, string tenantId)
    {
        if (!ClaimsChallenge.IsValid(claims))
            return false;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(claims!));
        context.Response.Headers.WWWAuthenticate =
            $"Bearer authorization_uri=\"https://login.microsoftonline.com/{tenantId}/oauth2/authorize\", error=\"insufficient_claims\", claims=\"{encoded}\"";
        return true;
    }
}
