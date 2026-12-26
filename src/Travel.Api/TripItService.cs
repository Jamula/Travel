using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Travel.Api.Data;

namespace Travel.Api;

public sealed record TripItSelection(string? ProviderTripId);

public static class TripItRegistration
{
    public const string CallbackPath = "/api/v1/integrations/tripit/callback";
    public const string CookiePrefix = "__Host-tripit_";

    public static IServiceCollection AddTripIt(this IServiceCollection services)
    {
        services.AddHttpClient<TripItClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddScoped<TripItService>();
        services.AddHostedService<TripItCleanupService>();
        return services;
    }

    public static RouteGroupBuilder MapTripIt(this RouteGroupBuilder api)
    {
        api.MapPost("/trips/{tripId}/integrations/tripit/authorization", (string tripId, HttpContext context, TripItService service, CancellationToken token) =>
            service.Start(tripId, Http.Principal(context).UserId, context, token)).WithMetadata(new OperationName("tripit.authorize"));
        api.MapGet("/integrations/tripit/callback", (string? state, string? oauth_token, HttpContext context, TripItService service, CancellationToken token) =>
            service.Callback(state, oauth_token, context, token)).WithMetadata(new OperationName("tripit.callback")).RequireRateLimiting("public-auth");
        api.MapGet("/trips/{tripId}/integrations/tripit/status", (string tripId, HttpContext context, TripItService service, CancellationToken token) =>
            service.Status(tripId, Http.Principal(context).UserId, token)).WithMetadata(new OperationName("tripit.status"));
        api.MapDelete("/trips/{tripId}/integrations/tripit/authorization", (string tripId, HttpContext context, TripItService service, CancellationToken token) =>
            service.Revoke(tripId, Http.Principal(context).UserId, token)).WithMetadata(new OperationName("tripit.revoke"));
        api.MapGet("/trips/{tripId}/integrations/tripit/trips", (string tripId, int? page, bool? past, HttpContext context, TripItService service, CancellationToken token) =>
            service.Trips(tripId, Http.Principal(context).UserId, page ?? 1, past ?? false, token)).WithMetadata(new OperationName("tripit.trips"));
        api.MapGet("/trips/{tripId}/integrations/tripit/trips/{providerTripId}", (string tripId, string providerTripId, HttpContext context, TripItService service, CancellationToken token) =>
            service.Preview(tripId, Http.Principal(context).UserId, providerTripId, token)).WithMetadata(new OperationName("tripit.preview"));
        api.MapGet("/trips/{tripId}/integrations/tripit/objects/{type}/{objectId}", (string tripId, string type, string objectId, HttpContext context, TripItService service, CancellationToken token) =>
            service.Object(tripId, Http.Principal(context).UserId, type, objectId, token)).WithMetadata(new OperationName("tripit.object"));
        api.MapPost("/trips/{tripId}/integrations/tripit/drafts", (string tripId, TripItSelection body, HttpContext context, TripItService service, CancellationToken token) =>
            service.Select(tripId, Http.Principal(context).UserId, body.ProviderTripId, token)).WithMetadata(new OperationName("tripit.draft.select"));
        api.MapGet("/trips/{tripId}/integrations/tripit/drafts/{providerTripId}", (string tripId, string providerTripId, HttpContext context, TripItService service, CancellationToken token) =>
            service.Draft(tripId, Http.Principal(context).UserId, providerTripId, token)).WithMetadata(new OperationName("tripit.draft.read"));
        api.MapDelete("/trips/{tripId}/integrations/tripit/drafts/{providerTripId}", (string tripId, string providerTripId, HttpContext context, TripItService service, CancellationToken token) =>
            service.Discard(tripId, Http.Principal(context).UserId, providerTripId, token)).WithMetadata(new OperationName("tripit.draft.delete"));
        return api;
    }
}

public sealed class TripItService(IWorkerGateway data, TripItClient client, IOptions<TravelOptions> options, TimeProvider clock)
{
    internal static async Task CleanupOwnership(IWorkerGateway data, string trip, string user, CancellationToken token)
    {
        var generation = (await data.Query(TripItSql.Generation, [trip, user], token)).First?.Number("generation") ?? 0;
        while ((await data.Query(TripItSql.DeleteOwnerState, [trip, user, generation], token)).Rows.Count == 25) { }
        while ((await data.Query(TripItSql.DeleteOwnerDrafts, [trip, user, generation], token)).Rows.Count == 25) { }
    }

    public async Task<IResult> Start(string trip, string user, HttpContext context, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        Enabled();
        var now = clock.GetUtcNow();
        var generation = await Generation(trip, user, token);
        await data.Query(TripItSql.DeleteRequests, [trip, user, generation, Http.Stamp(now)], token);
        var state = TokenService.NewToken();
        var request = await client.RequestToken(token);
        var id = StateId(state);
        var binding = TokenService.NewToken();
        if (!await Save(id, trip, user, "request", request, now.AddMinutes(10), now, generation, TokenService.Hash(binding), Http.Principal(context).SessionId, token))
            return Http.Error(Http.Conflict);
        context.Response.Cookies.Append(CookieName(state), binding, CookieOptions());
        var callback = options.Value.TripIt.CallbackUrl + "?state=" + Uri.EscapeDataString(state);
        return Http.Json(new { authorizationUrl = client.AuthorizationUrl(request.Token, callback), expiresAt = now.AddMinutes(10) }, 201);
    });

    public async Task<IResult> Callback(string? state, string? providerToken, HttpContext context, CancellationToken token) => await Run(async () =>
    {
        if (!TokenService.IsToken(state) || string.IsNullOrWhiteSpace(providerToken) || providerToken.Length > 4096)
            return Http.Error(new ApiError(400, "tripit_invalid_callback", "The TripIt authorization callback is invalid."));
        Enabled();
        var id = StateId(state!);
        var cookie = context.Request.Cookies[CookieName(state!)];
        if (!TokenService.IsToken(cookie)) return Http.Error(new ApiError(403, "tripit_access_denied", "TripIt authorization must be completed in the initiating browser."));
        var row = (await data.Query(TripItSql.State, [id], token)).First;
        if (row is not { } current || current.Text("kind") != "request" || !Active(current.OptionalText("expires_at")))
            return Http.Error(new ApiError(400, "tripit_invalid_callback", "The TripIt authorization callback is invalid or expired."));
        if (!TokenService.Equal(current.Text("binding") ?? "", TokenService.Hash(cookie!)))
            return Http.Error(new ApiError(403, "tripit_access_denied", "TripIt authorization must be completed in the initiating browser."));
        var request = Unprotect(current, id);
        if (request is null || !TokenService.Equal(request.Token, providerToken!))
            return Http.Error(new ApiError(403, "tripit_access_denied", "TripIt denied authorization or the request token did not match."));
        var generation = current.Number("generation");
        var session = current.OptionalText("session_id");
        if (session is null || (await data.Query(TripItSql.SessionActive, [session, current.Text("owner_id"), Http.Stamp(clock.GetUtcNow())], token)).First is null)
            return Http.Error(Http.Conflict);
        var access = await client.AccessToken(request, token);
        var trip = current.Text("trip_id");
        var user = current.Text("owner_id");
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        var now = clock.GetUtcNow();
        var key = options.Value.TripIt.TokenProtectionKey!;
        var accessId = AccessId(trip, user);
        var completed = (await data.Query(TripItSql.Complete, [id, accessId, trip, user, generation,
            TripItProtection.Encrypt(key, access.Token, accessId + ":token"), TripItProtection.Encrypt(key, access.Secret, accessId + ":secret"),
            Http.Stamp(now.AddYears(10)), Http.Stamp(now), id, trip, user, generation, Http.Stamp(now), trip, user, trip, user, generation,
            id, user, Http.Stamp(now)], token)).First;
        if (completed is null)
        {
            if (options.Value.TripIt.RevocationUrl is not null &&
                (await Generation(trip, user, token) != generation || (await data.Query(TripItSql.SessionActive, [session, user, Http.Stamp(clock.GetUtcNow())], token)).First is null))
            {
                try { await client.Revoke(access, CancellationToken.None); }
                catch (TripItException) { return Http.Error(new ApiError(502, "tripit_provider_revocation_failed", "TripIt could not revoke the discarded authorization.")); }
            }
            return Http.Error(Http.Conflict);
        }
        context.Response.Cookies.Delete(CookieName(state!), CookieOptions(false));
        return Http.Json(new { authorized = true, tripId = trip });
    });

    public async Task<IResult> Status(string trip, string user, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        var access = await Credential(trip, user, token);
        return Http.Json(new { configured = options.Value.TripIt.Enabled, authorized = access is not null });
    });

    public async Task<IResult> Revoke(string trip, string user, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        var access = await Credential(trip, user, token);
        var now = clock.GetUtcNow();
        var revoked = (await data.Query(TripItSql.Revoke, [GenerationId(trip, user), AccessId(trip, user), trip, user, Http.Stamp(now), trip, user], token)).First;
        if (revoked is null) return Http.Error(Http.Conflict);
        var generation = await Generation(trip, user, token);
        while ((await data.Query(TripItSql.DeleteRequests, [trip, user, generation, Http.Stamp(now)], token)).Rows.Count == 25) { }
        string? warning = null;
        if (access is not null && options.Value.TripIt.RevocationUrl is not null)
        {
            try { await client.Revoke(access, token); }
            catch (TripItException) { warning = "provider_revocation_failed"; }
        }
        return Http.Json(new { revoked = true, providerRevocation = access is null ? "not_authorized" :
            options.Value.TripIt.RevocationUrl is null ? "local_only" : warning is null ? "revoked" : "failed", warning });
    });

    public async Task<IResult> Trips(string trip, string user, int page, bool past, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        if (page is < 1 or > 10000) return Http.Error(Http.Invalid);
        var access = await RequireCredential(trip, user, token);
        var root = await client.ListTrips(access, page, past, token);
        return Http.Json(new { trips = TripItDrafts.Trips(root), page, maxPage = TripItDrafts.MaxPage(root), past,
            warnings = TripItDrafts.TripWarnings(root).Concat(ProviderWarnings(root)).Distinct().ToArray() });
    });

    public async Task<IResult> Object(string trip, string user, string type, string objectId, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        var access = await RequireCredential(trip, user, token);
        return Http.Json(await client.GetObject(type, objectId, access, token));
    });

    public async Task<IResult> Preview(string trip, string user, string providerTripId, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        var access = await RequireCredential(trip, user, token);
        return Http.Json(await ReadDraft(providerTripId, access, token));
    });

    public async Task<IResult> Select(string trip, string user, string? providerTripId, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        if (string.IsNullOrWhiteSpace(providerTripId)) return Http.Error(Http.Invalid);
        var generation = await Generation(trip, user, token);
        var access = await RequireCredential(trip, user, token, generation);
        var draft = await ReadDraft(providerTripId, access, token);
        var now = Http.Stamp(clock.GetUtcNow());
        var id = TokenService.Hash(trip + "\0" + user + "\0" + providerTripId);
        var saved = (await data.Query(TripItSql.SaveDraft, [id, trip, user, providerTripId, TripItDrafts.Serialize(draft), now, now, generation,
            trip, user, trip, user, generation], token)).First;
        return saved is null ? Http.Error(Http.Conflict) : Http.Json(new { draft, committed = false }, 201);
    });

    public async Task<IResult> Draft(string trip, string user, string providerTripId, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        var row = (await data.Query(TripItSql.Draft, [trip, user, providerTripId], token)).First;
        return row is { } value && value.Number("generation") == await Generation(trip, user, token) ?
            Http.Json(new { draft = TripItDrafts.Deserialize(value.Text("payload")), committed = false }) : Http.Error(Http.NotFound);
    });

    public async Task<IResult> Discard(string trip, string user, string providerTripId, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        await data.Query(TripItSql.DeleteDraft, [trip, user, providerTripId], token);
        return Http.Json(new { discarded = true, committed = false });
    });

    private async Task<TripItDraft> ReadDraft(string providerTripId, TripItToken access, CancellationToken token)
    {
        var root = await client.GetTrip(providerTripId, access, token);
        var pages = new List<JsonElement>();
        var page = 1;
        while (true)
        {
            var objects = await client.ListObjects(providerTripId, page, access, token);
            pages.Add(objects);
            var maximum = TripItDrafts.MaxPage(objects);
            if (maximum is null || page >= maximum) break;
            if (page >= 100) throw new TripItException(HttpStatusCode.BadGateway, "tripit_invalid_response", "TripIt returned too many object pages.");
            page++;
        }
        var result = TripItDrafts.Map(providerTripId, TripItDrafts.Merge(root, pages), clock.GetUtcNow());
        var warnings = new[] { root }.Concat(pages).SelectMany(ProviderWarnings).Distinct().ToArray();
        return warnings.Length == 0 ? result : result with { Warnings = result.Warnings.Concat(warnings).Distinct().ToArray() };
    }

    private static IEnumerable<string> ProviderWarnings(JsonElement root)
    {
        if (root.TryGetProperty("Warning", out var warnings) && (warnings.ValueKind == JsonValueKind.Object ||
            warnings.ValueKind == JsonValueKind.Array && warnings.GetArrayLength() > 0))
            yield return "provider_warning";
    }

    private async Task<TripItToken> RequireCredential(string trip, string user, CancellationToken token, long? generation = null) =>
        await Credential(trip, user, token, generation) ?? throw new TripItException(HttpStatusCode.Forbidden, "tripit_authorization_required", "The owner must authorize TripIt before reading trips.");

    private async Task<TripItToken?> Credential(string trip, string user, CancellationToken token, long? expectedGeneration = null)
    {
        var id = AccessId(trip, user);
        var row = (await data.Query(TripItSql.State, [id], token)).First;
        return row is { } current && current.Text("kind") == "access" && current.Number("generation") == await Generation(trip, user, token) &&
            (expectedGeneration is null || current.Number("generation") == expectedGeneration) ?
            Unprotect(current, id) : null;
    }

    private async Task<bool> Save(string id, string trip, string user, string kind, TripItToken value, DateTimeOffset expires, DateTimeOffset now,
        long generation, string? binding, string? session, CancellationToken token)
    {
        var key = options.Value.TripIt.TokenProtectionKey!;
        return (await data.Query(TripItSql.SaveState, [id, trip, user, kind, TripItProtection.Encrypt(key, value.Token, id + ":token"),
            TripItProtection.Encrypt(key, value.Secret, id + ":secret"), Http.Stamp(expires), Http.Stamp(now), generation, binding, session,
            trip, user, trip, user, generation], token)).First is not null;
    }

    private TripItToken? Unprotect(JsonElement row, string id)
    {
        var key = options.Value.TripIt.TokenProtectionKey;
        if (!TripItProtection.ValidKey(key)) return null;
        var access = TripItProtection.Decrypt(key!, row.OptionalText("token"), id + ":token");
        var secret = TripItProtection.Decrypt(key!, row.OptionalText("secret"), id + ":secret");
        return access is null || secret is null ? null : new(access, secret);
    }

    private async Task<bool> Owner(string trip, string user, CancellationToken token)
    {
        if (!Guid.TryParseExact(trip, "D", out _)) throw new TripItException(HttpStatusCode.NotFound, "not_found", "The resource was not found.");
        var role = (await data.Query(Sql.Member, [trip, user], token)).First?.Text("role");
        if (role is null) throw new TripItException(HttpStatusCode.NotFound, "not_found", "The resource was not found.");
        return role == "owner";
    }

    private void Enabled()
    {
        if (!options.Value.TripIt.Enabled) throw new TripItException(HttpStatusCode.ServiceUnavailable, "tripit_unconfigured", "TripIt is not configured for owner authorization.");
    }

    private bool Active(string? expires) => expires is not null && DateTimeOffset.TryParse(expires, out var value) && value > clock.GetUtcNow();

    private static string StateId(string state) => TokenService.Hash("tripit:request:" + state);
    private static string AccessId(string trip, string user) => TokenService.Hash("tripit:access:" + trip + "\0" + user);
    private static string GenerationId(string trip, string user) => TokenService.Hash("tripit:generation:" + trip + "\0" + user);
    private static string CookieName(string state) => TripItRegistration.CookiePrefix + state;
    private static CookieOptions CookieOptions(bool set = true) => new() { Path = "/", Secure = true, HttpOnly = true,
        SameSite = SameSiteMode.Lax, MaxAge = set ? TimeSpan.FromMinutes(10) : null, IsEssential = true };
    private async Task<long> Generation(string trip, string user, CancellationToken token) =>
        (await data.Query(TripItSql.Generation, [trip, user], token)).First?.Number("generation") ?? 0;

    private static async Task<IResult> Run(Func<Task<IResult>> operation)
    {
        try { return await operation(); }
        catch (TripItException exception)
        {
            return new ErrorResult(exception);
        }
    }

    private sealed class ErrorResult(TripItException exception) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            if (exception.RetryAfter is { } retry) context.Response.Headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(new { error = new { code = exception.Code, message = exception.Message, retryAfter = exception.RetryAfter } },
                statusCode: (int)exception.Status).ExecuteAsync(context);
        }
    }
}
