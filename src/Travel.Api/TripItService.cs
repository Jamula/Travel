using System.Net;
using System.Text;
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
        services.AddSingleton<TripItCleanupService>();
        services.AddHostedService(provider => provider.GetRequiredService<TripItCleanupService>());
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
    private const int MaxDraftBytes = 2_000_000;
    private const int MaxDraftItems = 2_500;
    private const int MaxObjectPages = 100;
    private const int MaxRevocationAttempts = 5;
    private static readonly string[] SegmentFields = ["Segment", "AirSegment", "RailSegment", "CarSegment", "CruiseSegment", "TransportSegment"];

    internal static async Task CleanupOwnership(IWorkerGateway data, string trip, string user, CancellationToken token, ILogger? logger = null, long? generation = null)
    {
        try
        {
            generation ??= (await data.Query(TripItSql.Generation, [trip, user], token)).First?.Number("generation") ?? 0;
            var stateDrained = await Drain(TripItSql.DeleteOwnerState);
            var draftsDrained = await Drain(TripItSql.DeleteOwnerDrafts);
            if (stateDrained && draftsDrained)
                await data.Query(TripItSql.CleanupOwner, [trip, user, generation], token);

            async Task<bool> Drain(string sql)
            {
                try
                {
                    for (var batch = 0; batch < 3; batch++)
                        if ((await data.Query(sql, [trip, user, generation], token)).Rows.Count < 25) return true;
                    return false;
                }
                catch (Exception exception) when (exception is DataUnavailableException || exception is OperationCanceledException && token.IsCancellationRequested)
                {
                    logger?.LogWarning("TripIt cleanup {Operation} {Outcome}", "tripit.cleanup", "unavailable");
                    return false;
                }
                catch (Exception)
                {
                    logger?.LogError("TripIt cleanup {Operation} {Outcome}", "tripit.cleanup", "failed");
                    return false;
                }
            }
        }
        catch (Exception exception) when (exception is DataUnavailableException || exception is OperationCanceledException && token.IsCancellationRequested)
        {
            logger?.LogWarning("TripIt cleanup {Operation} {Outcome}", "tripit.cleanup", "unavailable");
        }
        catch (Exception)
        {
            logger?.LogError("TripIt cleanup {Operation} {Outcome}", "tripit.cleanup", "failed");
        }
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
        var now = clock.GetUtcNow();
        var key = options.Value.TripIt.TokenProtectionKey!;
        var accessId = AccessId(trip, user);
        var encryptedToken = TripItProtection.Encrypt(key, access.Token, accessId + ":token");
        var encryptedSecret = TripItProtection.Encrypt(key, access.Secret, accessId + ":secret");
        var credentialId = TripItSql.CredentialId(access.Token, access.Secret);
        var completeArgs = new object?[] { id, accessId, trip, user, generation, encryptedToken, encryptedSecret,
            Http.Stamp(now.AddYears(10)), Http.Stamp(now), credentialId, id, trip, user, generation, Http.Stamp(now), trip, user, trip, user, generation,
            id, user, Http.Stamp(now), credentialId };
        bool? committed;
        try { committed = (await data.Query(TripItSql.Complete, completeArgs, token)).First is not null ? true : null; }
        catch (Exception exception) when (exception is DataUnavailableException or OperationCanceledException)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            committed = await Committed(id, accessId, trip, user, generation, credentialId, access, recovery.Token);
            if (committed is null)
            {
                if (options.Value.TripIt.RevocationUrl is not null)
                    await SaveDiscarded(credentialId, accessId, encryptedToken, encryptedSecret, now, recovery.Token);
                if (exception is OperationCanceledException && token.IsCancellationRequested) throw;
                throw new DataUnavailableException();
            }
            if (committed == false)
                return await Discard(credentialId, accessId, encryptedToken, encryptedSecret, access, now, recovery.Token);
        }
        if (committed is null)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            committed = await Committed(id, accessId, trip, user, generation, credentialId, access, recovery.Token);
            if (committed is null)
            {
                if (options.Value.TripIt.RevocationUrl is not null)
                    await SaveDiscarded(credentialId, accessId, encryptedToken, encryptedSecret, now, recovery.Token);
                throw new DataUnavailableException();
            }
            if (committed == false) return await Discard(credentialId, accessId, encryptedToken, encryptedSecret, access, now, recovery.Token);
        }
        context.Response.Cookies.Delete(CookieName(state!), CookieOptions(false));
        return Http.Json(new { authorized = true, tripId = trip });
    });

    private async Task<bool?> Committed(string requestId, string accessId, string trip, string user, long generation, string credentialId,
        TripItToken access, CancellationToken token)
    {
        try
        {
            var state = (await data.Query(TripItSql.State, [requestId], token)).First;
            if (state?.Text("kind") == "callback") return state.Value.OptionalText("credential_id") == credentialId;
            var stored = (await data.Query(TripItSql.State, [accessId], token)).First;
            if (stored?.Text("kind") == "access" && stored.Value.Text("trip_id") == trip && stored.Value.Text("owner_id") == user &&
                stored.Value.Number("generation") == generation && Unprotect(stored.Value, accessId) is { } active &&
                TokenService.Equal(active.Token, access.Token) && TokenService.Equal(active.Secret, access.Secret)) return true;
            return false;
        }
        catch (Exception exception) when (exception is DataUnavailableException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task SaveDiscarded(string id, string accessId, string token, string secret, DateTimeOffset now, CancellationToken cancellation)
    {
        try { await data.Query(TripItSql.SaveRevocation, [id, accessId, token, secret, Http.Stamp(now)], cancellation); }
        catch (Exception exception) when (exception is DataUnavailableException or OperationCanceledException) { }
    }

    private async Task<IResult> Discard(string id, string accessId, string token, string secret, TripItToken access, DateTimeOffset now, CancellationToken cancellation)
    {
        if (options.Value.TripIt.RevocationUrl is not null)
        {
            await SaveDiscarded(id, accessId, token, secret, now, cancellation);
            try { await client.Revoke(access, cancellation); }
            catch (TripItException) { return Http.Error(new ApiError(502, "tripit_provider_revocation_failed", "TripIt could not revoke the discarded authorization.")); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return Http.Error(new ApiError(502, "tripit_provider_revocation_failed", "TripIt could not revoke the discarded authorization.")); }
            await FinishRevocation(data, id, cancellation);
        }
        return Http.Error(Http.Conflict);
    }

    public async Task<IResult> Status(string trip, string user, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        var access = await Credential(trip, user, token);
        return Http.Json(new { configured = options.Value.TripIt.Enabled, authorized = access is not null });
    });

    public async Task<IResult> Revoke(string trip, string user, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        var now = clock.GetUtcNow();
        var accessId = AccessId(trip, user);
        var revoked = (await data.Query(TripItSql.Revoke, [GenerationId(trip, user), accessId, trip, user, Http.Stamp(now), trip, user], token)).First;
        if (revoked is null) return Http.Error(Http.Conflict);
        var access = Unprotect(revoked.Value, accessId);
        var hadCredential = access is not null;
        string? warning = null;
        if (options.Value.TripIt.RevocationUrl is not null && access is not null)
        {
            try { await client.Revoke(access, token); }
            catch (TripItException) { warning = "provider_revocation_failed"; }
            if (warning is null) await FinishRevocation(data, revoked.Value.Text("revocation_id"), token);
        }
        else if (options.Value.TripIt.RevocationUrl is not null &&
            (revoked.Value.OptionalText("token") is not null || revoked.Value.OptionalText("secret") is not null))
        {
            warning = "provider_revocation_failed";
            await FinishRevocation(data, revoked.Value.Text("revocation_id"), token);
        }
        if (options.Value.TripIt.RevocationUrl is null || access is null)
        {
            try
            {
                var pending = await data.Query(TripItSql.PendingOwnerRevocations, [accessId], token);
                hadCredential |= pending.Rows.Count > 0;
                if (pending.Rows.Count > 0)
                {
                    var key = options.Value.TripIt.TokenProtectionKey;
                    foreach (var row in pending.Rows)
                    {
                        if (options.Value.TripIt.RevocationUrl is null) { await FinishRevocation(data, row.Text("id"), token); continue; }
                        if (Unprotect(row, row.Text("credential_id"), key) is not { } credential)
                        {
                            warning = "provider_revocation_failed";
                            await FinishRevocation(data, row.Text("id"), token);
                            continue;
                        }
                        try { await client.Revoke(credential, token); }
                        catch (TripItException) { warning = "provider_revocation_failed"; continue; }
                        await FinishRevocation(data, row.Text("id"), token);
                    }
                }
            }
            catch (DataUnavailableException) { if (options.Value.TripIt.RevocationUrl is not null) warning = "provider_revocation_failed"; }
        }
        else
        {
            try
            {
                var pending = await data.Query(TripItSql.PendingOwnerRevocations, [accessId], token);
                foreach (var row in pending.Rows.Where(row => row.Text("id")?.StartsWith("tripit:credential:", StringComparison.Ordinal) == true &&
                    row.Text("id") != revoked.Value.Text("revocation_id")))
                    await data.Query(TripItSql.SaveRevocation, [row.Text("id"), row.Text("credential_id"), row.Text("token"), row.Text("secret"), "defer"], token);
            }
            catch (DataUnavailableException) { }
        }
        try
        {
            while ((await data.Query(TripItSql.DeleteRequests, [trip, user, revoked.Value.Number("generation"), Http.Stamp(now)], token)).Rows.Count == 25) { }
        }
        catch (DataUnavailableException) { }
        await CleanupOwnership(data, trip, user, token, logger: null, generation: revoked.Value.Number("generation"));
        return Http.Json(new { revoked = true, providerRevocation = !hadCredential ? "not_authorized" :
            options.Value.TripIt.RevocationUrl is null ? "local_only" : warning is null ? "revoked" : "failed", warning });
    });

    internal static Task RetryRevocations(IWorkerGateway data, TripItClient client, IOptions<TravelOptions> options, CancellationToken token) =>
        RetryRevocationsWithBackoff(data, client, options, token, false);

    internal static async Task RetryRevocationsWithBackoff(IWorkerGateway data, TripItClient client, IOptions<TravelOptions> options, CancellationToken token, bool honorBackoff)
    {
        var localOnly = options.Value.TripIt.RevocationUrl is null;
        for (var batch = 0; batch < 10; batch++)
        {
            var all = localOnly || !honorBackoff;
            var pending = await data.Query(all ? TripItSql.PendingOwnerRevocations : TripItSql.PendingRevocations, all ? ["*"] : [], token);
            if (pending.Rows.Count == 0) break;
            var removed = false;
            foreach (var row in pending.Rows)
            {
                if (honorBackoff && !localOnly && DateTimeOffset.TryParse(row.OptionalText("retry_at"), out var retry) && retry > DateTimeOffset.UtcNow) continue;
                if (!localOnly && row.TryGetProperty("attempts", out var attempts) && attempts.TryGetInt64(out var count) && count >= MaxRevocationAttempts)
                { await FinishRevocation(data, row.Text("id"), token); removed = true; continue; }
                if (localOnly || Unprotect(row, row.Text("credential_id"), options.Value.TripIt.TokenProtectionKey) is not { } credential)
                {
                    await FinishRevocation(data, row.Text("id"), token);
                    removed = true;
                    continue;
                }
                try
                {
                    var active = (await data.Query(TripItSql.State, [row.Text("credential_id")], token)).First;
                    if (active?.Text("kind") == "access" && Unprotect(active.Value, row.Text("credential_id"), options.Value.TripIt.TokenProtectionKey) is { } current &&
                        TokenService.Equal(current.Token, credential.Token) && TokenService.Equal(current.Secret, credential.Secret))
                    {
                        await FinishRevocation(data, row.Text("id"), token);
                        removed = true;
                        continue;
                    }
                }
                catch (DataUnavailableException) { continue; }
                try { await client.Revoke(credential, token); }
                catch (TripItException exception)
                {
                    if (exception.Code is "tripit_authorization_denied" or "tripit_access_denied" or "tripit_not_found" or
                        "tripit_invalid_response" or "tripit_provider_error")
                    { await FinishRevocation(data, row.Text("id"), token); removed = true; continue; }
                    try { await data.Query(TripItSql.SaveRevocation, [row.Text("id"), row.Text("credential_id"), row.Text("token"), row.Text("secret"), "retry"], token); }
                    catch (DataUnavailableException) { }
                    continue;
                }
                await FinishRevocation(data, row.Text("id"), token);
                removed = true;
            }
            if (!removed || !localOnly) break;
        }
    }

    private static async Task FinishRevocation(IWorkerGateway data, string? id, CancellationToken token)
    {
        if (id is null) return;
        try { await data.Query(TripItSql.FinishRevocation, [id], token); }
        catch (DataUnavailableException) { }
    }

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
        var root = await client.GetObject(type, objectId, access, token);
        if (!root.TryGetProperty("Warning", out _)) return Http.Json(root);
        var fields = root.EnumerateObject().Where(pair => pair.Name is not ("Warning" or "warnings"))
            .ToDictionary(pair => pair.Name, pair => (object?)pair.Value, StringComparer.Ordinal);
        var warnings = ProviderWarnings(root).ToArray();
        if (warnings.Length > 0) fields["warnings"] = warnings;
        return Http.Json(fields);
    });

    public async Task<IResult> Preview(string trip, string user, string providerTripId, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        var generation = await Generation(trip, user, token);
        var access = await RequireCredential(trip, user, token, generation);
        return Http.Json(await ReadDraft(trip, user, generation, providerTripId, access, token));
    });

    public async Task<IResult> Select(string trip, string user, string? providerTripId, CancellationToken token) => await Run(async () =>
    {
        if (!await Owner(trip, user, token)) return Http.Error(Http.Forbidden);
        if (string.IsNullOrWhiteSpace(providerTripId)) return Http.Error(Http.Invalid);
        var generation = await Generation(trip, user, token);
        var accessId = AccessId(trip, user);
        var row = await AccessRow(trip, user, token, generation) ?? throw AuthorizationRequired();
        var access = Unprotect(row, accessId) ?? throw AuthorizationRequired();
        var draft = await ReadDraft(trip, user, generation, providerTripId, access, token);
        var now = Http.Stamp(clock.GetUtcNow());
        var id = TokenService.Hash(trip + "\0" + user + "\0" + providerTripId);
        var payload = TripItDrafts.Serialize(draft);
        ValidateDraftSize(payload, trip, user, providerTripId, id, now, generation);
        // Each credential write produces new ciphertext, so the save rejects a replacement that leaves the generation unchanged.
        var saved = (await data.Query(TripItSql.SaveDraft, [id, trip, user, providerTripId, payload, now, now, generation,
            trip, user, trip, user, generation, accessId, row.Text("token")], token)).First;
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
        var generation = await Generation(trip, user, token);
        var deleted = (await data.Query(TripItSql.DeleteDraft, [trip, user, providerTripId, generation, trip, user, trip, user, generation], token)).First;
        if (deleted is null && (await data.Query(TripItSql.Draft, [trip, user, providerTripId], token)).First is not null)
            return Http.Error(Http.Conflict);
        return Http.Json(new { discarded = true, committed = false });
    });

    private async Task<TripItDraft> ReadDraft(string trip, string user, long generation, string providerTripId, TripItToken access, CancellationToken token)
    {
        await ValidateDraftAccess(trip, user, generation, access, token);
        var root = await client.GetTrip(providerTripId, access, token);
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        var indexes = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        var bytes = 0;
        var items = 0;
        fields["Trip"] = TripItDrafts.SelectedTrip(root, providerTripId).Clone();
        ReadPage(root);
        var page = 1;
        int? maxPage = null;
        while (true)
        {
            await ValidateDraftAccess(trip, user, generation, access, token);
            var objects = await client.ListObjects(providerTripId, page, access, token);
            var maximum = TripItDrafts.MaxPage(objects);
            if (maximum > MaxObjectPages) throw new TripItException(HttpStatusCode.BadGateway, "tripit_invalid_response", "TripIt returned too many object pages.");
            if (maximum is { } current)
            {
                if (maxPage is { } previous && previous != current)
                    throw new TripItException(HttpStatusCode.BadGateway, "tripit_invalid_response", "TripIt returned an invalid response.");
                maxPage = current;
            }
            ReadPage(objects);
            if (maxPage is null || page >= maxPage) break;
            page++;
        }
        await ValidateDraftAccess(trip, user, generation, access, token);
        var result = TripItDrafts.Map(providerTripId, JsonSerializer.SerializeToElement(fields), clock.GetUtcNow());
        return warnings.Count == 0 ? result : result with { Warnings = result.Warnings.Concat(warnings).Distinct().ToArray() };

        void ReadPage(JsonElement value)
        {
            var size = Encoding.UTF8.GetByteCount(value.GetRawText());
            if (size > MaxDraftBytes - bytes) throw DraftTooLarge("The TripIt draft is too large to process safely.");
            bytes += size;
            warnings.UnionWith(ProviderWarnings(value));
            foreach (var pair in value.EnumerateObject())
            {
                if (!pair.Name.EndsWith("Object", StringComparison.Ordinal)) continue;
                if (pair.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) continue;
                if (!fields.TryGetValue(pair.Name, out var field))
                {
                    field = new List<JsonElement>();
                    fields[pair.Name] = field;
                }
                var entries = (List<JsonElement>)field!;
                if (!indexes.TryGetValue(pair.Name, out var ids)) indexes[pair.Name] = ids = new(StringComparer.Ordinal);
                foreach (var item in Objects(pair.Value))
                {
                    if (TripItDrafts.ObjectTripWarning(pair.Name, item, providerTripId) is { } mismatch)
                    { warnings.Add(mismatch); continue; }
                    var count = ItemCount(item, MaxDraftItems - items);
                    if (count > MaxDraftItems - items) throw DraftTooLarge("The TripIt draft has too many items to process safely.");
                    items += count;
                    var id = ProviderId(item);
                    if (id is not null && ids.TryGetValue(id, out var index))
                    {
                        var previous = new Dictionary<string, object?> { ["Trip"] = new { id = providerTripId }, [pair.Name] = entries[index] };
                        var next = new Dictionary<string, object?> { [pair.Name] = item };
                        var merged = TripItDrafts.Merge(JsonSerializer.SerializeToElement(previous), [JsonSerializer.SerializeToElement(next)]);
                        entries[index] = merged.GetProperty(pair.Name)[0].Clone();
                    }
                    else
                    {
                        if (id is not null) ids[id] = entries.Count;
                        entries.Add(item.Clone());
                    }
                }
            }
        }
    }

    private async Task ValidateDraftAccess(string trip, string user, long generation, TripItToken access, CancellationToken token)
    {
        if (!await Owner(trip, user, token))
            throw new TripItException(HttpStatusCode.Forbidden, Http.Forbidden.Code, Http.Forbidden.Message);
        if (await Generation(trip, user, token) != generation)
            throw new TripItException(HttpStatusCode.Conflict, Http.Conflict.Code, Http.Conflict.Message);
        var current = await Credential(trip, user, token, generation);
        if (current is null || !TokenService.Equal(current.Token, access.Token) || !TokenService.Equal(current.Secret, access.Secret))
            throw new TripItException(HttpStatusCode.Conflict, Http.Conflict.Code, Http.Conflict.Message);
    }

    private static IEnumerable<JsonElement> Objects(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object) yield return value;
        if (value.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object) yield return item;
    }

    private static int ItemCount(JsonElement value, int remaining)
    {
        var count = 0;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in SegmentFields)
            if (value.TryGetProperty(field, out var segments))
            {
                if (segments.ValueKind == JsonValueKind.Object && Add(segments)) count++;
                if (segments.ValueKind == JsonValueKind.Array)
                    foreach (var item in segments.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.Object && Add(item) && ++count > remaining) return count;
            }
        return count > 0 ? count : 1;

        bool Add(JsonElement segment) => ProviderId(segment) is not { } id || ids.Add(id);
    }

    private static string? ProviderId(JsonElement value)
    {
        if (!value.TryGetProperty("id", out var field)) return null;
        var id = field.ValueKind == JsonValueKind.String ? field.GetString() : field.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ?
            field.GetRawText() : null;
        return string.IsNullOrWhiteSpace(id) || id.Length > 4096 ? null : id;
    }

    private static void ValidateDraftSize(string payload, string trip, string user, string providerTripId, string id, string now, long generation)
    {
        if (Encoding.UTF8.GetByteCount(payload) > MaxDraftBytes) throw DraftTooLarge("The TripIt draft is too large to save.");
        var row = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["id"] = id, ["trip_id"] = trip, ["owner_id"] = user, ["provider_trip_id"] = providerTripId, ["created_at"] = now,
            ["payload"] = payload, ["updated_at"] = now, ["generation"] = generation
        });
        var envelope = new Dictionary<string, string>
        {
            ["id"] = CosmosRow.Id("tripit-draft", trip, user, providerTripId),
            ["partitionKey"] = CosmosStore.Partition, ["type"] = "tripit-draft", ["data"] = row.GetRawText(), ["tripId"] = trip
        };
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope)) > MaxDraftBytes)
            throw DraftTooLarge("The TripIt draft is too large to save.");
    }

    private static TripItException DraftTooLarge(string message) => new(HttpStatusCode.BadGateway, "tripit_draft_too_large", message);

    private static IEnumerable<string> ProviderWarnings(JsonElement root)
    {
        if (root.TryGetProperty("Warning", out var warnings) && (warnings.ValueKind == JsonValueKind.Object ||
            warnings.ValueKind == JsonValueKind.Array && warnings.GetArrayLength() > 0 ||
            warnings.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(warnings.GetString())))
            yield return "provider_warning";
    }

    private async Task<TripItToken> RequireCredential(string trip, string user, CancellationToken token, long? generation = null) =>
        await Credential(trip, user, token, generation) ?? throw AuthorizationRequired();

    private static TripItException AuthorizationRequired() =>
        new(HttpStatusCode.Forbidden, "tripit_authorization_required", "The owner must authorize TripIt before reading trips.");

    private async Task<TripItToken?> Credential(string trip, string user, CancellationToken token, long? expectedGeneration = null) =>
        await AccessRow(trip, user, token, expectedGeneration) is { } row ? Unprotect(row, AccessId(trip, user)) : null;

    private async Task<JsonElement?> AccessRow(string trip, string user, CancellationToken token, long? expectedGeneration)
    {
        var row = (await data.Query(TripItSql.State, [AccessId(trip, user)], token)).First;
        return row is { } current && current.Text("kind") == "access" && current.Number("generation") == await Generation(trip, user, token) &&
            (expectedGeneration is null || current.Number("generation") == expectedGeneration) ? current : null;
    }

    private async Task<bool> Save(string id, string trip, string user, string kind, TripItToken value, DateTimeOffset expires, DateTimeOffset now,
        long generation, string? binding, string? session, CancellationToken token)
    {
        var key = options.Value.TripIt.TokenProtectionKey!;
        return (await data.Query(TripItSql.SaveState, [id, trip, user, kind, TripItProtection.Encrypt(key, value.Token, id + ":token"),
            TripItProtection.Encrypt(key, value.Secret, id + ":secret"), Http.Stamp(expires), Http.Stamp(now), generation, binding, session,
            trip, user, trip, user, generation], token)).First is not null;
    }

    private TripItToken? Unprotect(JsonElement row, string? id) => Unprotect(row, id, options.Value.TripIt.TokenProtectionKey);

    private static TripItToken? Unprotect(JsonElement row, string? id, string? key)
    {
        if (id is null || !TripItProtection.ValidKey(key)) return null;
        var access = TripItProtection.Decrypt(key!, row.OptionalText("token"), id + ":token");
        var secret = TripItProtection.Decrypt(key!, row.OptionalText("secret"), id + ":secret");
        return access is null || secret is null ? null : new(access, secret);
    }

    private async Task<bool> Owner(string trip, string user, CancellationToken token)
    {
        if (!Guid.TryParseExact(trip, "D", out _)) throw new TripItException(HttpStatusCode.NotFound, "not_found", "The resource was not found.");
        var role = (await data.Query(TripItSql.OwnerRole, [trip, user], token)).First?.Text("role");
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
