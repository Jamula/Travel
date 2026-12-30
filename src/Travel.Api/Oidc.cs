using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Travel.Api.Data;

namespace Travel.Api;

public static class OidcRegistration
{
    public const string Scheme = "travel-oidc";

    public static IServiceCollection AddTravelOidc(this IServiceCollection services, OidcOptions options, IHostEnvironment environment)
    {
        services.AddAuthentication();
        services.AddDataProtection();
        services.AddScoped<OidcService>();
        if (!options.Enabled) return services;
        services.AddSingleton<IExternalIdentityProvider, OidcIdentityProvider>();
        services.AddAuthentication().AddCookie("travel-oidc-state", cookie =>
        {
            cookie.Cookie.Name = ".Travel.Oidc.Unused";
            cookie.Cookie.HttpOnly = true;
            cookie.Cookie.SecurePolicy = environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        });
        foreach (var (id, provider) in options.ConfiguredProviders())
        {
            if (!provider.Enabled) continue;
            services.AddAuthentication().AddOpenIdConnect(SchemeName(id), oidc =>
        {
            oidc.SignInScheme = "travel-oidc-state";
            oidc.Authority = provider.Authority;
            oidc.ClientId = provider.ClientId;
            oidc.ClientSecret = provider.ClientSecret;
            oidc.CallbackPath = id == "oidc" && provider.RedirectUri?.EndsWith(OidcService.CallbackPath, StringComparison.Ordinal) == true ?
                OidcService.CallbackPath : OidcService.ProviderCallback(id);
            oidc.RequireHttpsMetadata = !environment.IsDevelopment() || provider.Authority?.StartsWith("https:", StringComparison.OrdinalIgnoreCase) == true;
            oidc.ResponseType = OpenIdConnectResponseType.Code;
            oidc.ResponseMode = provider.ResponseMode == "query" ? OpenIdConnectResponseMode.Query : OpenIdConnectResponseMode.FormPost;
            oidc.UsePkce = true;
            oidc.SaveTokens = false;
            oidc.GetClaimsFromUserInfoEndpoint = false;
            oidc.MapInboundClaims = false;
            oidc.BackchannelHttpHandler = provider.ClientAuthenticationMethod == "client_secret_basic" ?
                new OidcBasicHandler(provider.ClientId!, provider.ClientSecret!) : new HttpClientHandler { AllowAutoRedirect = false };
            if (provider.TokenEndpointMethod == "get")
            {
                oidc.BackchannelHttpHandler = new OidcGetHandler(provider.TokenEndpoint!, provider.SendClientSecret);
            }
            if (provider.AuthorizationEndpoint is not null && provider.TokenEndpoint is not null && provider.JwksUri is not null)
            {
                oidc.Configuration = new OpenIdConnectConfiguration { Issuer = provider.Issuer ?? provider.Authority,
                    AuthorizationEndpoint = provider.AuthorizationEndpoint, TokenEndpoint = provider.TokenEndpoint, JwksUri = provider.JwksUri };
            }
            oidc.Scope.Clear();
            foreach (var scope in provider.Scopes ?? ["openid"]) oidc.Scope.Add(scope);
            oidc.TokenValidationParameters.ValidIssuer = provider.Issuer ?? provider.Authority;
            oidc.TokenValidationParameters.ValidateIssuer = true;
            if (provider.Issuer is { } issuer && issuer != provider.Authority)
                oidc.TokenValidationParameters.ConfigurationManager = null;
            if (provider.Issuer is { } explicitIssuer && explicitIssuer != provider.Authority)
                oidc.TokenValidationParameters.ValidIssuers = [explicitIssuer];
            oidc.TokenValidationParameters.ValidAudience = provider.ClientId;
            oidc.TokenValidationParameters.ValidateAudience = true;
            oidc.TokenValidationParameters.RequireSignedTokens = true;
            oidc.TokenValidationParameters.ValidateIssuerSigningKey = true;
            oidc.TokenValidationParameters.ValidateLifetime = true;
            oidc.TokenValidationParameters.RequireExpirationTime = true;
            oidc.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(1);
            oidc.TokenValidationParameters.ValidAlgorithms = ["RS256", "RS384", "RS512", "PS256", "ES256", "ES384", "ES512"];
            oidc.TokenValidationParameters.NameClaimType = "sub";
            // The handler validates state and correlation before token redemption; its protocol context does not carry state.
            oidc.ProtocolValidator = new OpenIdConnectProtocolValidator { RequireState = false, RequireStateValidation = false, RequireNonce = true };
            oidc.CorrelationCookie.Name = ".Travel.Oidc.Correlation." + id + ".";
            oidc.NonceCookie.Name = ".Travel.Oidc.Nonce." + id + ".";
            foreach (var cookie in new[] { oidc.CorrelationCookie, oidc.NonceCookie })
            {
                cookie.Path = "/api/v1/auth/oidc";
                cookie.HttpOnly = true;
                cookie.SecurePolicy = environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
                cookie.SameSite = SameSiteMode.None;
                cookie.IsEssential = true;
            }
            oidc.Events = new OpenIdConnectEvents
            {
                OnRedirectToIdentityProvider = context =>
                {
                    context.ProtocolMessage.RedirectUri = provider.RedirectUri;
                    if (provider.ResponseMode == "query") context.ProtocolMessage.ResponseMode = OpenIdConnectResponseMode.Query;
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    var subject = context.Principal?.FindAll("sub").ToArray();
                    if (context.SecurityToken.Issuer != (provider.Issuer ?? provider.Authority) ||
                        string.IsNullOrEmpty(context.SecurityToken.RawSignature) || context.SecurityToken.SignatureAlgorithm is not
                            ("RS256" or "RS384" or "RS512" or "PS256" or "ES256" or "ES384" or "ES512") || subject is not { Length: 1 } ||
                        subject[0].Value is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(subject[0].Value))
                        context.Fail("Invalid external identity.");
                    return Task.CompletedTask;
                },
                OnAuthorizationCodeReceived = context =>
                {
                    if (!provider.SendClientSecret && context.TokenEndpointRequest is not null) context.TokenEndpointRequest.ClientSecret = null;
                    return Task.CompletedTask;
                },
                OnTicketReceived = context => context.HttpContext.RequestServices.GetRequiredService<OidcService>().Ticket(context),
                OnAccessDenied = context => context.HttpContext.RequestServices.GetRequiredService<OidcService>().Failure(context),
                OnRemoteFailure = context => context.HttpContext.RequestServices.GetRequiredService<OidcService>().Failure(context)
            };
            });
            if (provider.AuthorizationEndpoint is not null && provider.TokenEndpoint is not null && provider.JwksUri is not null)
            {
                // The remote handler initializes Backchannel before this post-configure step.
                services.PostConfigure<OpenIdConnectOptions>(SchemeName(id), oidc =>
                {
                    oidc.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                        provider.JwksUri!, new OidcConfigurationRetriever(oidc.Configuration!),
                        new HttpDocumentRetriever(oidc.Backchannel) { RequireHttps = oidc.RequireHttpsMetadata });
                });
            }
        }
        return services;
    }

    public static string SchemeName(string provider) => Scheme + "." + provider;

    public static void MapOidc(this IEndpointRouteBuilder routes)
    {
        var api = routes is RouteGroupBuilder ? routes : routes.MapGroup("/api/v1");
        api.MapGet("/auth/oidc", (OidcService service) => service.Availability()).WithMetadata(new OperationName("identity.oidc.availability"));
        api.MapGet("/auth/oidc/signin", (HttpContext context, OidcService service) => service.Start(context, false))
            .WithMetadata(new OperationName("identity.oidc.signin")).RequireRateLimiting("public-auth");
        api.MapGet("/auth/oidc/signin/{provider}", (string provider, HttpContext context, OidcService service) => service.Start(context, false, provider))
            .WithMetadata(new OperationName("identity.oidc.signin")).RequireRateLimiting("public-auth");
        api.MapPost("/auth/oidc/link", (HttpContext context, OidcService service) => service.Start(context, true))
            .WithMetadata(new OperationName("identity.oidc.link")).RequireRateLimiting("public-auth");
        api.MapPost("/auth/oidc/link/{provider}", (string provider, HttpContext context, OidcService service) => service.Start(context, true, provider))
            .WithMetadata(new OperationName("identity.oidc.link")).RequireRateLimiting("public-auth");
        api.MapPost("/auth/oidc/complete", (HttpContext context, OidcService service) => service.Complete(context))
            .WithMetadata(new OperationName("identity.oidc.complete")).RequireRateLimiting("public-auth");
        api.MapPost("/auth/oidc/complete/{provider}", (string provider, HttpContext context, OidcService service) => service.Complete(context, provider))
            .WithMetadata(new OperationName("identity.oidc.complete")).RequireRateLimiting("public-auth");
        api.MapMethods("/auth/oidc/callback", ["GET", "POST"], (HttpContext context, OidcService service) => service.Callback(context))
            .WithMetadata(new OperationName("identity.oidc.callback"));
        api.MapMethods("/auth/oidc/callback/{provider}", ["GET", "POST"], (string provider, HttpContext context, OidcService service) => service.Callback(context, provider))
            .WithMetadata(new OperationName("identity.oidc.callback"));
    }
}

internal sealed class OidcBasicHandler(string client, string secret) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post && request.Content is not null)
        {
            var body = await request.Content.ReadAsStringAsync(cancellationToken);
            var fields = body.Split('&');
            if (fields.Any(field => field.StartsWith("client_secret=", StringComparison.Ordinal)))
            {
                var remaining = fields.Where(field => !field.StartsWith("client_secret=", StringComparison.Ordinal));
                request.Content = new StringContent(string.Join("&", remaining), Encoding.UTF8, "application/x-www-form-urlencoded");
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.ASCII.GetBytes(Uri.EscapeDataString(client) + ":" + Uri.EscapeDataString(secret))));
            }
        }
        return await base.SendAsync(request, cancellationToken);
    }
}

internal sealed class OidcGetHandler(string tokenEndpoint, bool sendSecret) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post && request.RequestUri?.AbsoluteUri == tokenEndpoint && request.Content is not null)
        {
            var body = await request.Content.ReadAsStringAsync(cancellationToken);
            var parameters = QueryHelpers.ParseQuery(body).Where(item => sendSecret || item.Key != "client_secret")
                .ToDictionary(item => item.Key, item => (string?)item.Value.ToString());
            request.RequestUri = new Uri(QueryHelpers.AddQueryString(tokenEndpoint, parameters));
            request.Method = HttpMethod.Get;
            request.Content = null;
        }
        return await base.SendAsync(request, cancellationToken);
    }
}

internal sealed class OidcConfigurationRetriever(OpenIdConnectConfiguration configuration) : IConfigurationRetriever<OpenIdConnectConfiguration>
{
    public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(string address, IDocumentRetriever retriever, CancellationToken cancel)
    {
        var current = new OpenIdConnectConfiguration { Issuer = configuration.Issuer, AuthorizationEndpoint = configuration.AuthorizationEndpoint,
            TokenEndpoint = configuration.TokenEndpoint, JwksUri = configuration.JwksUri };
        var keys = await retriever.GetDocumentAsync(configuration.JwksUri, cancel);
        var set = new Microsoft.IdentityModel.Tokens.JsonWebKeySet(keys);
        foreach (var key in set.GetSigningKeys()) current.SigningKeys.Add(key);
        return current;
    }
}

public sealed class OidcService(IOptions<TravelOptions> options, IWorkerGateway data, TimeProvider clock, IDataProtectionProvider protection)
{
    public const string CallbackPath = "/api/v1/auth/oidc/callback";
    private const string Mode = "travel-mode";
    private const string User = "travel-user";
    private const string Session = "travel-session";
    private const string Flow = "travel-flow";
    private const string LinkPurpose = "Travel.Oidc.Link.v1";
    private OidcOptions Settings => options.Value.Oidc;
    private ITimeLimitedDataProtector LinkProtector => protection.CreateProtector(LinkPurpose).ToTimeLimitedDataProtector();

    public static bool ValidProvider(string value) => value is { Length: >= 1 and <= 64 } && Regex.IsMatch(value, "^[a-z][a-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant);
    public static string ProviderCallback(string provider) => CallbackPath + "/" + provider;
    public static bool IsCallback(string path) => string.Equals(path, CallbackPath, StringComparison.Ordinal) ||
        path.StartsWith(CallbackPath + "/", StringComparison.Ordinal) && ValidProvider(path[(CallbackPath.Length + 1)..]);
    public static string LinkCookie(string provider, string? flow = null) => ".Travel.Oidc.Link." + provider + (flow is null ? "" : "." + flow);

    public IResult Availability() => Http.Json(new { enabled = Settings.Enabled,
        provider = Settings.Enabled && Settings.ConfiguredProviders().Count(provider => provider.Value.Enabled) == 1 ?
            Settings.ConfiguredProviders().First(provider => provider.Value.Enabled).Key : null,
        providers = Settings.Enabled ? Settings.ConfiguredProviders().Where(provider => provider.Value.Enabled).OrderBy(provider => provider.Key, StringComparer.Ordinal)
            .Select(provider => new { id = provider.Key, name = provider.Value.DisplayName ?? provider.Key }).ToArray() : [] });
    public IResult Callback(HttpContext context, string? provider = null)
    {
        if (!Settings.Enabled) return Http.Error(Http.Unavailable);
        // Configured handlers run before this fallback; unknown or disabled providers must not reflect callback input.
        Redirect(context, "failed");
        return Results.Empty;
    }

    public async Task<IResult> Start(HttpContext context, bool link, string? provider = null)
    {
        if (!Settings.Enabled) return Http.Error(Http.Unavailable);
        var providers = Settings.ConfiguredProviders().Where(item => item.Value.Enabled).ToArray();
        if (provider is null && providers.Length == 1) provider = providers[0].Key;
        if (provider is null || !ValidProvider(provider) || !providers.Any(item => item.Key == provider)) return Http.Error(Http.NotFound);
        var properties = new AuthenticationProperties { RedirectUri = "/" };
        properties.Items[Mode] = link ? "link" : "signin";
        if (link)
        {
            if (!context.Items.TryGetValue(typeof(Principal), out var value) || value is not Principal principal) return Http.Error(Http.Unauthorized);
            properties.Items[User] = principal.UserId;
            properties.Items[Session] = principal.SessionId;
            properties.Items[Flow] = TokenService.NewToken();
            var now = clock.GetUtcNow();
            var registered = (await data.Query(M04Sql.ContinuationCreate, [TokenService.Hash(properties.Items[Flow]!), principal.UserId, provider,
                principal.SessionId, Http.Stamp(now.AddMinutes(15)), Http.Stamp(now), principal.UserId, provider, principal.SessionId,
                principal.UserId, Http.Stamp(now)], context.RequestAborted)).First;
            if (registered is null) return Http.Error(Http.Unauthorized);
        }
        try { await context.ChallengeAsync(OidcRegistration.SchemeName(provider), properties); }
        catch (InvalidOperationException exception) when (exception.InnerException is IOException) { return Http.Error(Http.Unavailable); }
        catch (HttpRequestException) { return Http.Error(Http.Unavailable); }
        catch (TaskCanceledException) when (!context.RequestAborted.IsCancellationRequested) { return Http.Error(Http.Unavailable); }
        if (!link) return Results.Empty;
        var location = context.Response.Headers.Location.ToString();
        if (location.Length == 0) return Http.Error(Http.Unavailable);
        context.Response.Headers.Remove("Location");
        context.Response.StatusCode = 200;
        return Http.Json(new { url = location });
    }

    public async Task Ticket(TicketReceivedContext context)
    {
        context.HandleResponse();
        var subject = context.Principal?.FindFirst("sub")?.Value;
        if (subject is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(subject) || context.Properties is not { } properties ||
            !properties.Items.TryGetValue(Mode, out var mode))
        { Redirect(context.HttpContext, "failed"); return; }
        var provider = context.Scheme.Name[(OidcRegistration.Scheme.Length + 1)..];
        var token = context.HttpContext.RequestAborted;
        if (mode == "link")
        {
            if (!properties.Items.TryGetValue(User, out var user) || user is not { Length: > 0 } ||
                !properties.Items.TryGetValue(Session, out var session) || session is not { Length: > 0 } ||
                !properties.Items.TryGetValue(Flow, out var flow) || flow is null || !TokenService.IsToken(flow))
            { Redirect(context.HttpContext, "failed"); return; }
            var registeredAt = clock.GetUtcNow();
            var expiresAt = registeredAt.AddMinutes(5);
            var bound = (await data.Query(M04Sql.ContinuationBind, [TokenService.Hash(provider + ":" + subject), TokenService.NewId(),
                Http.Stamp(expiresAt), TokenService.Hash(flow), user, provider, session, Http.Stamp(registeredAt), user, provider], token)).First;
            if (bound is null) { Redirect(context.HttpContext, "failed"); return; }
            if (Http.Cookie(context.HttpContext, Http.SessionCookie) is not null)
            {
                if (!await Http.Authenticate(context.HttpContext, data, clock) || Http.Principal(context.HttpContext) is not { } direct ||
                    direct.UserId != user || direct.SessionId != session)
                { Redirect(context.HttpContext, "failed"); return; }
                Redirect(context.HttpContext, await CompleteFlow(provider, flow, subject, direct, token) ?? "failed");
                return;
            }
            var proof = new LinkProof(provider, subject, user, session, flow);
            var encoded = LinkProtector.Protect(JsonSerializer.Serialize(proof), TimeSpan.FromMinutes(5));
            context.HttpContext.Response.Cookies.Append(LinkCookie(provider, flow), encoded, LinkCookieOptions(expiresAt));
            Redirect(context.HttpContext, "continue", provider, flow);
            return;
        }
        if (mode != "signin") { Redirect(context.HttpContext, "failed"); return; }
        var sessionId = TokenService.NewId();
        var sessionToken = TokenService.NewToken();
        var csrf = TokenService.NewToken();
        var now = clock.GetUtcNow();
        var expires = now.AddDays(options.Value.SessionDays);
        var hash = TokenService.Hash(provider + ":" + subject);
        var tokenHash = TokenService.Hash(sessionToken);
        var row = (await data.Query(M04Sql.IdentitySignIn, [sessionId, tokenHash, TokenService.Hash(csrf), Http.Stamp(expires), Http.Stamp(now),
            provider, hash, sessionId, tokenHash], token)).First;
        if (row is null) { Redirect(context.HttpContext, "unlinked"); return; }
        Http.SessionCookies(context.HttpContext, sessionToken, csrf, expires);
        Redirect(context.HttpContext, "signed-in");
    }

    public async Task<IResult> Complete(HttpContext context, string? provider = null)
    {
        if (!Settings.Enabled) return Http.Error(Http.Unavailable);
        var providers = Settings.ConfiguredProviders().Where(item => item.Value.Enabled).ToArray();
        if (provider is null && providers.Length == 1) provider = providers[0].Key;
        if (provider is null || !ValidProvider(provider) || !providers.Any(item => item.Key == provider)) return Http.Error(Http.NotFound);
        var flow = context.Request.Query["flow"].ToString();
        if (!TokenService.IsToken(flow)) return Http.Error(Http.Invalid);
        var cookie = Http.Cookie(context, LinkCookie(provider, flow));
        context.Response.Cookies.Delete(LinkCookie(provider, flow), LinkCookieOptions());
        if (!context.Items.TryGetValue(typeof(Principal), out var value) || value is not Principal principal) return Http.Error(Http.Unauthorized);
        if (cookie is null) return Http.Error(Http.Invalid);
        LinkProof? proof;
        try { proof = JsonSerializer.Deserialize<LinkProof>(LinkProtector.Unprotect(cookie)); }
        catch (CryptographicException) { return Http.Error(Http.Invalid); }
        catch (JsonException) { return Http.Error(Http.Invalid); }
        if (proof is null || proof.Provider != provider || proof.Flow != flow || proof.User != principal.UserId || proof.Session != principal.SessionId ||
            proof.Subject is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(proof.Subject)) return Http.Error(Http.Forbidden);
        var outcome = await CompleteFlow(provider, flow, proof.Subject, principal, context.RequestAborted);
        return outcome is null ? Http.Error(Http.Invalid) : Http.Json(new { outcome }, outcome == "conflict" ? 409 : 200);
    }

    private async Task<string?> CompleteFlow(string provider, string flow, string subject, Principal principal, CancellationToken token)
    {
        var now = Http.Stamp(clock.GetUtcNow());
        var hash = TokenService.Hash(provider + ":" + subject);
        var row = (await data.Query(M04Sql.ContinuationComplete, [now, provider, hash, principal.UserId, provider, hash, principal.UserId, provider,
            TokenService.Hash(flow), principal.UserId, provider, principal.SessionId, hash, now, principal.SessionId, principal.UserId, now,
            principal.UserId, provider], token)).First;
        return row?.OptionalText("result");
    }

    private static CookieOptions LinkCookieOptions(DateTimeOffset? expires = null) => new()
    {
        Path = "/api/v1/auth/oidc", Secure = true, SameSite = SameSiteMode.Strict, HttpOnly = true, IsEssential = true, Expires = expires
    };

    private sealed record LinkProof(string Provider, string Subject, string User, string Session, string Flow);

    public Task Failure(AccessDeniedContext context)
    {
        context.HandleResponse();
        Redirect(context.HttpContext, "failed");
        return Task.CompletedTask;
    }

    public Task Failure(RemoteFailureContext context)
    {
        context.HandleResponse();
        Redirect(context.HttpContext, "failed");
        return Task.CompletedTask;
    }

    private void Redirect(HttpContext context, string outcome, string? provider = null, string? flow = null)
    {
        var origin = Settings.UiOrigin!.TrimEnd('/');
        context.Response.Redirect(origin + "/login?oidc=" + outcome + (provider is null ? "" : "&provider=" + Uri.EscapeDataString(provider)) +
            (flow is null ? "" : "&flow=" + Uri.EscapeDataString(flow)));
    }

}

public sealed class OidcIdentityProvider : IExternalIdentityProvider
{
    // The middleware owns proof validation and state binding; arbitrary direct proofs must not link accounts.
    public Task<ExternalIdentity?> VerifyAsync(string provider, string proof, CancellationToken token) => Task.FromResult<ExternalIdentity?>(null);
}
