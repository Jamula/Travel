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
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class MicrosoftOidcTests
{
    private const string Authority = "https://login.microsoftonline.com/consumers/v2.0";
    private const string Discovery = "https://login.microsoftonline.com/consumers/v2.0/.well-known/openid-configuration";
    private const string Issuer = "https://login.microsoftonline.com/9188040d-6c67-4c5b-b112-36a304b66dad/v2.0";
    private const string AuthorizationEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize";
    private const string TokenEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string JwksUri = "https://login.microsoftonline.com/consumers/discovery/v2.0/keys";
    private const string Client = "synthetic-microsoft-client";
    private const string Secret = "synthetic-microsoft-secret";
    private const string CallbackPath = "/api/v1/auth/oidc/callback/microsoft";
    private const string CompletePath = "/api/v1/auth/oidc/complete/microsoft";
    private const string PendingCookie = ".Travel.Oidc.Link.microsoft.";
    private const string Subject = "synthetic-microsoft-subject";

    [TestMethod]
    [DataRow(Authority)]
    [DataRow(Authority + "/")]
    public async Task Microsoft_personal_discovery_address_is_generated_from_consumers_authority(string authority)
    {
        await using var host = await Host.Start("https://api.travel.test", "https://travel.test", authority);
        Assert.AreEqual(Discovery, host.MetadataAddress);
    }

    [TestMethod]
    public void Microsoft_personal_configuration_requires_the_concrete_issuer_at_startup()
    {
        var environment = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" }).Environment;
        var validator = new TravelOptionsValidator(environment, new ConfigurationBuilder().Build());
        var options = new TravelOptions { BootstrapSecret = "synthetic-bootstrap-secret-for-test-only-0001" };
        options.Oidc = new() { Enabled = true, UiOrigin = options.AllowedOrigins[0], Providers = new(StringComparer.Ordinal)
        {
            ["microsoft"] = new() { Authority = Authority, Issuer = Issuer, ClientId = Client, ClientSecret = Secret,
                RedirectUri = options.AllowedOrigins[0] + CallbackPath }
        } };
        var provider = options.Oidc.Providers["microsoft"];
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        provider.Authority = Authority + "/";
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        provider.Authority = Authority;
        foreach (var invalid in new string?[] { null, "", Authority, "https://login.microsoftonline.com/{tenantid}/v2.0",
            "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000/v2.0", "https://login.live.com", Issuer + "/" })
        {
            provider.Issuer = invalid;
            var errors = validator.Validate(null, options).Failures!;
            Assert.IsTrue(errors.Any(error => error.Contains("exact Microsoft personal-account issuer", StringComparison.Ordinal)), invalid);
            Assert.IsFalse(errors.Any(error => error.Contains(Client, StringComparison.Ordinal) || error.Contains(Secret, StringComparison.Ordinal)));
        }
        provider.Issuer = Issuer;
        provider.Authority = "https://login.microsoftonline.com/common/v2.0";
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        provider.Issuer = "https://login.microsoftonline.com/{tenantid}/v2.0";
        Assert.IsTrue(validator.Validate(null, options).Failures!.Any(error => error.Contains("concrete Microsoft tenant issuer", StringComparison.Ordinal)));
        provider.Enabled = false;
        options.Oidc.Providers["broker"] = new() { Authority = "https://broker.travel.test", Issuer = "https://login.live.com",
            ClientId = Client, ClientSecret = Secret, RedirectUri = options.AllowedOrigins[0] + OidcService.ProviderCallback("broker") };
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        provider.Authority = Authority;
        provider.Issuer = null;
        options.Oidc.Providers["other"] = new() { Authority = "https://id.travel.test", ClientId = Client, ClientSecret = Secret,
            RedirectUri = options.AllowedOrigins[0] + OidcService.ProviderCallback("other") };
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
    }

    [TestMethod]
    public async Task Microsoft_cross_site_callback_cannot_link_without_the_same_origin_session()
    {
        await using var host = await Host.Start("https://api.travel.test", "https://travel.test");
        var owner = await host.Bootstrap();
        var member = await host.InvitedViewer(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link/microsoft", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        var callback = await host.Callback(start, query["state"].ToString());
        Host.Continuation(callback, "https://travel.test");
        Host.Pending(callback);
        Assert.IsFalse(callback.Headers.Contains("Set-Cookie") && callback.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)));
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual(0, identities.GetProperty("identities").GetArrayLength());
        var noSession = await host.Complete(callback);
        Assert.AreEqual(HttpStatusCode.Unauthorized, noSession.StatusCode);
        var noPending = await host.Complete(callback, member, cookies: []);
        Assert.AreEqual(HttpStatusCode.BadRequest, noPending.StatusCode);
        var noFlow = await host.Complete(callback, member, includeFlow: false);
        Assert.AreEqual(HttpStatusCode.BadRequest, noFlow.StatusCode);
        var another = await host.InvitedViewer(owner);
        var second = await host.Send("POST", "/api/v1/auth/oidc/link/microsoft", member);
        var secondQuery = QueryHelpers.ParseQuery(new Uri((await Host.Body(second)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(secondQuery["nonce"].ToString());
        var secondCallback = await host.Callback(second, secondQuery["state"].ToString());
        var wrong = await host.Complete(secondCallback, another);
        Assert.AreEqual(HttpStatusCode.Forbidden, wrong.StatusCode);
        identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual(0, identities.GetProperty("identities").GetArrayLength());
    }

    [TestMethod]
    public async Task Microsoft_concurrent_link_tabs_keep_their_own_subjects_and_completion_cookies()
    {
        await using var host = await Host.Start("https://api.travel.test", "https://travel.test");
        var owner = await host.Bootstrap();
        var member = await host.InvitedViewer(owner);
        var firstStart = await host.Send("POST", "/api/v1/auth/oidc/link/microsoft", member);
        var firstQuery = QueryHelpers.ParseQuery(new Uri((await Host.Body(firstStart)).GetProperty("url").GetString()!).Query);
        var secondStart = await host.Send("POST", "/api/v1/auth/oidc/link/microsoft", member);
        var secondQuery = QueryHelpers.ParseQuery(new Uri((await Host.Body(secondStart)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(firstQuery["nonce"].ToString(), subject: "synthetic-first-tab");
        var first = await host.Callback(firstStart, firstQuery["state"].ToString());
        host.Tokens.IdToken = host.Token(secondQuery["nonce"].ToString(), subject: "synthetic-second-tab");
        var second = await host.Callback(secondStart, secondQuery["state"].ToString());
        var firstFlow = Host.Continuation(first, "https://travel.test");
        var secondFlow = Host.Continuation(second, "https://travel.test");
        Assert.AreNotEqual(firstFlow, secondFlow);
        Assert.AreNotEqual(Host.Pending(first).Split(';')[0].Split('=')[0], Host.Pending(second).Split(';')[0].Split('=')[0]);

        var linked = await host.Complete(first, member, cookies: [first, second]);
        Assert.AreEqual(HttpStatusCode.OK, linked.StatusCode);
        Assert.AreEqual("linked", (await Host.Body(linked)).GetProperty("outcome").GetString());
        var deleted = linked.Headers.GetValues("Set-Cookie").ToArray();
        Assert.IsTrue(deleted.Any(cookie => cookie.StartsWith(PendingCookie + firstFlow + "=;", StringComparison.Ordinal)));
        Assert.IsFalse(deleted.Any(cookie => cookie.StartsWith(PendingCookie + secondFlow + "=", StringComparison.Ordinal)));
        var wrongCookie = await host.Complete(first, member, cookies: [second]);
        Assert.AreEqual(HttpStatusCode.BadRequest, wrongCookie.StatusCode);
        var conflict = await host.Complete(second, member, cookies: [second]);
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.AreEqual("conflict", (await Host.Body(conflict)).GetProperty("outcome").GetString());
        var signin = await host.Send("GET", "/api/v1/auth/oidc/signin/microsoft");
        var signinQuery = QueryHelpers.ParseQuery(signin.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(signinQuery["nonce"].ToString(), subject: "synthetic-first-tab");
        var signed = await host.Callback(signin, signinQuery["state"].ToString());
        Assert.AreEqual("https://travel.test/login?oidc=signed-in", signed.Headers.Location?.AbsoluteUri);
        var other = await host.Send("GET", "/api/v1/auth/oidc/signin/microsoft");
        var otherQuery = QueryHelpers.ParseQuery(other.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(otherQuery["nonce"].ToString(), subject: "synthetic-second-tab");
        var unlinked = await host.Callback(other, otherQuery["state"].ToString());
        Assert.AreEqual("https://travel.test/login?oidc=unlinked", unlinked.Headers.Location?.AbsoluteUri);
    }

    [TestMethod]
    public async Task Microsoft_completed_continuation_cannot_relink_after_unlink()
    {
        await using var host = await Host.Start("https://api.travel.test", "https://travel.test");
        var owner = await host.Bootstrap();
        var member = await host.InvitedViewer(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link/microsoft", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        var callback = await host.Callback(start, query["state"].ToString());
        Host.Continuation(callback, "https://travel.test");
        var linked = await host.Complete(callback, member);
        Assert.AreEqual(HttpStatusCode.OK, linked.StatusCode);
        var replay = await host.Complete(callback, member);
        Assert.AreEqual(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/microsoft", member)).StatusCode);
        var afterUnlink = await host.Complete(callback, member);
        Assert.AreEqual(HttpStatusCode.BadRequest, afterUnlink.StatusCode);
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual(0, identities.GetProperty("identities").GetArrayLength());
        var signin = await host.Send("GET", "/api/v1/auth/oidc/signin/microsoft");
        var signinQuery = QueryHelpers.ParseQuery(signin.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(signinQuery["nonce"].ToString());
        Assert.AreEqual("https://travel.test/login?oidc=unlinked", (await host.Callback(signin, signinQuery["state"].ToString())).Headers.Location?.AbsoluteUri);
    }

    [TestMethod]
    [DataRow("https://api.travel.test", "https://travel.test")]
    [DataRow("https://preview-api.travel.test", "https://preview.travel.test")]
    public async Task Microsoft_personal_registration_links_invited_viewer_and_preserves_roles(string api, string ui)
    {
        await using var host = await Host.Start(api, ui);
        var owner = await host.Bootstrap();
        var member = await host.InvitedViewer(owner);
        var availability = await Host.Body(await host.Send("GET", "/api/v1/auth/oidc"));
        Assert.IsTrue(availability.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("microsoft", availability.GetProperty("provider").GetString());
        var provider = availability.GetProperty("providers")[0];
        Assert.AreEqual("microsoft", provider.GetProperty("id").GetString());
        Assert.AreEqual("Microsoft / Hotmail", provider.GetProperty("name").GetString());

        var start = await host.Send("POST", "/api/v1/auth/oidc/link/microsoft", member);
        Assert.AreEqual(HttpStatusCode.OK, start.StatusCode);
        var challenge = new Uri((await Host.Body(start)).GetProperty("url").GetString()!);
        var query = QueryHelpers.ParseQuery(challenge.Query);
        Assert.AreEqual(AuthorizationEndpoint, challenge.GetLeftPart(UriPartial.Path));
        Assert.AreEqual(Client, query["client_id"].ToString());
        Assert.AreEqual(api + CallbackPath, query["redirect_uri"].ToString());
        Assert.AreEqual("code", query["response_type"].ToString());
        Assert.AreEqual("form_post", query["response_mode"].ToString());
        Assert.AreEqual("openid", query["scope"].ToString());
        Assert.AreEqual("S256", query["code_challenge_method"].ToString());
        Assert.AreEqual(43, query["code_challenge"].ToString().Length);
        Assert.IsFalse(string.IsNullOrWhiteSpace(query["nonce"].ToString()));
        Assert.IsFalse(string.IsNullOrWhiteSpace(query["state"].ToString()));
        Assert.IsFalse(challenge.Query.Contains(Secret, StringComparison.Ordinal));
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        var callback = await host.Callback(start, query["state"].ToString());
        var flow = Host.Continuation(callback, ui);
        Host.Pending(callback);
        var linked = await host.Complete(callback, member);
        Assert.AreEqual(HttpStatusCode.OK, linked.StatusCode);
        Assert.AreEqual("linked", (await Host.Body(linked)).GetProperty("outcome").GetString());
        Assert.IsTrue(linked.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(PendingCookie + flow + "=;", StringComparison.Ordinal)));
        Assert.AreEqual(HttpMethod.Post, host.Tokens.Method);
        Assert.AreEqual(TokenEndpoint, host.Tokens.Endpoint);
        Assert.IsNull(host.Tokens.Authorization);
        Assert.AreEqual("authorization_code", host.Tokens.Form!["grant_type"]);
        Assert.AreEqual(Client, host.Tokens.Form["client_id"]);
        Assert.AreEqual(Secret, host.Tokens.Form["client_secret"]);
        Assert.AreEqual(api + CallbackPath, host.Tokens.Form["redirect_uri"]);
        Assert.AreEqual(query["code_challenge"].ToString(), Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(host.Tokens.Form["code_verifier"]))).TrimEnd('=').Replace('+', '-').Replace('/', '_'));

        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual("microsoft", identities.GetProperty("identities")[0].GetProperty("provider").GetString());
        Assert.IsFalse(identities.GetRawText().Contains(Subject, StringComparison.Ordinal));
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{member.Trip}", member))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{member.Trip}/collaboration", member, new { title = "not allowed", revision = 1 })).StatusCode);

        var signin = await host.Send("GET", "/api/v1/auth/oidc/signin/microsoft");
        var signinQuery = QueryHelpers.ParseQuery(signin.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(signinQuery["nonce"].ToString());
        var signed = await host.Callback(signin, signinQuery["state"].ToString());
        Assert.AreEqual(ui + "/login?oidc=signed-in", signed.Headers.Location?.AbsoluteUri);
        var session = Host.Cookies(signed);
        var current = await Host.Body(await host.Send("GET", "/api/v1/auth/session", session));
        Assert.AreEqual(member.UserId, current.GetProperty("userId").GetString());
        Assert.AreNotEqual(member.Token, session.Token);
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{member.Trip}", session))).GetProperty("role").GetString());
        var other = await host.Create(owner);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{other}", session)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{member.Trip}/sessions/{current.GetProperty("sessionId").GetString()}/revoke", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", $"/api/v1/trips/{member.Trip}", session)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{member.Trip}", member)).StatusCode);
    }

    [TestMethod]
    public async Task Microsoft_personal_registration_rejects_wrong_issuer_audience_nonce_and_state()
    {
        await using var host = await Host.Start("https://api.travel.test", "https://travel.test");
        var owner = await host.Bootstrap();
        var member = await host.InvitedViewer(owner);
        foreach (var failure in new[] { "issuer", "tenant-template", "audience", "nonce", "state", "signature", "expiry" })
        {
            var calls = host.Tokens.Calls;
            var start = await host.Send("POST", "/api/v1/auth/oidc/link/microsoft", member);
            var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
            host.Tokens.IdToken = host.Token(failure == "nonce" ? "wrong" : query["nonce"].ToString(),
                issuer: failure == "issuer" ? "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000/v2.0" :
                    failure == "tenant-template" ? "https://login.microsoftonline.com/{tenantid}/v2.0" : Issuer,
                audience: failure == "audience" ? "wrong" : Client, wrongSignature: failure == "signature", expired: failure == "expiry");
            var result = await host.Callback(start, failure == "state" ? "wrong" : query["state"].ToString());
            Assert.AreEqual("https://travel.test/login?oidc=failed", result.Headers.Location?.AbsoluteUri, failure);
            Assert.IsFalse(result.Headers.Contains("Set-Cookie") && result.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)), failure);
            Assert.AreEqual(calls + (failure == "state" ? 0 : 1), host.Tokens.Calls, failure);
        }
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual(0, identities.GetProperty("identities").GetArrayLength());
    }

    [TestMethod]
    public async Task Microsoft_personal_registration_never_auto_links_email_or_reassigns_an_existing_subject()
    {
        await using var host = await Host.Start("https://api.travel.test", "https://travel.test");
        var owner = await host.Bootstrap();
        var member = await host.InvitedViewer(owner);
        var another = await host.InvitedViewer(owner);
        var unlinked = await host.Send("GET", "/api/v1/auth/oidc/signin/microsoft");
        var unlinkedQuery = QueryHelpers.ParseQuery(unlinked.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(unlinkedQuery["nonce"].ToString());
        var denied = await host.Callback(unlinked, unlinkedQuery["state"].ToString());
        Assert.AreEqual("https://travel.test/login?oidc=unlinked", denied.Headers.Location?.AbsoluteUri);
        Assert.IsFalse(denied.Headers.Contains("Set-Cookie") && denied.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)));

        var start = await host.Send("POST", "/api/v1/auth/oidc/link/microsoft", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        var callback = await host.Callback(start, query["state"].ToString());
        Host.Continuation(callback, "https://travel.test");
        var linked = await host.Complete(callback, member);
        Assert.AreEqual(HttpStatusCode.OK, linked.StatusCode);
        Assert.AreEqual("linked", (await Host.Body(linked)).GetProperty("outcome").GetString());
        var conflict = await host.Send("POST", "/api/v1/auth/oidc/link/microsoft", another);
        var conflictQuery = QueryHelpers.ParseQuery(new Uri((await Host.Body(conflict)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(conflictQuery["nonce"].ToString());
        var conflictCallback = await host.Callback(conflict, conflictQuery["state"].ToString());
        Host.Continuation(conflictCallback, "https://travel.test");
        var conflictCompletion = await host.Complete(conflictCallback, another);
        Assert.AreEqual(HttpStatusCode.Conflict, conflictCompletion.StatusCode);
        Assert.AreEqual("conflict", (await Host.Body(conflictCompletion)).GetProperty("outcome").GetString());
        var otherIdentities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", another));
        Assert.AreEqual(0, otherIdentities.GetProperty("identities").GetArrayLength());
        var distinct = await host.Send("GET", "/api/v1/auth/oidc/signin/microsoft");
        var distinctQuery = QueryHelpers.ParseQuery(distinct.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(distinctQuery["nonce"].ToString(), subject: "different-synthetic-subject");
        Assert.AreEqual("https://travel.test/login?oidc=unlinked", (await host.Callback(distinct, distinctQuery["state"].ToString())).Headers.Location?.AbsoluteUri);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/microsoft", member)).StatusCode);
        var after = await host.Send("GET", "/api/v1/auth/oidc/signin/microsoft");
        var afterQuery = QueryHelpers.ParseQuery(after.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(afterQuery["nonce"].ToString());
        Assert.AreEqual("https://travel.test/login?oidc=unlinked", (await host.Callback(after, afterQuery["state"].ToString())).Headers.Location?.AbsoluteUri);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{member.Trip}", member)).StatusCode);
    }

    private sealed class Host(WebApplication app, HttpClient client, TokenHandler tokens) : IAsyncDisposable
    {
        public TokenHandler Tokens { get; } = tokens;
        public string? MetadataAddress => app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(OidcRegistration.SchemeName("microsoft")).MetadataAddress;

        public static async Task<Host> Start(string api, string ui, string authority = Authority)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Travel.Api.Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
                ["Travel:AllowedOrigins:0"] = ui, ["Travel:Oidc:Enabled"] = "true", ["Travel:Oidc:UiOrigin"] = ui,
                ["Travel:Oidc:Providers:microsoft:DisplayName"] = "Microsoft / Hotmail",
                ["Travel:Oidc:Providers:microsoft:Authority"] = authority, ["Travel:Oidc:Providers:microsoft:Issuer"] = Issuer,
                ["Travel:Oidc:Providers:microsoft:ClientId"] = Client, ["Travel:Oidc:Providers:microsoft:ClientSecret"] = Secret,
                ["Travel:Oidc:Providers:microsoft:ClientAuthenticationMethod"] = "client_secret_post",
                ["Travel:Oidc:Providers:microsoft:RedirectUri"] = api + CallbackPath
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            var tokens = new TokenHandler();
            builder.Services.PostConfigure<OpenIdConnectOptions>(OidcRegistration.SchemeName("microsoft"), oidc =>
            {
                Assert.AreEqual(Discovery, oidc.MetadataAddress);
                oidc.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer, AuthorizationEndpoint = AuthorizationEndpoint, TokenEndpoint = TokenEndpoint, JwksUri = JwksUri };
                oidc.Configuration.SigningKeys.Add(new RsaSecurityKey(tokens.PublicKey) { KeyId = "synthetic" });
                oidc.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(oidc.Configuration);
                oidc.Backchannel = new HttpClient(tokens);
            });
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(new TestGateway());
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            var client = app.GetTestClient();
            client.BaseAddress = new Uri(api);
            return new Host(app, client, tokens);
        }

        public string Token(string nonce, string issuer = Issuer, string audience = Client, bool wrongSignature = false, bool expired = false, string subject = Subject)
        {
            var claims = new[]
            {
                new Claim("sub", subject), new Claim("nonce", nonce),
                new Claim("email", "synthetic@example.test"), new Claim("email_verified", "true"),
                new Claim("tid", "9188040d-6c67-4c5b-b112-36a304b66dad"),
                new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64)
            };
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience, claims, DateTime.UtcNow.AddMinutes(-5),
                DateTime.UtcNow.AddMinutes(expired ? -1 : 5),
                new SigningCredentials(new RsaSecurityKey(wrongSignature ? Tokens.OtherKey : Tokens.Key) { KeyId = "synthetic" }, SecurityAlgorithms.RsaSha256)));
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, bootstrap: true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            return SessionFrom(await Body(response), response);
        }

        public async Task<Session> InvitedViewer(Session owner)
        {
            var invite = await Body(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role = "viewer" }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", body: new { token = invite.GetProperty("token").GetString(), displayName = "Member" });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            return SessionFrom(await Body(response), response);
        }

        public async Task<string> Create(Session owner)
        {
            var response = await Send("POST", "/api/v1/trips", owner, new { title = "Other", slug = "other" });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            return (await Body(response)).GetProperty("id").GetString()!;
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
            request.Headers.Add("Origin", app.Services.GetRequiredService<IOptions<TravelOptions>>().Value.Oidc.UiOrigin);
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-bootstrap-secret-for-test-only-0001");
            return await client.SendAsync(request);
        }

        public async Task<HttpResponseMessage> Complete(HttpResponseMessage callback, Session? session = null, bool includeFlow = true, HttpResponseMessage[]? cookies = null)
        {
            var path = includeFlow ? QueryHelpers.AddQueryString(CompletePath, "flow", Flow(callback)) : CompletePath;
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            var headers = new List<string>();
            if (session is not null)
            {
                headers.Add($"{Http.SessionCookie}={session.Token}");
                headers.Add($"{Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            foreach (var source in cookies ?? [callback]) headers.Add(Pending(source).Split(';')[0]);
            if (headers.Count > 0) request.Headers.Add("Cookie", string.Join("; ", headers));
            request.Headers.Add("Origin", app.Services.GetRequiredService<IOptions<TravelOptions>>().Value.Oidc.UiOrigin);
            request.Headers.Add("Sec-Fetch-Site", "same-site");
            return await client.SendAsync(request);
        }

        public static string Flow(HttpResponseMessage callback)
        {
            var flow = QueryHelpers.ParseQuery(callback.Headers.Location!.Query)["flow"].ToString();
            Assert.MatchesRegex("^[A-Za-z0-9_-]{16,}$", flow);
            return flow;
        }

        public static string Continuation(HttpResponseMessage callback, string ui)
        {
            var location = callback.Headers.Location!;
            Assert.AreEqual(HttpStatusCode.Redirect, callback.StatusCode);
            Assert.AreEqual(ui + "/login", location.GetLeftPart(UriPartial.Path));
            var query = QueryHelpers.ParseQuery(location.Query);
            Assert.AreEqual("continue", query["oidc"].ToString());
            Assert.AreEqual("microsoft", query["provider"].ToString());
            return Flow(callback);
        }

        public static string Pending(HttpResponseMessage callback)
        {
            var name = PendingCookie + Flow(callback);
            var cookie = callback.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(name + "=", StringComparison.Ordinal));
            Assert.IsTrue(cookie.Split(';').Any(attribute => attribute.Trim().Equals("HttpOnly", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(cookie.Split(';').Any(attribute => attribute.Trim().Equals("SameSite=Strict", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(cookie.Split(';').Any(attribute => attribute.Trim().Equals("Secure", StringComparison.OrdinalIgnoreCase)));
            Assert.IsFalse(string.IsNullOrWhiteSpace(cookie.Split(';')[0][(name.Length + 1)..]));
            return cookie;
        }

        public async Task<HttpResponseMessage> Callback(HttpResponseMessage start, string state)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, CallbackPath);
            var cookies = start.Headers.GetValues("Set-Cookie")
                .Where(value => value.Split(';').Any(attribute => attribute.Trim().Equals("SameSite=None", StringComparison.OrdinalIgnoreCase)))
                .Select(value => value.Split(';')[0]).ToArray();
            Assert.IsNotEmpty(cookies);
            request.Headers.Add("Cookie", string.Join("; ", cookies));
            request.Headers.Add("Origin", Authority);
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["state"] = state, ["code"] = "synthetic-code" });
            return await client.SendAsync(request);
        }

        public static Session Cookies(HttpResponseMessage response)
        {
            var values = response.Headers.GetValues("Set-Cookie").ToArray();
            var session = values.Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            var csrf = values.Single(value => value.StartsWith(Http.CsrfCookie + "=", StringComparison.Ordinal));
            Assert.IsTrue(session.Split(';').Any(attribute => attribute.Trim().Equals("SameSite=Strict", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(csrf.Split(';').Any(attribute => attribute.Trim().Equals("SameSite=Strict", StringComparison.OrdinalIgnoreCase)));
            return new("", csrf.Split(';')[0].Split('=', 2)[1], session.Split(';')[0].Split('=', 2)[1], "");
        }

        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookies = Cookies(response);
            return new(body.GetProperty("userId").GetString()!, cookies.Csrf, cookies.Token, body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }

        public static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            Tokens.Dispose();
        }
    }

    private sealed record Session(string UserId, string Csrf, string Token, string Trip);

    private sealed class TokenHandler : HttpMessageHandler
    {
        private readonly RSA signing = RSA.Create(2048);
        private readonly RSA other = RSA.Create(2048);
        public RSAParameters Key => signing.ExportParameters(true);
        public RSAParameters PublicKey => signing.ExportParameters(false);
        public RSAParameters OtherKey => other.ExportParameters(true);
        public string? IdToken { get; set; }
        public int Calls { get; private set; }
        public Dictionary<string, string>? Form { get; private set; }
        public string? Authorization { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? Endpoint { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Method = request.Method;
            Endpoint = request.RequestUri?.AbsoluteUri;
            Assert.AreEqual(TokenEndpoint, Endpoint);
            Authorization = request.Headers.Authorization?.ToString();
            Form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken)).ToDictionary(item => item.Key, item => item.Value.ToString());
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id_token = IdToken, access_token = "synthetic-access", token_type = "Bearer", expires_in = 300 }) };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { signing.Dispose(); other.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
