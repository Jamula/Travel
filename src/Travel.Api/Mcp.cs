using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Travel.Api.Data;

namespace Travel.Api;

public static class Mcp
{
    /// <summary>Registers MCP; call once alongside AddTravelApi. The default action is a durable simulation only.</summary>
    public static IServiceCollection AddMcp(this IServiceCollection services)
    {
        services.TryAddSingleton<IMcpExternalAction, FakeMcpExternalAction>();
        services.TryAddSingleton<McpJwtValidator>();
        services.AddHttpClient("mcp-jwks", client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddScoped<McpService>();
        return services;
    }

    /// <summary>Maps stateless Streamable HTTP at /mcp, /api/mcp and /api/v1/mcp on the root. Grouped mapping uses /mcp relative to the group.</summary>
    public static IEndpointRouteBuilder MapMcp(this IEndpointRouteBuilder routes)
    {
        if (routes is RouteGroupBuilder group) return group.MapMcp();
        routes.MapGet("/.well-known/oauth-protected-resource", (HttpContext context, McpService service) => service.Metadata(context, "/api/mcp"))
            .WithMetadata(new OperationName("mcp.discovery"));
        routes.MapGet("/.well-known/oauth-protected-resource/mcp", (HttpContext context, McpService service) => service.Metadata(context, "/mcp"))
            .WithMetadata(new OperationName("mcp.discovery"));
        routes.MapGet("/.well-known/oauth-protected-resource/api/mcp", (HttpContext context, McpService service) => service.Metadata(context, "/api/mcp"))
            .WithMetadata(new OperationName("mcp.discovery"));
        routes.MapGet("/api/.well-known/oauth-protected-resource", (HttpContext context, McpService service) => service.Metadata(context, "/api/mcp"))
            .WithMetadata(new OperationName("mcp.discovery"));
        routes.MapGet("/api/.well-known/oauth-protected-resource/mcp", (HttpContext context, McpService service) => service.Metadata(context, "/mcp"))
            .WithMetadata(new OperationName("mcp.discovery"));
        routes.MapGet("/api/.well-known/oauth-protected-resource/api/mcp", (HttpContext context, McpService service) => service.Metadata(context, "/api/mcp"))
            .WithMetadata(new OperationName("mcp.discovery"));
        MapRoutes(routes.MapGroup("/mcp"), "/mcp");
        MapRoutes(routes.MapGroup("/api/mcp"), "/api/mcp");
        // The /api/v1 alias is kept for cookie authentication and grant management in the M01 middleware.
        MapRoutes(routes.MapGroup("/api/v1/mcp"));
        return routes;
    }

    public static RouteGroupBuilder MapMcp(this RouteGroupBuilder routes)
    {
        MapRoutes(routes.MapGroup("/mcp"));
        return routes;
    }

    private static void MapRoutes(RouteGroupBuilder routes, string? resource = null)
    {
        routes.MapPost("", (HttpContext context, McpService service, CancellationToken token) => service.Protocol(context, token))
            .WithMetadata(new OperationName("mcp.protocol"));
        routes.MapGet("", (HttpContext context, McpService service, CancellationToken token) => service.Unsupported(context, token))
            .WithMetadata(new OperationName("mcp.transport"));
        routes.MapDelete("", (HttpContext context, McpService service, CancellationToken token) => service.Unsupported(context, token))
            .WithMetadata(new OperationName("mcp.transport"));
        routes.MapPost("/authorizations", (HttpContext context, McpService service, CancellationToken token) => service.Grant(context, token))
            .WithMetadata(new OperationName("mcp.authorization"));
        routes.MapDelete("/authorizations/{id}", (string id, HttpContext context, McpService service, CancellationToken token) =>
            service.Revoke(id, context, token)).WithMetadata(new OperationName("mcp.authorization.revoke"));
        routes.MapPut("/authorizations/{id}/binding", (string id, HttpContext context, McpService service, CancellationToken token) =>
            service.Bind(id, context, token)).WithMetadata(new OperationName("mcp.authorization.binding"));
        routes.MapDelete("/authorizations/{id}/binding", (string id, HttpContext context, McpService service, CancellationToken token) =>
            service.Unbind(id, context, token)).WithMetadata(new OperationName("mcp.authorization.binding"));
        if (resource is not null)
            routes.MapGet("/.well-known/oauth-protected-resource", (HttpContext context, McpService service) => service.Metadata(context, resource))
                .WithMetadata(new OperationName("mcp.discovery"));
    }
}

/// <summary>Fake-only boundary. The durable simulated effect is committed before this hook; implementations must never call a real provider.</summary>
public interface IMcpExternalAction
{
    Task ExecuteAsync(string tripId, string action, string target, string effectId, CancellationToken token);
}

public sealed class FakeMcpExternalAction : IMcpExternalAction
{
    public Task ExecuteAsync(string tripId, string action, string target, string effectId, CancellationToken token) => Task.CompletedTask;
}

public sealed class McpService(IWorkerGateway data, TimeProvider clock, IOptions<TravelOptions> options,
    ILogger<McpService> logger, IMcpExternalAction externalAction, FeedbackService feedback, McpJwtValidator jwt)
{
    private const string Latest = "2025-11-25";
    private const string FeedbackTool = "travel.send_feedback";
    private const string Discovery = "/.well-known/oauth-protected-resource";
    private const int MaxBody = 65_536;
    private static readonly string[] Versions = ["2025-03-26", "2025-06-18", Latest];
    private static readonly string[] Actions = ["booking", "payment", "seat_change"];
    private static readonly Regex Key = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant);
    private static readonly Regex Target = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly Counter<long> Calls = Observability.Meter.CreateCounter<long>("travel.mcp.count");
    private static readonly Counter<long> Approvals = Observability.Meter.CreateCounter<long>("travel.mcp.approval.count");
    private static readonly Counter<long> SuggestionRetries = Observability.Meter.CreateCounter<long>("travel.mcp.suggestion.retry.count");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private string Now => Http.Stamp(clock.GetUtcNow());

    public IResult Metadata(HttpContext context, string resource)
    {
        Headers(context);
        var configuration = options.Value;
        if (configuration.McpAuthorizationServers.Length == 0 || !McpOAuthConfiguration.MatchesResource(
            configuration.McpOAuthAudience ?? new Uri(configuration.McpPublicOrigin!).GetLeftPart(UriPartial.Authority) + resource,
            configuration.McpPublicOrigin!, resource))
        {
            Measure("mcp.discovery", "not_found");
            return Http.Error(Http.NotFound);
        }
        var origin = new Uri(configuration.McpPublicOrigin!).GetLeftPart(UriPartial.Authority);
        var metadata = new Dictionary<string, object>
        {
            ["resource"] = configuration.McpOAuthAudience ?? origin + resource,
            ["authorization_servers"] = configuration.McpAuthorizationServers,
            ["bearer_methods_supported"] = new[] { "header" },
            ["resource_name"] = "Travel MCP"
        };
        if (configuration.McpOAuthScopes.Length > 0) metadata["scopes_supported"] = configuration.McpOAuthScopes;
        Measure("mcp.discovery", "ok");
        return Http.Json(metadata);
    }

    public async Task<IResult> Unsupported(HttpContext context, CancellationToken token)
    {
        Headers(context);
        if (!await Authenticate(context, token)) return Unauthorized(context);
        if (!Origin(context, options.Value)) return Http.Error(Http.Forbidden);
        return Results.StatusCode(405);
    }

    public async Task<IResult> Grant(HttpContext context, CancellationToken token)
    {
        Headers(context);
        if (!await CookiePrincipal(context, token)) return Http.Error(Http.Unauthorized);
        if (!Origin(context, options.Value) || !Http.SafeMutation(context, options.Value)) return Http.Error(Http.Forbidden);
        var body = await Body(context, token);
        if (body is not { ValueKind: JsonValueKind.Object } request) return Http.Error(Http.Invalid);
        if (!Property(request, "tripId", out var trip) || !Id(trip) || !Property(request, "scope", out var scope) ||
            !Scope(scope, out var normalized) || request.TryGetProperty("expiresInSeconds", out var expiry) && expiry.ValueKind != JsonValueKind.Null &&
            (expiry.ValueKind != JsonValueKind.Number || !expiry.TryGetInt32(out var seconds) || seconds is < 60 or > 3600))
            return Http.Error(Http.Invalid);
        if (!Binding(request, out var issuer, out var subject, out var proof)) return Http.Error(Http.Invalid);
        if (issuer is not null && !McpOAuthConfiguration.Issuer(issuer, options.Value) || subject is not null && options.Value.McpOAuthAudience is null)
            return Http.Error(Http.Invalid);
        if (await Role(trip, context, token) is null) return Http.Error(Http.NotFound);
        if (issuer is not null && !await Proves(issuer, subject!, proof!, token)) return Http.Error(Http.Invalid);
        var principal = Http.Principal(context);
        var id = TokenService.NewId();
        var secret = TokenService.NewToken();
        var expires = clock.GetUtcNow().AddSeconds(request.TryGetProperty("expiresInSeconds", out var limit) && limit.ValueKind == JsonValueKind.Number ? limit.GetInt32() : 3600);
        var args = new List<object?> { id, principal.UserId, trip, principal.SessionId, TokenService.Hash(secret), normalized, Now,
            Http.Stamp(expires), principal.UserId, trip, principal.SessionId, principal.UserId, Now };
        if (issuer is not null)
        {
            var hash = TokenService.Hash(subject!);
            args.AddRange([issuer, hash, issuer, hash, Now, Now]);
        }
        var row = (await data.Query(issuer is null ? McpSql.Grant : McpSql.GrantBound, args.ToArray(), token)).First;
        if (row is null)
        {
            if (issuer is not null)
            {
                var owned = (await data.Query(McpSql.BoundGrant, [issuer, TokenService.Hash(subject!), principal.UserId, Now, Now], token)).First;
                if (owned is { } existing) return Http.Json(new { error = new { code = Http.Conflict.Code, message = Http.Conflict.Message },
                    id = existing.Text("id") }, Http.Conflict.Status);
                if (await data.Query(Sql.Session, [TokenService.Hash(context.Request.Cookies[Http.SessionCookie]!), Now], token) is { First: null })
                    return Http.Error(Http.Forbidden);
                return Http.Error(Http.Conflict);
            }
            return Http.Error(Http.Forbidden);
        }
        var actual = row.Value.Text("expires_at");
        Measure("mcp.authorization", "ok");
        return Http.Json(new { id, token = secret, tripId = trip, scope = normalized, expiresAt = actual }, 201);
    }

    public async Task<IResult> Bind(string id, HttpContext context, CancellationToken token)
    {
        Headers(context);
        if (!await CookiePrincipal(context, token)) return Http.Error(Http.Unauthorized);
        if (!Origin(context, options.Value) || !Http.SafeMutation(context, options.Value)) return Http.Error(Http.Forbidden);
        if (!Id(id)) return Http.Error(Http.NotFound);
        var body = await Body(context, token);
        if (body is not { ValueKind: JsonValueKind.Object } request || !Binding(request, out var issuer, out var subject, out var proof) ||
            issuer is null || subject is null || proof is null ||
            !McpOAuthConfiguration.Issuer(issuer, options.Value) || options.Value.McpOAuthAudience is null)
            return Http.Error(Http.Invalid);
        if (!await Proves(issuer, subject, proof, token)) return Http.Error(Http.Invalid);
        var principal = Http.Principal(context);
        var row = (await data.Query(McpSql.Bind, [issuer, TokenService.Hash(subject), Now, id, principal.UserId, principal.SessionId, Now, Now, issuer, TokenService.Hash(subject), Now, Now], token)).First;
        return row is null ? Http.Error(Http.NotFound) : Http.Json(new { id, issuer, bound = true });
    }

    public async Task<IResult> Unbind(string id, HttpContext context, CancellationToken token)
    {
        Headers(context);
        if (!await CookiePrincipal(context, token)) return Http.Error(Http.Unauthorized);
        if (!Origin(context, options.Value) || !Http.SafeMutation(context, options.Value)) return Http.Error(Http.Forbidden);
        if (!Id(id)) return Http.Error(Http.NotFound);
        var principal = Http.Principal(context);
        var row = (await data.Query(McpSql.Unbind, [id, principal.UserId, principal.SessionId, Now, Now], token)).First;
        return row is null ? Http.Error(Http.NotFound) : Http.Json(new { id, bound = false });
    }

    private static bool Binding(JsonElement body, out string? issuer, out string? subject, out string? proof)
    {
        issuer = null; subject = null; proof = null;
        var hasIssuer = body.TryGetProperty("issuer", out var issuerValue) || body.TryGetProperty("externalIssuer", out issuerValue);
        var hasSubject = body.TryGetProperty("subject", out var subjectValue) || body.TryGetProperty("externalSubject", out subjectValue);
        var hasProof = body.TryGetProperty("proof", out var proofValue) && proofValue.ValueKind != JsonValueKind.Null;
        if (hasIssuer && issuerValue.ValueKind == JsonValueKind.Null) hasIssuer = false;
        if (hasSubject && subjectValue.ValueKind == JsonValueKind.Null) hasSubject = false;
        if (!hasIssuer && !hasSubject) return !hasProof;
        if (!hasIssuer || !hasSubject || !hasProof || issuerValue.ValueKind != JsonValueKind.String || subjectValue.ValueKind != JsonValueKind.String ||
            proofValue.ValueKind != JsonValueKind.String || proofValue.GetString() is not { Length: > 0 and <= 16_384 }) return false;
        issuer = issuerValue.GetString(); subject = subjectValue.GetString();
        proof = proofValue.GetString();
        if (body.TryGetProperty("issuer", out var aliasIssuer) && body.TryGetProperty("externalIssuer", out var otherIssuer) &&
            aliasIssuer.GetRawText() != otherIssuer.GetRawText() || body.TryGetProperty("subject", out var aliasSubject) &&
            body.TryGetProperty("externalSubject", out var otherSubject) && aliasSubject.GetRawText() != otherSubject.GetRawText()) return false;
        return McpOAuthConfiguration.Https(issuer!, true) && subject is { Length: > 0 and <= 256 } &&
            !string.IsNullOrWhiteSpace(subject) && !subject.Any(char.IsControl);
    }

    private async Task<bool> Proves(string issuer, string subject, string proof, CancellationToken token)
    {
        if (options.Value.McpOAuthAudience is not { } audience) return false;
        var path = new Uri(audience).AbsolutePath;
        var verified = await jwt.Validate(proof, path == "/" ? "/mcp" : path, token);
        return verified is not null && verified.Issuer == issuer && verified.Subject == subject;
    }

    public async Task<IResult> Revoke(string id, HttpContext context, CancellationToken token)
    {
        Headers(context);
        if (!await CookiePrincipal(context, token)) return Http.Error(Http.Unauthorized);
        if (!Origin(context, options.Value) || !Http.SafeMutation(context, options.Value)) return Http.Error(Http.Forbidden);
        if (!Id(id)) return Http.Error(Http.NotFound);
        var row = (await data.Query(McpSql.Revoke, [Now, id, Http.Principal(context).UserId], token)).First;
        return row is null ? Http.Error(Http.NotFound) : Http.Json(new { id, revoked = true });
    }

    public async Task<IResult> Protocol(HttpContext context, CancellationToken token)
    {
        Headers(context);
        var operation = "mcp.unknown";
        var outcome = "failure";
        using var activity = Observability.Activities.StartActivity("mcp.request");
        JsonElement? id = null;
        try
        {
            var body = await Body(context, token);
            if (body is { ValueKind: JsonValueKind.Object } preliminaryRoot)
            {
                if (preliminaryRoot.TryGetProperty("id", out var preliminaryId) &&
                    (preliminaryId.ValueKind == JsonValueKind.String || preliminaryId.ValueKind == JsonValueKind.Number &&
                    preliminaryId.TryGetInt64(out _) && !preliminaryId.GetRawText().Contains('.') &&
                    !preliminaryId.GetRawText().Contains('E') && !preliminaryId.GetRawText().Contains('e')))
                    id = preliminaryId;
                if (Property(preliminaryRoot, "method", out var preliminary))
                    operation = preliminary switch
                    {
                        "initialize" => "mcp.initialize", "ping" => "mcp.ping", "tools/list" => "mcp.tools.list",
                        "tools/call" => "mcp.tools.call", "notifications/initialized" => "mcp.initialized",
                        "notifications/cancelled" => "mcp.cancelled", _ => preliminary.StartsWith("notifications/", StringComparison.Ordinal) ? "mcp.notification" : "mcp.unknown"
                    };
            }
            var authenticated = await Authenticate(context, token);
            if (!authenticated)
            {
                outcome = "unauthorized";
                if (Challenge(context) is { } challenge) context.Response.Headers.WWWAuthenticate = challenge;
                return Rpc(id, -32001, "A valid session or MCP authorization is required.", 401);
            }
            if (!Accept(context)) return Rpc(id, -32600, "Accept must include application/json or */*.", 406);
            if (!JsonContent(context.Request.ContentType)) return Rpc(id, -32700, "A JSON request is required.", 400);
            if (body is null) return Rpc(id, -32700, "Invalid JSON.", 400);
            var root = body.Value;
            if (root.ValueKind != JsonValueKind.Object || !Property(root, "jsonrpc", out var version) || version != "2.0" ||
                root.TryGetProperty("id", out var candidate) && (candidate.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                candidate.ValueKind == JsonValueKind.Number && (!candidate.TryGetInt64(out _) || candidate.GetRawText().Contains('.') || candidate.GetRawText().Contains('E') || candidate.GetRawText().Contains('e'))))
                return Rpc(null, -32600, "Invalid JSON-RPC request.", 400);
            if (root.TryGetProperty("id", out var identifier)) id = identifier;
            if (!Origin(context, options.Value) || context.Request.Cookies.ContainsKey(Http.SessionCookie) && !Http.SafeMutation(context, options.Value))
            {
                outcome = "forbidden";
                return Rpc(id, -32003, "The origin or CSRF token is invalid.", 403);
            }
            if (context.Request.Headers.TryGetValue("MCP-Protocol-Version", out var headerVersion) &&
                (headerVersion.Count != 1 || !Versions.Contains(headerVersion.ToString())))
                return Rpc(id, -32600, "Unsupported MCP protocol version.", 400);
            if (!Property(root, "method", out var method) || method.Length is < 1 or > 128)
                return Rpc(id, -32600, "A method is required.", 400);
            if (root.TryGetProperty("params", out var parameters) && parameters.ValueKind != JsonValueKind.Object)
                return Rpc(id, -32602, "Parameters must be an object.", 400);
            var args = root.TryGetProperty("params", out var supplied) ? supplied : default;
            if (method.StartsWith("notifications/", StringComparison.Ordinal) && !id.HasValue)
            {
                outcome = "ok";
                return Results.StatusCode(202);
            }
            if (!id.HasValue) return Rpc(null, -32600, "A request ID is required.", 400);
            if (method == "initialize")
            {
                if (!Property(args, "protocolVersion", out var requested) || !args.TryGetProperty("capabilities", out var caps) || caps.ValueKind != JsonValueKind.Object ||
                    !args.TryGetProperty("clientInfo", out var client) || client.ValueKind != JsonValueKind.Object ||
                    !Property(client, "name", out _) || !Property(client, "version", out _))
                    return Rpc(id, -32602, "Invalid initialize parameters.", 400);
                outcome = "ok";
                return Rpc(id, new { protocolVersion = Versions.Contains(requested) ? requested : Latest, capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new { name = "Travel", version = "1.0.0" } });
            }
            if (method == "ping") { outcome = "ok"; return Rpc(id, new { }); }
            if (method == "tools/list")
            {
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("cursor", out var cursor) && (cursor.ValueKind != JsonValueKind.String || cursor.GetString() != ""))
                    return Rpc(id, -32602, "Invalid cursor.", 400);
                outcome = "ok";
                return Rpc(id, new { tools = Tools });
            }
            if (method == "tools/call")
            {
                if (!Property(args, "name", out var name) || name.Length > 128 || !Tools.Any(tool => tool.Name == name))
                    return Rpc(id, -32602, "Unknown tool.", 400);
                operation = name;
                if (args.TryGetProperty("arguments", out var arguments) && arguments.ValueKind != JsonValueKind.Object)
                    return Rpc(id, -32602, "Tool arguments must be an object.", 400);
                var toolArgs = args.TryGetProperty("arguments", out var provided) ? provided : default;
                var tool = Tools.Single(value => value.Name == name);
                if (toolArgs.ValueKind != JsonValueKind.Object)
                    return Rpc(id, -32602, "Tool arguments must be an object.", 400);
                if (tool.Name == FeedbackTool)
                {
                    if (context.Items[typeof(McpGrant)] is McpGrant feedbackGrant && await Role(feedbackGrant.TripId, context, token) is null)
                        return Rpc(id, -32003, "The MCP authorization is no longer active.", 403);
                    var feedbackResult = await Feedback(toolArgs, context, token);
                    outcome = feedbackResult.Outcome;
                    return feedbackResult.Error is { } feedbackError ? Rpc(id, feedbackError.Code, feedbackError.Message, feedbackError.Status) :
                        Rpc(id, new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(feedbackResult.Value, JsonOptions) } },
                            structuredContent = feedbackResult.Value, isError = false });
                }
                if (!Property(toolArgs, "tripId", out var trip))
                    return Rpc(id, -32602, "tripId is required.", 400);
                if (!Id(trip))
                {
                    outcome = "not_found";
                    return Rpc(id, -32004, "The trip was not found.", 404);
                }
                var grant = context.Items[typeof(McpGrant)] as McpGrant;
                var role = await Role(trip, context, token);
                if (role is null) { outcome = "not_found"; return Rpc(id, -32004, "The trip was not found.", 404); }
                if (grant is not null && grant.TripId != trip)
                {
                    outcome = "forbidden";
                    return Rpc(id, -32003, "The MCP authorization does not cover this trip.", 403);
                }
                if (tool.Write && (grant is null || grant.Scope != "write"))
                {
                    Denied("mcp.scope"); outcome = "forbidden";
                    return Rpc(id, -32003, "Write scope is required.", 403);
                }
                if (tool.Write && role == "viewer")
                {
                    Denied("mcp.role"); outcome = "forbidden";
                    return Rpc(id, -32003, "The trip role does not permit writes.", 403);
                }
                var result = await Invoke(tool, toolArgs, trip, context, token);
                outcome = result.Outcome;
                return result.Error is { } error ? Rpc(id, error.Code, error.Message, error.Status) : Rpc(id, new
                {
                    content = new[] { new { type = "text", text = JsonSerializer.Serialize(result.Value, JsonOptions) } },
                    structuredContent = result.Value, isError = false
                });
            }
            return Rpc(id, -32601, "Method not found.", 400);
        }
        catch (DataUnavailableException) { outcome = "failure"; return Rpc(id, -32000, "The data service is unavailable.", 503); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { outcome = "cancelled"; throw; }
        catch (BadHttpRequestException) { outcome = "invalid"; return Rpc(id, -32700, "Invalid request.", 400); }
        finally
        {
            if (outcome == "failure" && context.Response.StatusCode is >= 400 and < 500) outcome = "invalid";
            activity?.SetTag("operation", operation);
            activity?.SetTag("outcome", outcome);
            Measure(operation, outcome);
        }
    }

    private async Task<Invocation> Feedback(JsonElement args, HttpContext context, CancellationToken token)
    {
        if (args.EnumerateObject().Any(item => item.Name is not ("kind" or "title" or "details" or "publish")) ||
            !Property(args, "kind", out var kind) || !Property(args, "title", out var title) ||
            !Property(args, "details", out var details) || !args.TryGetProperty("publish", out var publish) ||
            publish.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return Invalid();
        var submission = await feedback.SubmitMcp(kind, title, details, publish.GetBoolean(), Http.Principal(context).UserId, token);
        return submission.Status == 201 ? Ok(new { issueUrl = submission.IssueUrl }) :
            new(null, submission.Status switch { 400 => "invalid", 429 => "limited", 503 => "unavailable", _ => "failure" },
                new(submission.Status == 400 ? -32602 : -32000, submission.Error!, submission.Status));
    }

    private async Task<Invocation> Invoke(Tool tool, JsonElement args, string trip, HttpContext context, CancellationToken token)
    {
        var fields = tool.Name switch
        {
            "travel.update_trip" => new[] { "tripId", "title", "revision", "idempotencyKey" },
            "travel.approve_action" => new[] { "tripId", "action", "target", "decision", "approved", "approvalId", "idempotencyKey" },
            "travel.external_action" => new[] { "tripId", "action", "target", "approvalId", "idempotencyKey" },
            "travel.suggest_itinerary" => new[] { "tripId", "sourceKey", "prompt" },
            _ => new[] { "tripId" }
        };
        if (args.EnumerateObject().Any(item => !fields.Contains(item.Name, StringComparer.Ordinal))) return Invalid();
        if (tool.Name == "travel.get_trip")
        {
            var row = (await data.Query(M03Sql.Trip, [Http.Principal(context).UserId, trip], token)).First;
            if (row is null) return new(null, "not_found", new(-32004, "The trip was not found.", 404));
            var value = row.Value;
            return Ok(new { tripId = trip, title = value.Text("title"), slug = value.Text("slug"), revision = value.Number("revision"),
                role = value.Text("role"), startDate = value.OptionalText("start_date"), endDate = value.OptionalText("end_date"),
                archivedAt = value.OptionalText("archived_at"), timeZone = value.OptionalText("time_zone") });
        }
        if (tool.Name == "travel.suggest_itinerary")
        {
            string? source = null;
            if (args.TryGetProperty("sourceKey", out var sourceValue) &&
                (sourceValue.ValueKind != JsonValueKind.String || !Target.IsMatch(source = sourceValue.GetString() ?? ""))) return Invalid();
            string? prompt = null;
            if (args.TryGetProperty("prompt", out var promptValue) && (promptValue.ValueKind != JsonValueKind.String ||
                (prompt = promptValue.GetString()) is null || prompt.Length > 500)) return Invalid();
            var matching = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim();
            const int limit = 20;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                string? version = null;
                var atomic = false;
                var items = new List<JsonElement>();
                long? position = null;
                string? cursor = null;
                while (items.Count < limit)
                {
                    var page = (await data.Query(position is null ? McpSql.SuggestionsSnapshot : McpSql.SuggestionPage,
                        position is null ? [trip, source, matching] : [trip, source, matching, position, cursor], token)).Rows;
                    if (position is null)
                    {
                        if (page.Count == 0) return new(null, "not_found", new(-32004, "The trip was not found.", 404));
                        version = page[0].OptionalText("snapshot_version");
                        atomic = page[0].TryGetProperty("atomic_snapshot", out var atomicValue) &&
                            (atomicValue.ValueKind == JsonValueKind.True || atomicValue.ValueKind == JsonValueKind.Number && atomicValue.GetInt32() == 1);
                        if (version is null) return new(null, "not_found", new(-32004, "The trip was not found.", 404));
                        // The D1 compound snapshot does not guarantee row order; sort the bounded page before choosing a cursor.
                        if (page.Count > 1) page = page.OrderBy(item => item.Number("position"))
                            .ThenBy(item => item.Text("key"), StringComparer.Ordinal).ToArray();
                    }
                    foreach (var item in page)
                        if (item.OptionalText("title") is { } suggestionTitle && MatchesSuggestion(suggestionTitle, matching))
                        {
                            items.Add(item);
                            if (items.Count == limit) break;
                        }
                    if (items.Count == limit || page.Count < (matching is null ? limit : 256)) break;
                    var last = page[^1];
                    position = last.Number("position"); cursor = last.Text("key");
                }
                if ((!atomic || position is not null) && (await data.Query(McpSql.SuggestionVersion, [trip], token)).First?.Text("version") != version)
                {
                    if (attempt < 2) SuggestionRetries.Add(1, new KeyValuePair<string, object?>("outcome", "retry"));
                    continue;
                }
                var suggestions = items.Select(item => new { title = item.Text("title"), sourceId = item.Text("source_id"),
                    sourceReference = item.Text("source_reference"), sourceStatus = ReliabilityService.SourceState(item.Text("source_status"),
                        item.OptionalText("source_checked_at"), item, "source_stale", "source_max_age_seconds", clock).Status,
                    sourceCheckedAt = SuggestionCheckedAt(item.OptionalText("source_checked_at")),
                    status = "suggested", confirmed = false }).ToArray();
                return Ok(new { tripId = trip, status = suggestions.Length == 0 ? "unverified" : "suggested", confirmed = false, suggestions });
            }
            SuggestionRetries.Add(1, new KeyValuePair<string, object?>("outcome", "exhausted"));
            return new(null, "exhausted", new(-32000, "The itinerary changed while suggestions were being read; retry.", 503));
        }
        if (!Property(args, "idempotencyKey", out var key) || !Key.IsMatch(key)) return Invalid();
        var actor = Http.Principal(context).UserId;
        string? title = null, action = null, target = null, approval = null;
        var decision = "approve";
        long? revision = null;
        if (tool.Name == "travel.update_trip")
        {
            if (!Property(args, "title", out title) || title.Trim().Length is < 1 or > 120 ||
                !args.TryGetProperty("revision", out var revisionValue) || revisionValue.ValueKind != JsonValueKind.Number ||
                !revisionValue.TryGetInt64(out var revisionNumber) || revisionNumber < 1) return Invalid();
            title = title.Trim();
            revision = revisionNumber;
        }
        else
        {
            if (!Property(args, "action", out action) || !Actions.Contains(action) ||
                !Property(args, "target", out target) || !Target.IsMatch(target)) return Invalid();
            if (tool.Name == "travel.external_action" && (!Property(args, "approvalId", out approval) || !Id(approval))) return Invalid();
            if (tool.Name == "travel.approve_action")
            {
                if (args.TryGetProperty("decision", out var value) && (value.ValueKind != JsonValueKind.String ||
                    value.GetString() is not ("approve" or "reject"))) return Invalid();
                if (args.TryGetProperty("approved", out var approved) && (approved.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                    args.TryGetProperty("decision", out _))) return Invalid();
                if (args.TryGetProperty("decision", out var choice)) decision = choice.GetString()!;
                if (args.TryGetProperty("approved", out var boolean) && !boolean.GetBoolean()) decision = "reject";
                if (args.TryGetProperty("approvalId", out _) && (!Property(args, "approvalId", out approval) || !Id(approval) || decision != "reject")) return Invalid();
            }
        }
        var fingerprint = TokenService.Hash(JsonSerializer.Serialize(new { tool = tool.Name, trip, title, revision, action, target, approval, decision }, JsonOptions));
        var previous = (await data.Query(McpSql.Find, [actor, trip, key], token)).First;
        if (previous is { } prior)
        {
            if (prior.Text("fingerprint") != fingerprint || prior.Text("tool") != tool.Name)
                return new(null, "conflict", new(-32009, "The idempotency key was used for a different request.", 409));
            return Cached(prior);
        }
        var id = TokenService.NewId();
        var approvalId = tool.Name == "travel.approve_action" && decision == "approve" ? TokenService.NewId() : approval;
        var expires = Http.Stamp(clock.GetUtcNow().AddMinutes(10));
        var command = (await data.Query(McpSql.Command, [id, actor, trip, tool.Name, key, fingerprint, approvalId, action, target, title, revision,
            Now, expires, decision, trip, actor, tool.Name, tool.Name, trip, revision, tool.Name, approvalId, actor, trip, action, target, Now], token)).First;
        if (command is null)
        {
            var raced = (await data.Query(McpSql.Find, [actor, trip, key], token)).First;
            if (raced is { } race)
                return race.Text("fingerprint") != fingerprint || race.Text("tool") != tool.Name
                    ? new(null, "conflict", new(-32009, "The idempotency key was used for a different request.", 409)) : Cached(race);
            if (tool.Name == "travel.external_action")
            {
                Approvals.Add(1, new KeyValuePair<string, object?>("outcome", "denied"));
                return new(null, "forbidden", new(-32003, "An unconsumed exact approval from this actor is required.", 403));
            }
            return new(null, "conflict", new(-32009, "The operation conflicts with the current state.", 409));
        }
        if (tool.Name == "travel.approve_action")
        {
            Approvals.Add(1, new KeyValuePair<string, object?>("outcome", decision == "approve" ? "approved" : "rejected"));
            return Ok(new { approvalId = decision == "approve" ? approvalId : id, tripId = trip, action, target, decision = decision == "approve" ? "approved" : "rejected", expiresAt = expires });
        }
        if (tool.Name == "travel.external_action")
        {
            Approvals.Add(1, new KeyValuePair<string, object?>("outcome", "applied"));
            try { await externalAction.ExecuteAsync(trip, action!, target!, id, token); }
            catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or HttpRequestException ||
                exception is OperationCanceledException && !token.IsCancellationRequested)
            {
                return new(null, "failure", new(-32000, "The simulated action is durable; retry the same idempotency key.", 503));
            }
            return Ok(new { tripId = trip, action, target, effectId = id, simulated = true });
        }
        return Ok(new { tripId = trip, title, revision = revision!.Value + 1 });
    }

    private async Task<bool> Authenticate(HttpContext context, CancellationToken token)
    {
        var authorization = context.Request.Headers.Authorization;
        var custom = context.Request.Headers["X-Travel-MCP-Authorization"];
        if (authorization.Count > 1 || custom.Count > 1) return false;
        var bearer = authorization.Count == 1 ? authorization.ToString() : custom.Count == 1 ? custom.ToString() : null;
        if (authorization.Count == 1 && custom.Count == 1 && !string.Equals(authorization.ToString(), custom.ToString(), StringComparison.Ordinal)) return false;
        var cookie = context.Request.Cookies.ContainsKey(Http.SessionCookie);
        if (cookie && !await CookiePrincipal(context, token)) return false;
        if (bearer is null) return cookie;
        var space = bearer.IndexOf(' ');
        if (space < 0 || !bearer[..space].Equals("Bearer", StringComparison.OrdinalIgnoreCase)) return false;
        var secret = bearer[space..].TrimStart(' ');
        JsonElement? row;
        if (TokenService.IsToken(secret))
            row = (await data.Query(McpSql.Authenticate, [TokenService.Hash(secret), Now, Now], token)).First;
        else
        {
            if (!secret.Contains('.')) return false;
            var external = await jwt.Validate(secret, context.Request.Path.Value, token);
            if (external is null) return false;
            row = (await data.Query(McpSql.ExternalAuthenticate, [external.Issuer, TokenService.Hash(external.Subject), Now, Now], token)).First;
            if (row is null) return false;
            var granted = row.Value.Text("scope");
            if (external.Scope == "read" || granted == "read") granted = "read";
            context.Items[typeof(McpGrant)] = new McpGrant(row.Value.Text("trip_id"), granted);
        }
        if (row is null) return false;
        var principal = new Principal(row.Value.Text("actor_id"), row.Value.Text("session_id"), row.Value.Text("csrf_hash"), row.Value.Boolean("is_owner"));
        if (cookie && (Http.Principal(context).UserId != principal.UserId || Http.Principal(context).SessionId != principal.SessionId)) return false;
        context.Items[typeof(Principal)] = principal;
        if (TokenService.IsToken(secret)) context.Items[typeof(McpGrant)] = new McpGrant(row.Value.Text("trip_id"), row.Value.Text("scope"));
        return true;
    }

    private async Task<bool> CookiePrincipal(HttpContext context, CancellationToken token)
    {
        if (!context.Request.Cookies.ContainsKey(Http.SessionCookie)) return false;
        if (context.Items[typeof(Principal)] is Principal) return true;
        return await Http.Authenticate(context, data, clock);
    }

    private async Task<string?> Role(string trip, HttpContext context, CancellationToken token) =>
        (await data.Query(Sql.Member, [trip, Http.Principal(context).UserId], token)).First?.Text("role");

    private static async Task<JsonElement?> Body(HttpContext context, CancellationToken token)
    {
        if (context.Request.ContentLength is > MaxBody) return null;
        using var stream = new MemoryStream();
        var buffer = new byte[4096];
        int count;
        while ((count = await context.Request.Body.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            if (stream.Length + count > MaxBody) return null;
            await stream.WriteAsync(buffer.AsMemory(0, count), token);
        }
        if (stream.Length == 0) return null;
        try
        {
            using var json = JsonDocument.Parse(stream.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
            return json.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    private static bool Origin(HttpContext context, TravelOptions options)
    {
        var origin = context.Request.Headers.Origin;
        return origin.Count <= 1 && (origin.Count == 0 || options.AllowedOrigins.Contains(origin.ToString(), StringComparer.Ordinal));
    }

    private static bool Accept(HttpContext context)
    {
        var values = context.Request.Headers.Accept;
        if (values.Count == 0) return true;
        var media = values.SelectMany(value => (value ?? "").Split(',')).Select(value =>
            MediaTypeHeaderValue.TryParse(value, out var parsed) ? parsed : null).Where(value => value is not null).ToArray();
        foreach (var type in new[] { "application/json", "application/*", "*/*" })
        {
            var matching = media.Where(value => value!.MediaType.Equals(type, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matching.Length > 0) return matching.Any(value => value!.Quality != 0);
        }
        return false;
    }

    private static bool JsonContent(string? value)
    {
        if (!MediaTypeHeaderValue.TryParse(value, out var media) ||
            !media.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)) return false;
        var charset = media.Charset.ToString();
        if (charset.Length >= 2 && charset[0] == '"' && charset[^1] == '"') charset = charset[1..^1];
        return charset.Length == 0 || charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Property(JsonElement value, string property, out string text)
    {
        text = "";
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(property, out var item) || item.ValueKind != JsonValueKind.String) return false;
        text = item.GetString() ?? "";
        return true;
    }

    private static bool Scope(string value, out string scope)
    {
        scope = value == "read" ? "read" : value is "write" or "read write" or "write read" or "read,write" or "write,read" ? "write" : "";
        return scope != "";
    }

    private static bool Id(string? value) => Guid.TryParseExact(value, "D", out _);
    private static void Headers(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.Vary = "Authorization, Cookie";
    }

    private string? Challenge(HttpContext context)
    {
        var parameters = new List<string>();
        if (context.Request.Headers.Authorization.Count > 0 || context.Request.Headers["X-Travel-MCP-Authorization"].Count > 0)
            parameters.Add("error=\"invalid_token\"");
        var configuration = options.Value;
        var path = context.Request.Path.Value?.TrimEnd('/');
        var resource = string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase) ? "/mcp" :
            string.Equals(path, "/api/mcp", StringComparison.OrdinalIgnoreCase) ? "/api/mcp" : null;
        if (configuration.McpAuthorizationServers.Length == 0 || resource is null || !McpOAuthConfiguration.MatchesResource(
            configuration.McpOAuthAudience ?? new Uri(configuration.McpPublicOrigin!).GetLeftPart(UriPartial.Authority) + resource,
            configuration.McpPublicOrigin!, resource)) return Bearer(parameters);
        var origin = new Uri(configuration.McpPublicOrigin!).GetLeftPart(UriPartial.Authority);
        var metadata = resource == "/api/mcp" ? resource + Discovery : Discovery + resource;
        parameters.Add($"resource_metadata=\"{origin}{metadata}\"");
        if (configuration.McpOAuthScopes.Length > 0) parameters.Add($"scope=\"{string.Join(' ', configuration.McpOAuthScopes)}\"");
        return Bearer(parameters);
    }

    private static string Bearer(List<string> parameters) => parameters.Count == 0 ? "Bearer" : "Bearer " + string.Join(", ", parameters);

    private IResult Unauthorized(HttpContext context)
    {
        if (Challenge(context) is { } challenge) context.Response.Headers.WWWAuthenticate = challenge;
        return Http.Error(Http.Unauthorized);
    }

    private static IResult Rpc(JsonElement? id, object result) => Results.Json(new { jsonrpc = "2.0", id, result });
    private static IResult Rpc(JsonElement? id, int code, string message, int status) => Results.Json(new
        { jsonrpc = "2.0", id, error = new { code, message } }, statusCode: status);
    private static Invocation Invalid() => new(null, "invalid", new(-32602, "Invalid tool arguments.", 400));
    private static Invocation Ok(object value) => new(value, "ok", null);
    private static Invocation Cached(JsonElement row) => new(JsonSerializer.Deserialize<JsonElement>(row.Text("result")), "ok", null);
    internal static bool MatchesSuggestion(string title, string? prompt) => prompt is null || title.Contains(prompt, StringComparison.OrdinalIgnoreCase);
    private string? SuggestionCheckedAt(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { return TripImport.ToUtc(value) <= clock.GetUtcNow() ? value : null; }
        catch (FormatException) { return null; }
    }

    private void Measure(string operation, string outcome)
    {
        Calls.Add(1, new("operation", operation), new("outcome", outcome));
        logger.LogInformation("MCP {Operation} {Outcome}", operation, outcome);
    }

    private static void Denied(string operation) => Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", operation));

    private sealed record McpGrant(string TripId, string Scope);
    private sealed record Invocation(object? Value, string Outcome, McpError? Error);
    private sealed record McpError(int Code, string Message, int Status);
    private sealed record Tool(string Name, string Title, string Description, bool Write, object InputSchema, object OutputSchema, object Annotations);

    private static readonly Tool[] Tools =
    [
        new("travel.get_trip", "Read a trip", "Read a trip. Requires read scope (cookie sessions default to read).", false,
            Schema(["tripId"], new() { ["tripId"] = IdSchema() }),
            Schema(["tripId", "title", "slug", "revision", "role", "startDate", "endDate", "archivedAt", "timeZone"], new()
            {
                ["tripId"] = IdSchema(), ["title"] = StringSchema(), ["slug"] = StringSchema(), ["revision"] = new { type = "integer" },
                ["role"] = new { type = "string", @enum = new[] { "owner", "editor", "viewer" } }, ["startDate"] = NullableString(),
                ["endDate"] = NullableString(), ["archivedAt"] = NullableString(), ["timeZone"] = NullableString()
            }), new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }),
        new("travel.update_trip", "Update a trip title", "Update a trip title. Requires a trip-bound write grant, editor/owner role, revision and an idempotency key.", true,
            Schema(["tripId", "title", "revision", "idempotencyKey"], new() { ["tripId"] = IdSchema(), ["title"] = new { type = "string", minLength = 1, maxLength = 120 },
                ["revision"] = new { type = "integer", minimum = 1 }, ["idempotencyKey"] = KeySchema() }),
            Schema(["tripId", "title", "revision"], new() { ["tripId"] = IdSchema(), ["title"] = StringSchema(), ["revision"] = new { type = "integer" } }),
            new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }),
        new("travel.suggest_itinerary", "Read itinerary suggestions", "Read sourced planning suggestions; never confirms or books a reservation and excludes reservation-linked itinerary entries. Optional sourceKey is a trip-local source key; prompt narrows titles and returns no suggestions if none match.", false,
            Schema(["tripId"], new() { ["tripId"] = IdSchema(), ["sourceKey"] = new { type = "string", maxLength = 64 },
                ["prompt"] = new { type = "string", maxLength = 500 } }),
            Schema(["tripId", "status", "confirmed", "suggestions"], new()
            {
                ["tripId"] = IdSchema(), ["status"] = new { type = "string", @enum = new[] { "suggested", "unverified" } },
                ["confirmed"] = new { type = "boolean", @const = false }, ["suggestions"] = new { type = "array", items = Schema(
                    ["title", "sourceId", "sourceReference", "sourceStatus", "sourceCheckedAt", "status", "confirmed"], new()
                    {
                        ["title"] = StringSchema(), ["sourceId"] = StringSchema(), ["sourceReference"] = StringSchema(),
                        ["sourceStatus"] = new { type = "string", @enum = new[] { "confirmed", "suggested", "unverified", "conflicted", "stale" } },
                        ["sourceCheckedAt"] = new { type = new[] { "string", "null" }, format = "date-time" },
                        ["status"] = new { type = "string", @enum = new[] { "suggested" } }, ["confirmed"] = new { type = "boolean", @const = false }
                    }) }
            }),
            new { readOnlyHint = true, destructiveHint = false, idempotentHint = true, openWorldHint = false }),
        new("travel.approve_action", "Approve or reject an action", "Explicitly approve or reject exactly one simulated action and target for this actor and trip. Approval expires in ten minutes and is single-use. Rejection invalidates pending exact approvals. Requires write scope.", true,
            Schema(["tripId", "action", "target", "idempotencyKey"], new() { ["tripId"] = IdSchema(), ["action"] = ActionSchema(),
                ["target"] = new { type = "string", maxLength = 64 }, ["idempotencyKey"] = KeySchema(),
                ["decision"] = new { type = "string", @enum = new[] { "approve", "reject" } }, ["approved"] = new { type = "boolean" }, ["approvalId"] = IdSchema() }),
            Schema(["approvalId", "tripId", "action", "target", "decision", "expiresAt"], new()
            {
                ["approvalId"] = IdSchema(), ["tripId"] = IdSchema(), ["action"] = ActionSchema(), ["target"] = StringSchema(),
                ["decision"] = new { type = "string", @enum = new[] { "approved", "rejected" } }, ["expiresAt"] = StringSchema()
            }),
            new { readOnlyHint = false, destructiveHint = false, idempotentHint = true, openWorldHint = false }),
        new("travel.external_action", "Simulate a consequential action", "Simulate a consequential action; never books or pays. Requires exact approval for this actor, trip, action and target plus an idempotency key.", true,
            Schema(["tripId", "action", "target", "approvalId", "idempotencyKey"], new() { ["tripId"] = IdSchema(), ["action"] = ActionSchema(),
                ["target"] = new { type = "string", maxLength = 64 }, ["approvalId"] = IdSchema(), ["idempotencyKey"] = KeySchema() }),
            Schema(["tripId", "action", "target", "effectId", "simulated"], new()
            {
                ["tripId"] = IdSchema(), ["action"] = ActionSchema(), ["target"] = StringSchema(), ["effectId"] = IdSchema(),
                ["simulated"] = new { type = "boolean", @const = true }
            }),
            new { readOnlyHint = false, destructiveHint = true, idempotentHint = true, openWorldHint = false }),
        new(FeedbackTool, "Publish feedback", "Create a public GitHub feedback issue. Requires explicit publish=true consent; no trip data is attached. Any authenticated traveler can use it; a read grant is sufficient. Do not include private data. Retries can duplicate issues if GitHub confirmation is lost.", false,
            Schema(["kind", "title", "details", "publish"], new() { ["kind"] = new { type = "string", @enum = new[] { "Bug", "Feature", "General" } },
                ["title"] = new { type = "string", minLength = 3, maxLength = 120 }, ["details"] = new { type = "string", minLength = 10, maxLength = 4000 },
                ["publish"] = new { type = "boolean", @const = true } }),
            Schema(["issueUrl"], new() { ["issueUrl"] = new { type = "string", format = "uri" } }),
            new { readOnlyHint = false, destructiveHint = true, idempotentHint = false, openWorldHint = true })
    ];

    private static object Schema(string[] required, Dictionary<string, object> properties) => new { type = "object", properties, required, additionalProperties = false };
    private static object StringSchema() => new { type = "string" };
    private static object NullableString() => new { type = new[] { "string", "null" } };
    private static object IdSchema() => new { type = "string", format = "uuid" };
    private static object KeySchema() => new { type = "string", pattern = "^[A-Za-z0-9_-]{1,128}$" };
    private static object ActionSchema() => new { type = "string", @enum = Actions };
}

internal static class McpSql
{
    private const string SuggestionWhitespace = "char(9,10,11,12,13,32,133,160,5760,8192,8193,8194,8195,8196,8197,8198,8199,8200,8201,8202,8232,8233,8239,8287,12288)";
    private const string SuggestionColumns = """
        SELECT i.title,i.source_id,i.source_reference,s.status AS source_status,s.type AS source_type,s.checked_at AS source_checked_at,
          f.stale AS source_stale,f.max_age_seconds AS source_max_age_seconds,i.position,i.key FROM itinerary_entries i
        JOIN sources s ON s.id=i.source_id AND s.trip_id=i.trip_id
        LEFT JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id
        WHERE i.trip_id=(SELECT trip FROM filters) AND ((SELECT source FROM filters) IS NULL OR s.key=(SELECT source FROM filters))
          AND i.reservation_id IS NULL
          AND length(trim(i.source_id,
        """ + SuggestionWhitespace + "))>0 AND length(trim(i.source_reference," + SuggestionWhitespace + "))>0 AND i.source_reference=s.reference";
    internal const string Grant = """
        INSERT INTO mcp_grants(id,actor_id,trip_id,session_id,token_hash,scope,created_at,expires_at)
        SELECT ?,?,?,?,?,?,?,min(?,s.expires_at) FROM sessions s
        WHERE EXISTS(SELECT 1 FROM trip_members WHERE user_id=? AND trip_id=?)
          AND s.id=? AND s.user_id=? AND s.revoked_at IS NULL AND s.expires_at>?
        RETURNING id,expires_at
        """;
    internal const string GrantBound = """
        WITH candidate(id,actor_id,trip_id,session_id,token_hash,scope,created_at,expires_at) AS (
          SELECT ?,?,?,?,?,?,?,min(?,s.expires_at) FROM sessions s
          WHERE EXISTS(SELECT 1 FROM trip_members WHERE user_id=? AND trip_id=?)
            AND s.id=? AND s.user_id=? AND s.revoked_at IS NULL AND s.expires_at>?
        )
        INSERT INTO mcp_grant_binding_requests(id,actor_id,trip_id,session_id,token_hash,scope,created_at,expires_at,issuer,subject_hash)
        SELECT id,actor_id,trip_id,session_id,token_hash,scope,created_at,expires_at,?,? FROM candidate
        WHERE NOT EXISTS(SELECT 1 FROM mcp_oauth_bindings b JOIN mcp_grants other ON other.id=b.grant_id
            JOIN sessions live ON live.id=other.session_id AND live.user_id=other.actor_id
            WHERE b.issuer=? AND b.subject_hash=? AND other.revoked_at IS NULL AND other.expires_at>?
              AND live.revoked_at IS NULL AND live.expires_at>?)
        RETURNING id,expires_at
        """;
    internal const string BoundGrant = """
        SELECT g.id FROM mcp_oauth_bindings b JOIN mcp_grants g ON g.id=b.grant_id
        JOIN sessions s ON s.id=g.session_id AND s.user_id=g.actor_id
        WHERE b.issuer=? AND b.subject_hash=? AND g.actor_id=? AND g.revoked_at IS NULL AND g.expires_at>?
          AND s.revoked_at IS NULL AND s.expires_at>?
        """;
    internal const string Revoke = "UPDATE mcp_grants SET revoked_at=? WHERE id=? AND actor_id=? AND revoked_at IS NULL RETURNING id";
    internal const string Authenticate = """
        SELECT g.actor_id,g.trip_id,g.scope,g.session_id,s.csrf_hash,u.is_owner
        FROM mcp_grants g JOIN sessions s ON s.id=g.session_id AND s.user_id=g.actor_id JOIN users u ON u.id=g.actor_id
        WHERE g.token_hash=? AND g.revoked_at IS NULL AND g.expires_at>? AND s.revoked_at IS NULL AND s.expires_at>?
        """;
    internal const string Bind = """
        INSERT INTO mcp_oauth_bindings(grant_id,issuer,subject_hash,bound_at)
        SELECT g.id,?,?,? FROM mcp_grants g JOIN sessions s ON s.id=g.session_id AND s.user_id=g.actor_id
        WHERE g.id=? AND g.actor_id=? AND g.session_id=? AND g.revoked_at IS NULL AND g.expires_at>?
          AND s.revoked_at IS NULL AND s.expires_at>?
          AND EXISTS(SELECT 1 FROM trip_members m WHERE m.trip_id=g.trip_id AND m.user_id=g.actor_id)
          AND NOT EXISTS(SELECT 1 FROM mcp_oauth_bindings b JOIN mcp_grants other ON other.id=b.grant_id
            JOIN sessions s ON s.id=other.session_id AND s.user_id=other.actor_id
            WHERE b.grant_id<>g.id AND b.issuer=? AND b.subject_hash=? AND other.revoked_at IS NULL AND other.expires_at>?
              AND s.revoked_at IS NULL AND s.expires_at>?)
        ON CONFLICT(grant_id) DO UPDATE SET issuer=excluded.issuer,subject_hash=excluded.subject_hash,bound_at=excluded.bound_at
        RETURNING grant_id AS id
        """;
    internal const string Unbind = """
        DELETE FROM mcp_oauth_bindings WHERE grant_id IN (
          SELECT g.id FROM mcp_grants g JOIN sessions s ON s.id=g.session_id AND s.user_id=g.actor_id
          WHERE g.id=? AND g.actor_id=? AND g.session_id=? AND g.revoked_at IS NULL AND g.expires_at>?
            AND s.revoked_at IS NULL AND s.expires_at>?)
        RETURNING grant_id AS id
        """;
    internal const string ExternalAuthenticate = """
        SELECT g.actor_id,g.trip_id,g.scope,g.session_id,s.csrf_hash,u.is_owner
        FROM mcp_grants g JOIN sessions s ON s.id=g.session_id AND s.user_id=g.actor_id JOIN users u ON u.id=g.actor_id
        JOIN mcp_oauth_bindings b ON b.grant_id=g.id
        WHERE b.issuer=? AND b.subject_hash=? AND g.revoked_at IS NULL AND g.expires_at>?
          AND s.revoked_at IS NULL AND s.expires_at>?
          AND EXISTS(SELECT 1 FROM trip_members m WHERE m.trip_id=g.trip_id AND m.user_id=g.actor_id)
        """;
    internal const string Find = "SELECT id,tool,fingerprint,result FROM mcp_commands WHERE actor_id=? AND trip_id=? AND request_key=?";
    internal const string Command = """
        INSERT INTO mcp_commands(id,actor_id,trip_id,tool,request_key,fingerprint,approval_id,action,target,title,revision,created_at,expires_at,decision)
        SELECT ?,?,?,?,?,?,?,?,?,?,?,?,?,?
        WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role IN ('owner','editor'))
          AND (?='travel.approve_action' OR (?='travel.update_trip' AND EXISTS(SELECT 1 FROM trips WHERE id=? AND revision=?))
            OR (?='travel.external_action' AND EXISTS(SELECT 1 FROM mcp_approvals WHERE id=? AND actor_id=? AND trip_id=?
              AND action=? AND target=? AND consumed_at IS NULL AND rejected_at IS NULL AND expires_at>?)))
        ON CONFLICT(actor_id,trip_id,request_key) DO NOTHING RETURNING id
        """;
    internal const string SuggestionVersion = """
        SELECT CAST(COALESCE(v.revision,0) AS TEXT) AS version FROM trips t
        LEFT JOIN m05_suggestion_versions v ON v.trip_id=t.id WHERE t.id=?
        """;
    internal const string Suggestions = "WITH filters(trip,source,prompt) AS (VALUES(?,?,?)) " + SuggestionColumns +
        " ORDER BY i.position,i.key LIMIT (SELECT CASE WHEN prompt IS NULL THEN 20 ELSE 256 END FROM filters)";
    internal const string SuggestionsSnapshot = """
        WITH filters(trip,source,prompt) AS (VALUES(?,?,?)),
        snapshot AS (SELECT CAST(COALESCE(v.revision,0) AS TEXT) AS version FROM trips t
          LEFT JOIN m05_suggestion_versions v ON v.trip_id=t.id WHERE t.id=(SELECT trip FROM filters)),
        candidates AS (
        """ + SuggestionColumns + """
          ORDER BY i.position,i.key LIMIT (SELECT CASE WHEN prompt IS NULL THEN 20 ELSE 256 END FROM filters)
        )
        SELECT c.*,s.version AS snapshot_version,1 AS atomic_snapshot FROM candidates c CROSS JOIN snapshot s
        UNION ALL SELECT NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,s.version,1 FROM snapshot s
        WHERE NOT EXISTS(SELECT 1 FROM candidates)
        """;
    internal const string SuggestionPage = "WITH filters(trip,source,prompt,cursor_position,cursor_key) AS (VALUES(?,?,?,?,?)) " + SuggestionColumns +
        " AND (i.position,i.key)>((SELECT cursor_position FROM filters),(SELECT cursor_key FROM filters)) ORDER BY i.position,i.key LIMIT (SELECT CASE WHEN prompt IS NULL THEN 20 ELSE 256 END FROM filters)";
}
