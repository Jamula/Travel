using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class MetaOidcTests
{
    private const string Origin = "https://travel.test";
    private const string Api = "https://api.travel.test";
    private const string Authority = "https://www.facebook.com";
    private const string Authorization = Authority + "/v27.0/dialog/oauth";
    private const string TokenEndpoint = "https://graph.facebook.com/v27.0/oauth/access_token";
    private const string Jwks = Authority + "/.well-known/oauth/openid/jwks/";
    private const string Client = "synthetic-meta-app";
    private const string Secret = "synthetic-meta-secret";
    private const string Subject = "synthetic-meta-pairwise";
    private const string CallbackPath = "/api/v1/auth/oidc/callback/meta";

    [TestMethod]
    public async Task Direct_GET_callback_links_an_invited_viewer_and_reuses_only_the_stable_subject()
    {
        await using var host = await Host.Start();
        var availability = await Host.Body(await host.Send("GET", "/api/v1/auth/oidc"));
        Assert.IsTrue(availability.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("meta", availability.GetProperty("provider").GetString());
        var advertised = availability.GetProperty("providers").EnumerateArray().Single();
        Assert.AreEqual("meta", advertised.GetProperty("id").GetString());
        Assert.AreEqual("Meta / Facebook", advertised.GetProperty("name").GetString());
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link/meta", member);
        Assert.AreEqual(HttpStatusCode.OK, start.StatusCode);
        var challenge = new Uri((await Host.Body(start)).GetProperty("url").GetString()!);
        var query = QueryHelpers.ParseQuery(challenge.Query);
        Assert.AreEqual(Authorization, challenge.GetLeftPart(UriPartial.Path));
        Assert.AreEqual("query", query["response_mode"].ToString());
        Assert.AreEqual("code", query["response_type"].ToString());
        Assert.AreEqual("openid", query["scope"].ToString());
        Assert.AreEqual(Client, query["client_id"].ToString());
        Assert.AreEqual(Api + CallbackPath, query["redirect_uri"].ToString());
        Assert.AreEqual("S256", query["code_challenge_method"].ToString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(query["state"].ToString()));
        Assert.IsFalse(string.IsNullOrWhiteSpace(query["nonce"].ToString()));
        host.Tokens.Response = host.Token(query["nonce"].ToString(), email: "first@fixture.test");

        var linked = await host.Callback(start, query["state"].ToString(), member);
        Assert.AreEqual(Origin + "/login?oidc=linked", linked.Headers.Location?.AbsoluteUri);
        var exchange = host.Tokens.Exchange!;
        Assert.AreEqual(HttpMethod.Get, exchange.Method);
        Assert.AreEqual(TokenEndpoint, exchange.Endpoint);
        Assert.IsNull(exchange.Body);
        Assert.IsNull(exchange.Authorization);
        Assert.AreEqual("authorization_code", exchange.Fields["grant_type"]);
        Assert.AreEqual(Client, exchange.Fields["client_id"]);
        Assert.AreEqual(Secret, exchange.Fields["client_secret"]);
        Assert.AreEqual(Api + CallbackPath, exchange.Fields["redirect_uri"]);
        Assert.AreEqual("synthetic-code", exchange.Fields["code"]);
        Assert.IsTrue(exchange.Fields["code_verifier"].Length >= 43);
        Assert.AreEqual(query["code_challenge"].ToString(), Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(exchange.Fields["code_verifier"])))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        Assert.AreEqual("no-referrer", linked.Headers.GetValues("Referrer-Policy").Single());

        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual("meta", identities.GetProperty("identities")[0].GetProperty("provider").GetString());
        Assert.IsFalse(identities.GetRawText().Contains(Subject, StringComparison.Ordinal));
        Assert.IsFalse(identities.GetRawText().Contains("fixture.test", StringComparison.Ordinal));
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{member.Trip}", member))).GetProperty("role").GetString());

        var signin = await host.Send("GET", "/api/v1/auth/oidc/signin/meta");
        var signinQuery = QueryHelpers.ParseQuery(signin.Headers.Location!.Query);
        host.Tokens.Response = host.Token(signinQuery["nonce"].ToString(), email: "changed@fixture.test");
        var signed = await host.Callback(signin, signinQuery["state"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=signed-in", signed.Headers.Location?.AbsoluteUri);
        var session = Host.SessionFrom(await Host.Body(await host.Send("GET", "/api/v1/auth/session", Host.Cookies(signed))), signed);
        Assert.AreEqual(member.UserId, session.UserId);
        Assert.AreNotEqual(member.Token, session.Token);
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{member.Trip}", session))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{member.Trip}/collaboration", session,
            new { title = "not allowed", revision = 1 })).StatusCode);
        var otherTrip = await host.Send("POST", "/api/v1/trips", owner, new { title = "Other", slug = "other" });
        Assert.AreEqual(HttpStatusCode.Created, otherTrip.StatusCode);
        var otherTripId = (await Host.Body(otherTrip)).GetProperty("id").GetString();
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{otherTripId}", session)).StatusCode);

        var another = await host.Invite(owner);
        var conflict = await host.Send("POST", "/api/v1/auth/oidc/link/meta", another);
        var conflictQuery = QueryHelpers.ParseQuery(new Uri((await Host.Body(conflict)).GetProperty("url").GetString()!).Query);
        host.Tokens.Response = host.Token(conflictQuery["nonce"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=conflict", (await host.Callback(conflict, conflictQuery["state"].ToString(), another)).Headers.Location?.AbsoluteUri);
        var unlinked = await host.Send("GET", "/api/v1/auth/oidc/signin/meta");
        var unlinkedQuery = QueryHelpers.ParseQuery(unlinked.Headers.Location!.Query);
        host.Tokens.Response = host.Token(unlinkedQuery["nonce"].ToString(), "different-subject", "first@fixture.test");
        var denied = await host.Callback(unlinked, unlinkedQuery["state"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=unlinked", denied.Headers.Location?.AbsoluteUri);
        Assert.IsFalse(denied.Headers.Contains("Set-Cookie") && denied.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/meta", member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{member.Trip}", member)).StatusCode);
    }

    [TestMethod]
    public async Task Configured_Meta_is_unadvertised_and_unavailable_when_OIDC_is_disabled()
    {
        await using var host = await Host.Start(enabled: false);
        var availability = await Host.Body(await host.Send("GET", "/api/v1/auth/oidc"));
        Assert.IsFalse(availability.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(0, availability.GetProperty("providers").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Send("GET", "/api/v1/auth/oidc/signin/meta")).StatusCode);
        Assert.AreEqual(0, host.Tokens.Calls);
    }

    [TestMethod]
    public async Task Meta_can_be_disabled_independently_when_another_provider_is_enabled()
    {
        await using var host = await Host.Start(metaEnabled: false, otherProvider: true);
        var availability = await Host.Body(await host.Send("GET", "/api/v1/auth/oidc"));
        Assert.IsTrue(availability.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("other", availability.GetProperty("provider").GetString());
        var advertised = availability.GetProperty("providers").EnumerateArray().Single();
        Assert.AreEqual("other", advertised.GetProperty("id").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/auth/oidc/signin/meta")).StatusCode);
        Assert.AreEqual(0, host.Tokens.Calls);
        Assert.AreEqual(0, host.Tokens.MetadataCalls.Count);
    }

    [TestMethod]
    public async Task Direct_callback_rejects_invalid_claims_and_access_tokens_without_an_id_token()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner);
        foreach (var failure in new[] { "state", "nonce", "issuer", "audience", "signature", "expiry", "subject", "access-token-only", "error" })
        {
            var start = await host.Send("POST", "/api/v1/auth/oidc/link/meta", member);
            var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
            var calls = host.Tokens.Calls;
            host.Tokens.Response = failure switch
            {
                "access-token-only" => null,
                "error" => new { error = "invalid_grant", error_description = "synthetic-private-detail" },
                _ => host.Token(failure == "nonce" ? "wrong" : query["nonce"].ToString(), failure == "subject" ? "" : Subject,
                    issuer: failure == "issuer" ? "https://wrong.test" : Authority, audience: failure == "audience" ? "wrong" : Client,
                    wrongSignature: failure == "signature", expired: failure == "expiry")
            };
            host.Tokens.Failure = failure == "error";
            var response = await host.Callback(start, failure == "state" ? "wrong" : query["state"].ToString(), member);
            Assert.AreEqual(Origin + "/login?oidc=failed", response.Headers.Location?.AbsoluteUri, failure);
            Assert.IsFalse(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)), failure);
            Assert.IsFalse(response.Headers.Location!.AbsoluteUri.Contains("synthetic", StringComparison.Ordinal), failure);
            Assert.AreEqual(failure == "state" ? calls : calls + 1, host.Tokens.Calls, failure);
        }
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual(0, identities.GetProperty("identities").GetArrayLength());
    }

    [TestMethod]
    public async Task Direct_GET_exchange_omits_the_secret_when_disabled_and_never_redirects_or_rewrites_other_endpoints()
    {
        await using var host = await Host.Start(sendSecret: false);
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link/meta", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.Response = host.Token(query["nonce"].ToString());
        var linked = await host.Callback(start, query["state"].ToString(), member);
        Assert.AreEqual(Origin + "/login?oidc=linked", linked.Headers.Location?.AbsoluteUri);
        Assert.AreEqual(HttpMethod.Get, host.Tokens.Exchange!.Method);
        Assert.IsFalse(host.Tokens.Exchange.Fields.ContainsKey("client_secret"));
        Assert.IsTrue(host.Tokens.Exchange.Fields.ContainsKey("code_verifier"));
        Assert.IsNull(host.Tokens.Exchange.Authorization);

        var handler = (DelegatingHandler)Activator.CreateInstance(typeof(Travel.Api.Api).Assembly.GetType("Travel.Api.OidcGetHandler")!, TokenEndpoint, true)!;
        Assert.IsFalse(((HttpClientHandler)handler.InnerHandler!).AllowAutoRedirect);
        handler.InnerHandler.Dispose();
        handler.InnerHandler = new RejectingHandler();
        using var client = new HttpClient(handler);
        var request = new HttpRequestMessage(HttpMethod.Post, "https://wrong.test/token") { Content = new StringContent("code=synthetic", Encoding.UTF8, "application/x-www-form-urlencoded") };
        using var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(HttpMethod.Post, request.Method);
        Assert.AreEqual("https://wrong.test/token", request.RequestUri?.AbsoluteUri);
        Assert.AreEqual("code=synthetic", await request.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Explicit_protocol_retrieves_only_the_configured_JWKS_without_requiring_Meta_discovery()
    {
        var configuration = new OpenIdConnectConfiguration { Issuer = Authority, AuthorizationEndpoint = Authorization, TokenEndpoint = TokenEndpoint, JwksUri = Jwks };
        var retriever = (IConfigurationRetriever<OpenIdConnectConfiguration>)Activator.CreateInstance(
            typeof(Travel.Api.Api).Assembly.GetType("Travel.Api.OidcConfigurationRetriever")!, configuration)!;
        using var rsa = RSA.Create(2048);
        var publicKey = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "synthetic" });
        var documents = new MetadataRetriever(JsonSerializer.Serialize(new { keys = new[] { publicKey } }));
        var result = await retriever.GetConfigurationAsync(Authority + "/.well-known/openid-configuration", documents, CancellationToken.None);
        Assert.AreEqual(Authority, result.Issuer);
        Assert.AreEqual(Authorization, result.AuthorizationEndpoint);
        Assert.AreEqual(TokenEndpoint, result.TokenEndpoint);
        Assert.AreEqual(Jwks, result.JwksUri);
        Assert.AreEqual("synthetic", result.SigningKeys.Single().KeyId);
        CollectionAssert.AreEqual(new[] { Jwks }, documents.Calls);
        var failed = new MetadataRetriever("invalid JSON");
        await Assert.ThrowsAsync<Exception>(() => retriever.GetConfigurationAsync(Authority, failed, CancellationToken.None));
        CollectionAssert.AreEqual(new[] { Jwks }, failed.Calls);
    }

    [TestMethod]
    public async Task Explicit_protocol_uses_the_configured_backchannel_for_development_JWKS_and_callback_validation()
    {
        const string local = "http://127.0.0.1:12345";
        const string jwks = local + "/jwks";
        await using var host = await Host.Start(fetchJwks: true, authority: local, jwks: jwks);
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link/meta", member);
        Assert.AreEqual(HttpStatusCode.OK, start.StatusCode);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.Response = host.Token(query["nonce"].ToString(), issuer: local);
        var linked = await host.Callback(start, query["state"].ToString(), member);
        Assert.AreEqual(Origin + "/login?oidc=linked", linked.Headers.Location?.AbsoluteUri);
        CollectionAssert.AreEqual(new[] { jwks }, host.Tokens.MetadataCalls);
        Assert.AreEqual(HttpMethod.Get, host.Tokens.Exchange!.Method);
        Assert.AreEqual(TokenEndpoint, host.Tokens.Exchange.Endpoint);
        Assert.IsTrue(host.Tokens.Exchange.Fields.ContainsKey("code_verifier"));
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        private readonly RSA signing;
        public MetaTransport Tokens { get; }
        private Host(WebApplication app, RSA signing, MetaTransport tokens) { this.app = app; this.signing = signing; Tokens = tokens; client = app.GetTestClient(); client.BaseAddress = new Uri(Api); }

        public static async Task<Host> Start(bool sendSecret = true, bool enabled = true, bool fetchJwks = false, string authority = Authority, string jwks = Jwks,
            bool metaEnabled = true, bool otherProvider = false)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Travel.Api.Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            const string prefix = "Travel:Oidc:Providers:meta:";
            var settings = new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001", ["Travel:AllowedOrigins:0"] = Origin,
                ["Travel:Oidc:Enabled"] = enabled.ToString(), ["Travel:Oidc:UiOrigin"] = Origin, [prefix + "DisplayName"] = "Meta / Facebook",
                [prefix + "Enabled"] = metaEnabled.ToString(),
                [prefix + "Authority"] = authority, [prefix + "Issuer"] = authority, [prefix + "ClientId"] = Client, [prefix + "ClientSecret"] = Secret,
                [prefix + "RedirectUri"] = Api + CallbackPath, [prefix + "AuthorizationEndpoint"] = Authorization, [prefix + "TokenEndpoint"] = TokenEndpoint,
                [prefix + "JwksUri"] = jwks, [prefix + "ResponseMode"] = "query", [prefix + "TokenEndpointMethod"] = "get",
                [prefix + "ClientAuthenticationMethod"] = sendSecret ? "query" : "client_secret_post", [prefix + "SendClientSecret"] = sendSecret.ToString()
            };
            if (otherProvider)
            {
                const string other = "Travel:Oidc:Providers:other:";
                settings[other + "Authority"] = "https://other.fixture.test";
                settings[other + "ClientId"] = "synthetic-other";
                settings[other + "ClientSecret"] = "synthetic-other-secret";
                settings[other + "RedirectUri"] = Api + OidcService.ProviderCallback("other");
            }
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            var signing = RSA.Create(2048);
            var tokens = new MetaTransport();
            var publicKey = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(signing.ExportParameters(false)) { KeyId = "synthetic" });
            tokens.Jwks = JsonSerializer.Serialize(new { keys = new[] { publicKey } });
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(new TestGateway());
            builder.Services.PostConfigure<OpenIdConnectOptions>(OidcRegistration.SchemeName("meta"), oidc =>
            {
                if (!fetchJwks)
                {
                    oidc.Configuration = new OpenIdConnectConfiguration { Issuer = authority, AuthorizationEndpoint = Authorization, TokenEndpoint = TokenEndpoint, JwksUri = jwks };
                    oidc.Configuration.SigningKeys.Add(new RsaSecurityKey(signing.ExportParameters(false)) { KeyId = "synthetic" });
                    oidc.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(oidc.Configuration);
                }
                var handler = (DelegatingHandler)oidc.BackchannelHttpHandler!;
                handler.InnerHandler!.Dispose();
                handler.InnerHandler = tokens;
            });
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, signing, tokens);
        }

        public string Token(string nonce, string subject = Subject, string? email = null, string issuer = Authority, string audience = Client, bool wrongSignature = false, bool expired = false)
        {
            using var other = RSA.Create(2048);
            var claims = new List<Claim> { new("nonce", nonce), new("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64) };
            if (subject.Length > 0) claims.Add(new Claim("sub", subject));
            if (email is not null) claims.Add(new Claim("email", email));
            var key = new RsaSecurityKey(wrongSignature ? other.ExportParameters(true) : signing.ExportParameters(true)) { KeyId = "synthetic" };
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience, claims, DateTime.UtcNow.AddMinutes(-5),
                DateTime.UtcNow.AddMinutes(expired ? -1 : 5), new SigningCredentials(key, SecurityAlgorithms.RsaSha256)));
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, bootstrap: true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            return SessionFrom(await Body(response), response);
        }

        public async Task<Session> Invite(Session owner)
        {
            var invite = await Body(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role = "viewer" }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", body: new { token = invite.GetProperty("token").GetString(), displayName = "Member" });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            return SessionFrom(await Body(response), response) with { Trip = owner.Trip };
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, bool bootstrap = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            request.Headers.Add("Origin", Origin);
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-bootstrap-secret-for-test-only-0001");
            return await client.SendAsync(request);
        }

        public async Task<HttpResponseMessage> Callback(HttpResponseMessage start, string state, Session? session = null)
        {
            var url = QueryHelpers.AddQueryString(Api + CallbackPath, new Dictionary<string, string?> { ["state"] = state, ["code"] = "synthetic-code" });
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            var cookies = start.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0]).ToList();
            if (session is not null) cookies.AddRange([$"{Http.SessionCookie}={session.Token}", $"{Http.CsrfCookie}={session.Csrf}"]);
            request.Headers.Add("Cookie", string.Join("; ", cookies));
            return await client.SendAsync(request);
        }

        public static Session Cookies(HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            var csrf = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.CsrfCookie + "=", StringComparison.Ordinal));
            return new("", csrf.Split(';')[0].Split('=', 2)[1], cookie.Split(';')[0].Split('=', 2)[1], "");
        }

        public static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = Cookies(response);
            return new(body.GetProperty("userId").GetString()!, cookie.Csrf, cookie.Token, body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }

        public static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); signing.Dispose(); }
    }

    private sealed record Session(string UserId, string Csrf, string Token, string Trip);
    private sealed record Exchange(HttpMethod Method, string Endpoint, string? Body, string? Authorization, Dictionary<string, string> Fields);

    private sealed class MetaTransport : HttpMessageHandler
    {
        public object? Response { get; set; }
        public bool Failure { get; set; }
        public string? Jwks { get; set; }
        public List<string> MetadataCalls { get; } = [];
        public Exchange? Exchange { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && Jwks is not null && request.RequestUri?.AbsolutePath == "/jwks")
            {
                MetadataCalls.Add(request.RequestUri.AbsoluteUri);
                return new(HttpStatusCode.OK) { Content = new StringContent(Jwks, Encoding.UTF8, "application/json") };
            }
            Calls++;
            var fields = QueryHelpers.ParseQuery(request.RequestUri!.Query).ToDictionary(item => item.Key, item => item.Value.ToString());
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Exchange = new(request.Method, request.RequestUri.GetLeftPart(UriPartial.Path), body, request.Headers.Authorization?.ToString(), fields);
            Assert.AreEqual(TokenEndpoint, Exchange.Endpoint);
            if (Failure) return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(Response) };
            var payload = new Dictionary<string, object?> { ["access_token"] = "synthetic-access", ["token_type"] = "Bearer", ["expires_in"] = 300 };
            if (Response is not null) payload["id_token"] = Response;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };
        }
    }

    private sealed class RejectingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class MetadataRetriever(string document) : IDocumentRetriever
    {
        public List<string> Calls { get; } = [];
        public Task<string> GetDocumentAsync(string address, CancellationToken cancel) { Calls.Add(address); return Task.FromResult(document); }
    }
}
