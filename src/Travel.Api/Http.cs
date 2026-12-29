using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Travel.Api.Data;

namespace Travel.Api;

public sealed record OperationName(string Value);
public sealed record Principal(string UserId, string SessionId, string CsrfHash, bool IsOwner);
public sealed record ApiError(int Status, string Code, string Message);

public static class Http
{
    public const string SessionCookie = "__Host-travel_session";
    public const string CsrfCookie = "__Host-travel_csrf";
    public const string CsrfHeader = "X-Travel-CSRF";
    public const string BootstrapHeader = "X-Travel-Bootstrap-Key";
    public static readonly ApiError Unauthorized = new(401, "unauthorized", "A valid session is required.");
    public static readonly ApiError Forbidden = new(403, "forbidden", "The operation is not permitted.");
    public static readonly ApiError NotFound = new(404, "not_found", "The resource was not found.");
    public static readonly ApiError Invalid = new(400, "invalid_request", "The request is invalid.");
    public static readonly ApiError Conflict = new(409, "conflict", "The operation conflicts with the current state.");
    public static readonly ApiError Unavailable = new(503, "unavailable", "The data service is unavailable.");
    public static readonly ApiError TooMany = new(429, "too_many_requests", "Too many requests.");
    public static readonly ApiError Internal = new(500, "internal_error", "The operation could not be completed.");

    public static Principal Principal(HttpContext context) => (Principal)context.Items[typeof(Principal)]!;

    public static IResult Error(ApiError error) => Results.Json(new { error = new { code = error.Code, message = error.Message } },
        statusCode: error.Status);

    public static IResult Json(object value, int status = 200) => Results.Json(value, statusCode: status);

    public static string? Cookie(HttpContext context, string name) => context.Request.Cookies[name];

    public static void SessionCookies(HttpContext context, string token, string csrf, DateTimeOffset expires)
    {
        var common = new CookieOptions { Path = "/", Secure = true, SameSite = SameSiteMode.Strict, Expires = expires, IsEssential = true };
        context.Response.Cookies.Append(SessionCookie, token, new CookieOptions
        {
            Path = common.Path, Secure = common.Secure, SameSite = common.SameSite, Expires = common.Expires, IsEssential = true, HttpOnly = true
        });
        context.Response.Cookies.Append(CsrfCookie, csrf, new CookieOptions
        {
            Path = common.Path, Secure = common.Secure, SameSite = common.SameSite, Expires = common.Expires, IsEssential = true, HttpOnly = false
        });
    }

    public static void ClearCookies(HttpContext context)
    {
        foreach (var cookie in new[] { SessionCookie, CsrfCookie })
            context.Response.Cookies.Delete(cookie, new CookieOptions { Path = "/", Secure = true, SameSite = SameSiteMode.Strict, IsEssential = true });
    }

    public static bool SafeMutation(HttpContext context, TravelOptions options)
    {
        if (OidcService.IsCallback(context.Request.Path.Value ?? "")) return true;
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && !options.AllowedOrigins.Contains(origin, StringComparer.Ordinal)) return false;
        if (Cookie(context, SessionCookie) is null) return true;
        if (context.Items[typeof(Principal)] is not Principal principal) return Public(context.Request.Path.Value ?? "");
        if (origin.Length == 0 || context.Request.Headers[CsrfHeader].Count != 1) return false;
        return TokenService.IsToken(context.Request.Headers[CsrfHeader].ToString()) &&
            TokenService.Equal(principal.CsrfHash, TokenService.Hash(context.Request.Headers[CsrfHeader].ToString()));
    }

    public static async Task<bool> Authenticate(HttpContext context, IWorkerGateway gateway, TimeProvider clock)
    {
        var token = Cookie(context, SessionCookie);
        if (!TokenService.IsToken(token)) return false;
        var row = (await gateway.Query(Sql.Session, [TokenService.Hash(token!), Stamp(clock.GetUtcNow())], context.RequestAborted)).First;
        if (row is null) return false;
        context.Items[typeof(Principal)] = new Principal(row.Value.Text("user_id"), row.Value.Text("id"), row.Value.Text("csrf_hash"), row.Value.Boolean("is_owner"));
        return true;
    }

    public static bool Public(string path) => path is "/api/v1/auth/bootstrap" or "/api/v1/auth/accept-invite" or
        "/api/v1/auth/invites/redeem" or "/api/v1/auth/recovery" or "/api/v1/feedback" or "/api/v1/auth/oidc" or
        "/api/v1/auth/oidc/signin" or TripItRegistration.CallbackPath || path.StartsWith("/api/v1/auth/oidc/signin/", StringComparison.Ordinal) || OidcService.IsCallback(path);

    public static bool Mutation(string method) => method is "POST" or "PUT" or "PATCH" or "DELETE";

    public static string Stamp(DateTimeOffset time) => time.UtcDateTime.ToString("O");

    public static async Task Middleware(HttpContext context, Func<Task> next, IWorkerGateway gateway, TimeProvider clock,
        IOptions<TravelOptions> options, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("Travel.Api.Observability");
        var path = context.Request.Path.Value ?? "";
        if (!path.StartsWith("/api/v1", StringComparison.Ordinal))
        {
            await next();
            return;
        }
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
        var timer = Stopwatch.StartNew();
        var operation = "unmatched";
        var outcome = "failure";
        using var activity = Observability.Activities.StartActivity("http.request", ActivityKind.Server);
        try
        {
            if (Mutation(context.Request.Method) && !OidcService.IsCallback(path) && context.Request.Headers.Origin.Count > 1)
            {
                outcome = "forbidden";
                Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", "origin"));
                await Error(Forbidden).ExecuteAsync(context);
                return;
            }
            var authenticated = path == "/api/v1/feedback" || await Authenticate(context, gateway, clock);
            if (!Public(path) && !authenticated)
            {
                if (Cookie(context, SessionCookie) is not null) Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", "session"));
                outcome = "unauthorized";
                await Error(Unauthorized).ExecuteAsync(context);
                return;
            }
            if (Mutation(context.Request.Method) && !SafeMutation(context, options.Value))
            {
                outcome = "forbidden";
                Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", "origin"));
                await Error(Forbidden).ExecuteAsync(context);
                return;
            }
            await next();
            if (context.GetEndpoint()?.Metadata.GetMetadata<OperationName>() is { } metadata) operation = metadata.Value;
            outcome = context.Response.StatusCode < 400 ? "ok" : context.Response.StatusCode switch
            {
                400 => "invalid", 401 => "unauthorized", 403 => "forbidden", 404 => "not_found", 409 => "conflict",
                429 => "limited", _ => "failure"
            };
        }
        catch (Exception exception) when (exception is CollaborationScanPendingException or InvitationScanPendingException)
        {
            if (context.Response.HasStarted) throw;
            context.Response.Headers.Remove("Set-Cookie");
            context.Response.Headers.RetryAfter = "1";
            outcome = "pending";
            await Error(Unavailable).ExecuteAsync(context);
        }
        catch (DataUnavailableException)
        {
            if (context.Response.HasStarted) throw;
            context.Response.Headers.Remove("Set-Cookie");
            outcome = "failure";
            await Error(Unavailable).ExecuteAsync(context);
        }
        catch (BadHttpRequestException)
        {
            if (context.Response.HasStarted) throw;
            context.Response.Headers.Remove("Set-Cookie");
            outcome = "invalid";
            await Error(Invalid).ExecuteAsync(context);
        }
        catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
        {
            if (context.Response.HasStarted) throw;
            context.Response.Headers.Remove("Set-Cookie");
            outcome = "failure";
            await Error(Internal).ExecuteAsync(context);
        }
        finally
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<OperationName>() is { } metadata) operation = metadata.Value;
            activity?.SetTag("operation", operation);
            activity?.SetTag("outcome", outcome);
            activity?.SetTag("http.response.status_code", context.Response.StatusCode);
            Observability.Requests.Add(1, new("operation", operation), new("outcome", outcome));
            Observability.RequestDuration.Record(timer.Elapsed.TotalMilliseconds, new("operation", operation), new("outcome", outcome));
            logger.LogInformation("Request {Operation} {Outcome} {Status}", operation, outcome, context.Response.StatusCode);
        }
    }
}
