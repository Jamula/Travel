using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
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
                oidc.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                    provider.Authority! + "/.well-known/openid-configuration", new OidcConfigurationRetriever(oidc.Configuration));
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
        api.MapMethods("/auth/oidc/callback", ["GET", "POST"], (OidcService service) => service.Callback())
            .WithMetadata(new OperationName("identity.oidc.callback"));
        api.MapMethods("/auth/oidc/callback/{provider}", ["GET", "POST"], (string provider, OidcService service) => service.Callback(provider))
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

public sealed class OidcService(IOptions<TravelOptions> options, IWorkerGateway data, TimeProvider clock)
{
    public const string CallbackPath = "/api/v1/auth/oidc/callback";
    private const string Mode = "travel-mode";
    private const string User = "travel-user";
    private const string Session = "travel-session";
    private OidcOptions Settings => options.Value.Oidc;

    public static bool ValidProvider(string value) => value is { Length: >= 1 and <= 64 } && Regex.IsMatch(value, "^[a-z][a-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant);
    public static string ProviderCallback(string provider) => CallbackPath + "/" + provider;
    public static bool IsCallback(string path) => string.Equals(path, CallbackPath, StringComparison.Ordinal) ||
        path.StartsWith(CallbackPath + "/", StringComparison.Ordinal) && ValidProvider(path[(CallbackPath.Length + 1)..]);

    public IResult Availability() => Http.Json(new { enabled = Settings.Enabled,
        provider = Settings.Enabled && Settings.ConfiguredProviders().Count(provider => provider.Value.Enabled) == 1 ?
            Settings.ConfiguredProviders().First(provider => provider.Value.Enabled).Key : null,
        providers = Settings.Enabled ? Settings.ConfiguredProviders().Where(provider => provider.Value.Enabled).OrderBy(provider => provider.Key, StringComparer.Ordinal)
            .Select(provider => new { id = provider.Key, name = provider.Value.DisplayName ?? provider.Key }).ToArray() : [] });
    public IResult Callback(string? provider = null) => Http.Error(Http.Unavailable);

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
        var identity = new ExternalIdentity(provider, subject);
        var token = context.HttpContext.RequestAborted;
        if (mode == "link")
        {
            if (!properties.Items.TryGetValue(User, out var user) || !properties.Items.TryGetValue(Session, out var session) ||
                !await Http.Authenticate(context.HttpContext, data, clock) || Http.Principal(context.HttpContext) is not { } principal ||
                principal.UserId != user || principal.SessionId != session)
            { Redirect(context.HttpContext, "failed"); return; }
            var result = await new CollaborationService(data, clock).LinkIdentity(identity, principal.UserId, token);
            var status = (result as IStatusCodeHttpResult)?.StatusCode;
            Redirect(context.HttpContext, status is 200 or 201 ? "linked" : status == 409 ? "conflict" : "failed");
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

    private void Redirect(HttpContext context, string outcome)
    {
        var origin = Settings.UiOrigin!.TrimEnd('/');
        context.Response.Redirect(origin + "/login?oidc=" + outcome);
    }

}

public sealed class OidcIdentityProvider : IExternalIdentityProvider
{
    // The middleware owns proof validation and state binding; arbitrary direct proofs must not link accounts.
    public Task<ExternalIdentity?> VerifyAsync(string provider, string proof, CancellationToken token) => Task.FromResult<ExternalIdentity?>(null);
}
