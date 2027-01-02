using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Travel.Api.Data;

namespace Travel.Api;

public static class Api
{
    public static void AddTravelApi(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment, bool azureFunctions = false)
    {
        var section = configuration.GetSection(TravelOptions.SectionName);
        services.AddSingleton<IValidateOptions<TravelOptions>, TravelOptionsValidator>();
        services.AddOptions<TravelOptions>().Bind(section).ValidateDataAnnotations().ValidateOnStart();
        if (!azureFunctions)
            services.AddOptions<TravelOptions>().Validate(options => options.ReminderSchedulingHost is null or TravelOptions.StandaloneSchedulingHost,
                "Travel:ReminderSchedulingHost must be standalone when set in the standalone API.");
        var options = section.Get<TravelOptions>() ?? new TravelOptions();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AccessService>();
        services.AddTravelDataGateway(configuration, environment, options);
        services.AddHttpClient("feedback", client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddScoped<FeedbackService>();
        services.AddScoped<ITripTemplateItinerary, TripTemplateItinerary>();
        services.AddIntegrations();
        services.AddTripIt();
        services.AddReliability();
        services.AddPdfImport();
        services.AddTravelOidc(options.Oidc, environment);
        services.AddHostedService<ReminderScheduler>();
        if (environment.IsDevelopment())
            services.AddCors(cors => cors.AddPolicy("local-pwa", policy => policy.WithOrigins(options.AllowedOrigins)
                .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
        services.AddProblemDetails();
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = 429;
            limiter.OnRejected = async (context, token) =>
            {
                var path = context.HttpContext.Request.Path.Value ?? "";
                if (path is "/healthz" or "/api/healthz") context.HttpContext.Response.Headers.CacheControl = "no-store";
                await Http.Error(Http.TooMany).ExecuteAsync(context.HttpContext);
            };
            limiter.AddPolicy("public-auth", context => RateLimitPartition.GetFixedWindowLimiter("public-auth", _ =>
                new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            limiter.AddPolicy("public-feedback", context => RateLimitPartition.GetFixedWindowLimiter("public-feedback", _ =>
                new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            if (azureFunctions)
                limiter.AddPolicy("readiness", _ => RateLimitPartition.GetFixedWindowLimiter("readiness", _ =>
                    new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
        services.AddLogging(logging => Observability.Configure(services, logging, options));
    }

    public static void UseTravelApi(this WebApplication app, bool includeImportReview = true, bool azureFunctions = false)
    {
        if (app.Environment.IsProduction()) app.UseHsts();
        app.UseRouting();
        if (app.Environment.IsDevelopment()) app.UseCors("local-pwa");
        app.Use(async (context, next) => await Http.Middleware(context, () => next(context),
            context.RequestServices.GetRequiredService<IWorkerGateway>(), context.RequestServices.GetRequiredService<TimeProvider>(),
            context.RequestServices.GetRequiredService<IOptions<TravelOptions>>(), context.RequestServices.GetRequiredService<ILoggerFactory>()));
        app.UseRateLimiter();
        app.UseAuthentication();
        var readiness = app.MapGet("/healthz", Readiness);
        if (azureFunctions)
        {
            readiness.RequireRateLimiting("readiness");
            app.MapGet("/api/healthz", Readiness).RequireRateLimiting("readiness");
        }
        var api = app.MapGroup("/api/v1");
        api.MapGet("/feedback", (FeedbackService service) => service.Availability()).WithMetadata(new OperationName("feedback.availability"));
        api.MapPost("/feedback", (HttpContext context, FeedbackService service, CancellationToken token) =>
            service.Submit(context, token)).WithMetadata(new OperationName("feedback.submit")).RequireRateLimiting("public-feedback");
        api.MapTripImport();
        if (includeImportReview) api.MapTripImportReview();
        api.MapPdfImport();
        api.MapTripItCalendarPreview();
        api.MapManualReservations();
        api.MapMultiTrip();
        api.MapCollaboration();
        api.MapOidc();
        api.MapIntegrations();
        api.MapTripIt();
        api.MapReliability();
        api.MapFallback(() => Http.Error(Http.NotFound)).WithMetadata(new OperationName("unmatched"));
        api.MapPost("/auth/bootstrap", (BootstrapRequest body, HttpContext context, AccessService service, CancellationToken token) =>
            service.Bootstrap(body, context, token)).WithMetadata(new OperationName("auth.bootstrap")).RequireRateLimiting("public-auth");
        api.MapPost("/auth/invites", (InviteRequest body, HttpContext context, AccessService service, CancellationToken token) =>
            service.Invite(body, context, token)).WithMetadata(new OperationName("auth.invite"));
        api.MapDelete("/trips/{tripId}/invites/{inviteId}", (string tripId, string inviteId, HttpContext context, AccessService service, CancellationToken token) =>
            service.CancelInvite(tripId, inviteId, context, token)).WithMetadata(new OperationName("auth.invite.cancel"));
        api.MapPost("/auth/accept-invite", (RedeemRequest body, HttpContext context, AccessService service, CancellationToken token) =>
            service.Redeem(body, context, token)).WithMetadata(new OperationName("auth.redeem")).RequireRateLimiting("public-auth");
        api.MapPost("/auth/invites/redeem", (RedeemRequest body, HttpContext context, AccessService service, CancellationToken token) =>
            service.Redeem(body, context, token)).WithMetadata(new OperationName("auth.redeem")).RequireRateLimiting("public-auth");
        api.MapPost("/auth/recovery", (RecoveryRequest body, HttpContext context, AccessService service, CancellationToken token) =>
            service.Recover(body, context, token)).WithMetadata(new OperationName("auth.recovery")).RequireRateLimiting("public-auth");
        api.MapPost("/auth/recovery/rotate", (HttpContext context, AccessService service, CancellationToken token) =>
            service.RotateRecovery(context, token)).WithMetadata(new OperationName("auth.recovery.rotate"));
        api.MapGet("/auth/session", (HttpContext context) => AccessService.Session(context)).WithMetadata(new OperationName("auth.session"));
        api.MapGet("/auth/session/trips", (HttpContext context, AccessService service, CancellationToken token) =>
            service.Memberships(context, token)).WithMetadata(new OperationName("auth.session.trips"));
        api.MapPost("/auth/logout", (HttpContext context, AccessService service, CancellationToken token) =>
            service.Logout(context, token)).WithMetadata(new OperationName("auth.logout"));
        api.MapPost("/trips/{tripId}/sessions/{sessionId}/revoke", (string tripId, string sessionId, HttpContext context, AccessService service, CancellationToken token) =>
            service.Revoke(tripId, sessionId, context, token)).WithMetadata(new OperationName("auth.revoke"));
        api.MapGet("/health", (AccessService service, CancellationToken token) => service.Health(token)).WithMetadata(new OperationName("health"));
        api.MapPatch("/trips/{tripId}/content", (string tripId, EditRequest body, HttpContext context, AccessService service, CancellationToken token) =>
            service.Edit(tripId, body, context, token)).WithMetadata(new OperationName("trip.edit"));
        api.MapGet("/trips/{tripId}/members", (string tripId, HttpContext context, AccessService service, CancellationToken token) =>
            service.Members(tripId, context, token)).WithMetadata(new OperationName("member.list"));
        api.MapGet("/trips/{tripId}/documents/{key}", (string tripId, string key, HttpContext context, AccessService service, CancellationToken token) =>
            service.Document(tripId, key, context, token)).WithMetadata(new OperationName("document.read"));
        api.MapPut("/trips/{tripId}/documents/{key}", (string tripId, string key, HttpContext context, AccessService service, CancellationToken token) =>
            service.SaveDocument(tripId, key, context, token)).WithMetadata(new OperationName("document.write"));
    }

    private static async Task<IResult> Readiness(HttpContext context, IWorkerGateway gateway, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        return await gateway.Health(token) ? Http.Json(new { status = "ok" }) : Http.Error(Http.Unavailable);
    }
}

public sealed record BootstrapRequest(string DisplayName, string? TripTitle, string? TripSlug);
public sealed record InviteRequest(string TripId, string Role, string? TargetUserId);
public sealed record RedeemRequest(string Token, string? DisplayName, bool? Consent = null);
public sealed record RecoveryRequest(string Token);
public sealed record EditRequest(string Title, long Revision);
public sealed record MemberRequest(string Role);

public sealed class AccessService(IWorkerGateway data, IOptions<TravelOptions> options, TimeProvider clock)
{
    private static readonly Regex Slug = new("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant);
    private static readonly Regex Key = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly string[] Roles = ["owner", "editor", "viewer"];
    private static readonly ApiError ConsentRequired = new(400, "consent_required", "Explicit consent is required to accept the invitation.");
    private static readonly ApiError InviteUnavailable = new(403, "invite_unavailable", "This invitation is unavailable, expired, already accepted or revoked.");
    private static readonly ApiError InviteWrongAccount = new(403, "invite_wrong_account", "This invitation belongs to another Travel account.");
    private string Now => Http.Stamp(clock.GetUtcNow());

    public async Task<IResult> Bootstrap(BootstrapRequest body, HttpContext context, CancellationToken token)
    {
        if (!TokenService.Equal(options.Value.BootstrapSecret, context.Request.Headers[Http.BootstrapHeader].ToString()) ||
            !Name(body.DisplayName) || body.TripTitle is not null && !Title(body.TripTitle) ||
            body.TripSlug is not null && !SlugValue(body.TripSlug))
            return Http.Error(Http.Forbidden);
        var id = TokenService.NewId();
        var tripId = TokenService.NewId();
        var sessionId = TokenService.NewId();
        var sessionToken = TokenService.NewToken();
        var csrf = TokenService.NewToken();
        var recovery = TokenService.NewToken();
        var now = clock.GetUtcNow();
        var result = await data.Query(Sql.Bootstrap, [id, id, tripId, TokenService.Hash(recovery), TokenService.Hash(sessionToken),
            sessionId, TokenService.Hash(csrf), body.DisplayName.Trim(), Http.Stamp(now.AddDays(options.Value.RecoveryDays)),
            Http.Stamp(now.AddDays(options.Value.SessionDays)), body.TripTitle?.Trim() ?? "Starter trip", body.TripSlug ?? "starter",
            TokenService.Hash(recovery), Http.Stamp(now)], token);
        if (result.First is null) return Http.Error(Http.Conflict);
        return Session(context, id, sessionId, csrf, sessionToken, now.AddDays(options.Value.SessionDays), tripId, recovery,
            now.AddDays(options.Value.RecoveryDays), 201);
    }

    public async Task<IResult> Invite(InviteRequest body, HttpContext context, CancellationToken token, int status = 201, bool requireNonmember = false)
    {
        if (!Id(body.TripId) || !Role(body.Role) || body.TargetUserId is not null && !Id(body.TargetUserId)) return Http.Error(Http.Invalid);
        var access = await TripAccess(body.TripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("invite");
        var id = TokenService.NewId();
        var invite = TokenService.NewToken();
        var expires = clock.GetUtcNow().AddMinutes(options.Value.InviteMinutes);
        var principal = Http.Principal(context);
        var args = new List<object?> { id, body.TripId, principal.UserId, body.TargetUserId, body.Role,
            TokenService.Hash(invite), Http.Stamp(expires), Now, body.TripId, principal.UserId, body.TargetUserId, body.TargetUserId,
            body.TargetUserId, body.Role, body.TripId, body.TargetUserId, body.TripId, body.TargetUserId, body.TripId, body.TargetUserId, Now };
        if (requireNonmember) { args.Add(body.TripId); args.Add(body.TargetUserId); }
        var result = await data.Query(requireNonmember ? Sql.InviteNonmember : Sql.Invite, args.ToArray(), token);
        if (result.First is null) return Http.Error(Http.Conflict);
        return Http.Json(new { id, token = invite, tripId = body.TripId, role = body.Role, expiresAt = expires }, status);
    }

    public async Task<IResult> CancelInvite(string tripId, string inviteId, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId) || !Id(inviteId)) return Http.Error(Http.NotFound);
        var access = await TripAccess(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("invite.cancel");
        var principal = Http.Principal(context);
        var result = await data.Query(Sql.CancelInvite, [inviteId, tripId, principal.UserId, Now, inviteId, tripId, tripId, principal.UserId], token);
        return result.First is null ? Http.Error(Http.NotFound) : Http.Json(new { id = inviteId, revoked = true });
    }

    public async Task<IResult> Redeem(RedeemRequest body, HttpContext context, CancellationToken token)
    {
        if (!TokenService.IsToken(body.Token) || body.DisplayName is not null && !Name(body.DisplayName)) return Http.Error(Http.Invalid);
        var hash = TokenService.Hash(body.Token);
        var now = clock.GetUtcNow();
        var invite = (await data.Query(Sql.InviteTarget, [hash, Http.Stamp(now)], token)).First;
        if (invite is null) return Http.Error(InviteUnavailable);
        var target = invite.Value.OptionalText("target_user_id");
        var principal = context.Items[typeof(Principal)] as Principal;
        if (target is not null && principal is null) return Http.Error(Http.Unauthorized);
        if (target is not null && principal!.UserId != target) return Denied("invite.redeem", InviteWrongAccount);
        if (body.Consent is false) return Http.Error(ConsentRequired);
        if (target is null && !Name(body.DisplayName)) return Http.Error(Http.Invalid);
        if (target is not null)
        {
            var existing = await data.Query(Sql.RedeemTargeted, [TokenService.NewId(), principal!.SessionId, Http.Stamp(now), hash,
                Http.Stamp(now), target, principal.SessionId, Http.Stamp(now)], token);
            if (existing.First is not { } current) return Http.Error(InviteUnavailable);
            context.RequestServices.GetRequiredService<PdfDraftStore>().DeleteTrip(current.Text("trip_id"));
            if (invite.Value.Text("role") != "owner")
                await TripItService.CleanupOwnership(data, current.Text("trip_id"), target, token, context.RequestServices?.GetService<ILogger<TripItCleanupService>>());
            var expiry = DateTimeOffset.Parse(current.Text("expires_at"), CultureInfo.InvariantCulture);
            var currentCsrf = Http.Cookie(context, Http.CsrfCookie) ?? context.Request.Headers[Http.CsrfHeader].ToString();
            Http.SessionCookies(context, Http.Cookie(context, Http.SessionCookie)!, currentCsrf, expiry);
            return Http.Json(new { userId = current.Text("user_id"), sessionId = current.Text("session_id"), csrfToken = currentCsrf,
                expiresAt = expiry, tripId = current.Text("trip_id"), recoveryToken = (string?)null, recoveryExpiresAt = (DateTimeOffset?)null });
        }
        var id = TokenService.NewId();
        var sessionId = TokenService.NewId();
        var sessionToken = TokenService.NewToken();
        var csrf = TokenService.NewToken();
        var expires = now.AddDays(options.Value.SessionDays);
        var result = await data.Query(Sql.Redeem, [TokenService.NewId(), id, TokenService.Hash(sessionToken), sessionId,
            TokenService.Hash(csrf), body.DisplayName?.Trim() ?? "Trip member", Http.Stamp(now), Http.Stamp(expires), hash, Http.Stamp(now), principal?.UserId], token);
        if (result.First is not { } row) return Http.Error(InviteUnavailable);
        return Session(context, row.Text("user_id"), sessionId, csrf, sessionToken, expires, row.Text("trip_id"));
    }

    public async Task<IResult> Recover(RecoveryRequest body, HttpContext context, CancellationToken token)
    {
        if (!TokenService.IsToken(body.Token)) return Http.Error(Http.Forbidden);
        var sessionId = TokenService.NewId();
        var sessionToken = TokenService.NewToken();
        var csrf = TokenService.NewToken();
        var recovery = TokenService.NewToken();
        var now = clock.GetUtcNow();
        var expires = now.AddDays(options.Value.SessionDays);
        var recoveryExpires = now.AddDays(options.Value.RecoveryDays);
        var result = await data.Query(Sql.Recovery, [TokenService.NewId(), TokenService.Hash(sessionToken), sessionId,
            TokenService.Hash(csrf), TokenService.Hash(recovery), Http.Stamp(now), Http.Stamp(expires), Http.Stamp(recoveryExpires),
            TokenService.Hash(body.Token), Http.Stamp(now)], token);
        if (result.First is not { } row) return Http.Error(Http.Forbidden);
        context.RequestServices.GetRequiredService<PdfDraftStore>().InvalidatePending(row.Text("user_id"));
        return Session(context, row.Text("user_id"), sessionId, csrf, sessionToken, expires, null, recovery, recoveryExpires);
    }

    public async Task<IResult> RotateRecovery(HttpContext context, CancellationToken token)
    {
        var principal = Http.Principal(context);
        if (!principal.IsOwner) return Denied("recovery");
        var recovery = TokenService.NewToken();
        var now = clock.GetUtcNow();
        var expires = now.AddDays(options.Value.RecoveryDays);
        var result = await data.Query(Sql.RotateRecovery, [TokenService.NewId(), principal.UserId, TokenService.Hash(recovery),
            Http.Stamp(now), Http.Stamp(expires), principal.UserId], token);
        if (result.First is null) return Http.Error(Http.Forbidden);
        return Http.Json(new { token = recovery, expiresAt = expires });
    }

    public static IResult Session(HttpContext context)
    {
        var principal = Http.Principal(context);
        return Http.Json(new { userId = principal.UserId, sessionId = principal.SessionId, isOwner = principal.IsOwner,
            csrfToken = context.Request.Cookies[Http.CsrfCookie] });
    }

    public async Task<IResult> Memberships(HttpContext context, CancellationToken token)
    {
        var result = await data.Query(Sql.Memberships, [Http.Principal(context).UserId], token);
        return Http.Json(new { trips = result.Rows.Select(row => new { id = row.Text("id"), role = row.Text("role") }).ToArray() });
    }

    public async Task<IResult> Logout(HttpContext context, CancellationToken token)
    {
        var principal = Http.Principal(context);
        var drafts = context.RequestServices.GetRequiredService<PdfDraftStore>();
        var scope = drafts.StartLogout();
        drafts.InvalidateSession(principal.SessionId);
        QueryResult result;
        try { result = await data.Query(Sql.RevokeSession, [Now, principal.UserId, principal.SessionId, principal.UserId], token); }
        catch (Exception exception) when (exception is DataUnavailableException or OperationCanceledException)
        {
            drafts.MarkLogout(scope, principal.UserId);
            drafts.ExtendLogout(scope, principal.UserId);
            drafts.NoteLogoutUnresolved(scope, []);
            drafts.QueueLogoutVerification(principal.UserId, principal.SessionId, scope);
            if (exception is OperationCanceledException || token.IsCancellationRequested) throw new OperationCanceledException(token);
            throw;
        }
        if (result.First is null) return Http.Error(Http.Unauthorized);
        drafts.MarkLogout(scope, principal.UserId);
        drafts.ExtendLogout(scope, principal.UserId);
        var trips = drafts.LogoutTrips(scope).Take(PdfDraftStore.LogoutCheckLimit).ToArray();
        if (trips.Length == 0) { drafts.CompleteLogout(scope, principal.UserId); Http.ClearCookies(context); return Http.Json(new { revoked = true }); }
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(token);
        cleanup.CancelAfter(TimeSpan.FromSeconds(2));
        var resolved = new HashSet<string>(StringComparer.Ordinal);
        void MarkUnread()
        {
            drafts.NoteLogoutUnresolved(scope, resolved);
        }
        try
        {
            foreach (var tripId in trips)
            {
                try
                {
                    var role = (await data.Query(Sql.PdfMember, [tripId, principal.UserId], cleanup.Token)).First?.Text("role");
                    drafts.SetLogoutOwnership(scope, tripId, role);
                    resolved.Add(tripId);
                    if (role == "owner") drafts.PurgeLogout(tripId, scope.Cutoff);
                }
                catch (DataUnavailableException) when (token.IsCancellationRequested)
                {
                    MarkUnread();
                    throw new OperationCanceledException(token);
                }
                catch (DataUnavailableException)
                {
                    drafts.NoteLogoutReadFailed(scope, tripId);
                    PdfImport.CountCleanup(cleanup.IsCancellationRequested && !token.IsCancellationRequested ? "timeout" : "failed");
                    if (cleanup.IsCancellationRequested && !token.IsCancellationRequested) break;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    MarkUnread();
                    throw;
                }
                catch (OperationCanceledException) when (cleanup.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    drafts.NoteLogoutReadFailed(scope, tripId);
                    PdfImport.CountCleanup("timeout");
                    break;
                }
            }
        }
        finally
        {
            if (token.IsCancellationRequested || cleanup.IsCancellationRequested) MarkUnread();
            drafts.CompleteLogout(scope, principal.UserId);
        }
        Http.ClearCookies(context);
        return Http.Json(new { revoked = true });
    }

    public async Task<IResult> Revoke(string tripId, string sessionId, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId) || !Id(sessionId)) return Http.Error(Http.Invalid);
        var access = await TripAccess(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("revoke");
        var principal = Http.Principal(context);
        var result = await data.Query(Sql.RevokeMemberSession, [Now, principal.UserId, sessionId, tripId, principal.UserId, tripId], token);
        if (result.First is null) return Http.Error(Http.NotFound);
        context.RequestServices.GetRequiredService<PdfDraftStore>().DeleteTrip(tripId);
        context.RequestServices.GetRequiredService<PdfDraftStore>().InvalidateSession(sessionId);
        return Http.Json(new { revoked = true });
    }

    public async Task<IResult> Health(CancellationToken token)
    {
        if (!await data.Health(token)) return Http.Error(Http.Unavailable);
        var result = await data.Query(Sql.Health, [], token);
        return result.First is null ? Http.Error(Http.Unavailable) : Http.Json(new { status = "ok" });
    }

    public async Task<IResult> Trips(HttpContext context, CancellationToken token)
    {
        var result = await data.Query(Sql.Trips, [Http.Principal(context).UserId], token);
        return Http.Json(new { trips = result.Rows.Select(TripView).ToArray() });
    }

    public async Task<IResult> Trip(string tripId, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        var result = await data.Query(Sql.Trip, [Http.Principal(context).UserId, tripId], token);
        return result.First is { } row ? Http.Json(TripView(row)) : Http.Error(Http.NotFound);
    }

    public async Task<IResult> Edit(string tripId, EditRequest body, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        if (!Title(body.Title) || body.Revision < 1) return Http.Error(Http.Invalid);
        var access = await TripAccess(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access == "viewer") return Denied("edit");
        var principal = Http.Principal(context);
        var result = await data.Query(Sql.EditTrip, [body.Title.Trim(), Now, principal.UserId, tripId, body.Revision, tripId, principal.UserId], token);
        if (result.First is not { } row) return Http.Error(Http.Conflict);
        return Http.Json(new { id = row.Text("id"), slug = row.Text("slug"), title = row.Text("title"), revision = row.Number("revision"), role = access,
            archivedAt = row.OptionalText("archived_at") });
    }

    public async Task<IResult> Members(string tripId, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        var access = await TripAccess(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("membership");
        var result = await data.Query(Sql.Members, [tripId], token);
        return Http.Json(new { members = result.Rows.Select(row => new { userId = row.Text("user_id"), displayName = row.Text("display_name"), role = row.Text("role") }).ToArray() });
    }

    public async Task<IResult> ChangeMember(string tripId, string userId, MemberRequest body, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        if (!Id(userId) || !Role(body.Role)) return Http.Error(Http.Invalid);
        var access = await TripAccess(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("membership");
        var principal = Http.Principal(context);
        var result = await data.Query(Sql.ChangeMember, [TokenService.NewId(), principal.UserId, tripId, userId, body.Role, Now,
            tripId, principal.UserId, tripId, userId, body.Role, tripId, userId, tripId], token);
        if (result.First is { } member && member.RoleChanged(body.Role))
        {
            context.RequestServices.GetRequiredService<PdfDraftStore>().DeleteTrip(tripId);
            if (body.Role != "owner")
                await TripItService.CleanupOwnership(data, tripId, userId, token, context.RequestServices?.GetService<ILogger<TripItCleanupService>>());
        }
        return result.First is null ? Http.Error(Http.Conflict) : Http.Json(new { userId, role = body.Role });
    }

    public async Task<IResult> RemoveMember(string tripId, string userId, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId)) return Http.Error(Http.NotFound);
        if (!Id(userId)) return Http.Error(Http.Invalid);
        var access = await TripAccess(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access != "owner") return Denied("membership");
        var principal = Http.Principal(context);
        var result = await data.Query(Sql.RemoveMember, [TokenService.NewId(), principal.UserId, tripId, userId, Now,
            tripId, principal.UserId, tripId, userId, tripId, userId, tripId], token);
        if (result.First is not null)
        {
            context.RequestServices.GetRequiredService<PdfDraftStore>().DeleteTrip(tripId);
            await TripItService.CleanupOwnership(data, tripId, userId, token, context.RequestServices?.GetService<ILogger<TripItCleanupService>>());
        }
        return result.First is null ? Http.Error(Http.Conflict) : Http.Json(new { userId, role = (string?)null, removed = true });
    }

    public async Task<IResult> Document(string tripId, string key, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId) || !Key.IsMatch(key)) return Http.Error(Http.NotFound);
        if (await TripAccess(tripId, context, token) is null) return Http.Error(Http.NotFound);
        var metadata = (await data.Query(Sql.Document, [tripId, key], token)).First;
        if (metadata is not { } row) return Http.Error(Http.NotFound);
        var content = await data.GetDocument(row.Text("object_key"), token);
        return content is null ? Http.Error(Http.NotFound) : Results.File(content, "application/octet-stream");
    }

    public async Task<IResult> SaveDocument(string tripId, string key, HttpContext context, CancellationToken token)
    {
        if (!Id(tripId) || !Key.IsMatch(key)) return Http.Error(Http.NotFound);
        var access = await TripAccess(tripId, context, token);
        if (access is null) return Http.Error(Http.NotFound);
        if (access == "viewer") return Denied("document");
        var length = context.Request.ContentLength;
        if (length is > 1_048_576) return Http.Error(Http.Invalid);
        using var buffer = new MemoryStream();
        var chunk = new byte[16_384];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk.AsMemory(), token)) > 0)
        {
            if (buffer.Length + read > 1_048_576) return Http.Error(Http.Invalid);
            await buffer.WriteAsync(chunk.AsMemory(0, read), token);
        }
        var objectKey = $"{tripId}.{key}";
        var principal = Http.Principal(context);
        await data.PutDocument(objectKey, buffer.ToArray(), token);
        var result = await data.Query(Sql.SaveDocument, [tripId, key, objectKey, principal.UserId, Now], token);
        return result.First is null ? Http.Error(Http.Conflict) : Http.Json(new { key });
    }

    private async Task<string?> TripAccess(string tripId, HttpContext context, CancellationToken token)
    {
        var row = (await data.Query(Sql.Member, [tripId, Http.Principal(context).UserId], token)).First;
        return row?.Text("role");
    }

    private static IResult Session(HttpContext context, string userId, string sessionId, string csrf, string token,
        DateTimeOffset expires, string? tripId = null, string? recovery = null, DateTimeOffset? recoveryExpires = null, int status = 200)
    {
        Http.SessionCookies(context, token, csrf, expires);
        return Http.Json(new { userId, sessionId, csrfToken = csrf, expiresAt = expires, tripId,
            recoveryToken = recovery, recoveryExpiresAt = recoveryExpires }, status);
    }

    private static object TripView(System.Text.Json.JsonElement row) => new
    {
        id = row.Text("id"), slug = row.Text("slug"), title = row.Text("title"), revision = row.Number("revision"), role = row.Text("role"),
        archivedAt = row.OptionalText("archived_at")
    };

    private static IResult Denied(string operation, ApiError? error = null)
    {
        Observability.Denials.Add(1, new KeyValuePair<string, object?>("operation", operation));
        return Http.Error(error ?? Http.Forbidden);
    }

    private static bool Name(string? value) => value is not null && value.Trim().Length is >= 1 and <= 80;
    private static bool Title(string? value) => value is not null && value.Trim().Length is >= 1 and <= 120;
    private static bool SlugValue(string value) => value.Length is >= 1 and <= 60 && Slug.IsMatch(value);
    private static bool Id(string? value) => Guid.TryParseExact(value, "D", out _);
    private static bool Role(string? value) => value is not null && Roles.Contains(value);
}
