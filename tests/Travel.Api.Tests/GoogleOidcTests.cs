using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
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
public sealed class GoogleOidcTests
{
    private const string Authority = "https://accounts.google.com";
    private const string Authorization = Authority + "/o/oauth2/v2/auth";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string Jwks = "https://www.googleapis.com/oauth2/v3/certs";
    private const string Client = "synthetic-google-client";
    private const string Secret = "synthetic-google-secret";
    private const string Origin = "https://travel.test";
    private const string Api = "https://api.travel.test";
    private const string CallbackPath = "/api/v1/auth/oidc/callback/google";
    private const string Subject = "100000000000000000001";

    [TestMethod]
    public void Google_configuration_requires_explicit_identity_scopes_and_leaves_other_providers_opt_in()
    {
        var environment = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" }).Environment;
        var validator = new TravelOptionsValidator(environment, new ConfigurationBuilder().Build());
        var options = new TravelOptions { BootstrapSecret = "synthetic-bootstrap-secret-for-test-only-0001", AllowedOrigins = [Origin] };
        var provider = new OidcProviderOptions { Authority = Authority, ClientId = Client, ClientSecret = Secret, RedirectUri = Api + CallbackPath };
        options.Oidc = new() { Enabled = true, UiOrigin = Origin, Providers = new(StringComparer.Ordinal) { ["google"] = provider } };

        string[] GoogleErrors() => validator.Validate(null, options).Failures?.Where(failure => failure.Contains("Google requires", StringComparison.Ordinal)).ToArray() ?? [];
        Assert.HasCount(1, GoogleErrors());
        provider.Scopes = ["openid"];
        Assert.HasCount(1, GoogleErrors());
        provider.Scopes = ["openid", "email"];
        Assert.IsEmpty(GoogleErrors());
        provider.Scopes = ["openid", "profile"];
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        provider.Scopes = ["openid", "email", "profile"];
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        provider.Scopes = ["openid", "Email"];
        Assert.HasCount(1, GoogleErrors());

        provider.Scopes = null;
        provider.Issuer = Authority;
        provider.Authority = "https://identity.travel.test";
        Assert.HasCount(1, GoogleErrors());
        provider.Issuer = null;
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        provider.Authority = "https://accounts.google.com.travel.test";
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        provider.Authority = Authority;
        options.Oidc.Providers.Remove("google");
        options.Oidc.Providers["gmail"] = provider;
        provider.RedirectUri = Api + OidcService.ProviderCallback("gmail");
        Assert.HasCount(1, GoogleErrors());
        options.Oidc.Providers.Remove("gmail");
        options.Oidc.Providers["google"] = provider;
        provider.RedirectUri = Api + CallbackPath;
        provider.Enabled = false;
        options.Oidc.Providers["other"] = new() { Authority = "https://identity.travel.test", ClientId = Client, ClientSecret = Secret,
            RedirectUri = Api + OidcService.ProviderCallback("other") };
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        options.Oidc.Providers.Remove("other");
        options.Oidc.Enabled = false;
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
    }

    [TestMethod]
    public async Task Google_profile_scope_is_supported_without_requesting_email()
    {
        await using var host = await Host.Start(["openid", "profile"]);
        var signin = await host.Send("GET", "/api/v1/auth/oidc/signin/google");
        Assert.AreEqual(HttpStatusCode.Redirect, signin.StatusCode);
        var query = QueryHelpers.ParseQuery(signin.Headers.Location!.Query);
        Assert.AreEqual("openid profile", query["scope"].ToString());
        Assert.AreEqual("S256", query["code_challenge_method"].ToString());
    }

    [TestMethod]
    public async Task Google_discovery_and_callback_link_invited_viewer_and_preserve_stable_subject()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.InviteViewer(owner);
        var availability = await Host.Json(await host.Send("GET", "/api/v1/auth/oidc"));
        Assert.IsTrue(availability.GetProperty("enabled").GetBoolean());
        var provider = Assert.ContainsSingle(availability.GetProperty("providers").EnumerateArray());
        Assert.AreEqual("google", provider.GetProperty("id").GetString());
        Assert.AreEqual("Google / Gmail", provider.GetProperty("name").GetString());

        var start = await host.Send("POST", "/api/v1/auth/oidc/link/google", member);
        Assert.AreEqual(HttpStatusCode.OK, start.StatusCode);
        var challenge = new Uri((await Host.Json(start)).GetProperty("url").GetString()!);
        var query = QueryHelpers.ParseQuery(challenge.Query);
        Assert.AreEqual(Authorization, challenge.GetLeftPart(UriPartial.Path));
        Assert.AreEqual("code", query["response_type"].ToString());
        Assert.AreEqual("form_post", query["response_mode"].ToString());
        Assert.AreEqual("S256", query["code_challenge_method"].ToString());
        Assert.AreEqual(43, query["code_challenge"].ToString().Length);
        Assert.IsFalse(string.IsNullOrEmpty(query["nonce"].ToString()));
        Assert.IsFalse(string.IsNullOrEmpty(query["state"].ToString()));
        Assert.AreEqual("openid email", query["scope"].ToString());
        Assert.AreEqual(Client, query["client_id"].ToString());
        Assert.AreEqual(Api + CallbackPath, query["redirect_uri"].ToString());

        host.Google.IdToken = host.Google.Token(query["nonce"].ToString(), Subject, "first@example.test");
        var callback = await host.Callback(start, query["state"].ToString());
        Assert.AreEqual("linked", await host.CompleteLink(callback, member), host.Google.LastFailure);
        Assert.IsEmpty((await Host.Json(await host.Send("GET", "/api/v1/auth/external-identities", owner))).GetProperty("identities").EnumerateArray());
        Assert.AreEqual(1, host.Google.DiscoveryCalls);
        Assert.AreEqual(1, host.Google.JwksCalls);
        Assert.AreEqual(1, host.Google.TokenCalls);
        Assert.AreEqual("authorization_code", host.Google.Form!["grant_type"]);
        Assert.AreEqual(Client, host.Google.Form["client_id"]);
        Assert.AreEqual(Secret, host.Google.Form["client_secret"]);
        Assert.AreEqual(Api + CallbackPath, host.Google.Form["redirect_uri"]);
        Assert.AreEqual("synthetic-code", host.Google.Form["code"]);
        Assert.AreEqual(query["code_challenge"].ToString(), Pkce(host.Google.Form["code_verifier"]));
        var identities = await Host.Json(await host.Send("GET", "/api/v1/auth/external-identities", member));
        var identity = Assert.ContainsSingle(identities.GetProperty("identities").EnumerateArray());
        Assert.AreEqual("google", identity.GetProperty("provider").GetString());
        Assert.IsFalse(identities.GetRawText().Contains(Subject, StringComparison.Ordinal));
        Assert.IsFalse(identities.GetRawText().Contains("first@example.test", StringComparison.Ordinal));
        Assert.AreEqual("viewer", (await Host.Json(await host.Send("GET", $"/api/v1/trips/{member.Trip}", member))).GetProperty("role").GetString());

        var signin = await host.Send("GET", "/api/v1/auth/oidc/signin/google");
        var signinQuery = QueryHelpers.ParseQuery(signin.Headers.Location!.Query);
        host.Google.IdToken = host.Google.Token(signinQuery["nonce"].ToString(), Subject, "changed@example.test");
        var signed = await host.Callback(signin, signinQuery["state"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=signed-in", signed.Headers.Location?.AbsoluteUri);
        var signedSession = Host.SessionFrom(await Host.Json(await host.Send("GET", "/api/v1/auth/session", Host.Cookies(signed))), signed);
        Assert.AreEqual(member.UserId, signedSession.UserId);
        Assert.AreNotEqual(member.Token, signedSession.Token);
        Assert.AreEqual("viewer", (await Host.Json(await host.Send("GET", $"/api/v1/trips/{member.Trip}", signedSession))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{member.Trip}/collaboration", signedSession, new { title = "not allowed", revision = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task Google_invalid_state_nonce_or_issuer_and_same_email_new_subject_never_sign_in()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.InviteViewer(owner);
        var link = await host.Send("POST", "/api/v1/auth/oidc/link/google", member);
        var linkQuery = QueryHelpers.ParseQuery(new Uri((await Host.Json(link)).GetProperty("url").GetString()!).Query);
        host.Google.IdToken = host.Google.Token(linkQuery["nonce"].ToString(), Subject, "shared@example.test");
        var callback = await host.Callback(link, linkQuery["state"].ToString());
        Assert.AreEqual("linked", await host.CompleteLink(callback, member), host.Google.LastFailure);
        var baseline = host.Google.TokenCalls;

        foreach (var failure in new[] { "state", "nonce", "issuer", "audience" })
        {
            var start = await host.Send("GET", "/api/v1/auth/oidc/signin/google");
            var query = QueryHelpers.ParseQuery(start.Headers.Location!.Query);
            host.Google.IdToken = host.Google.Token(failure == "nonce" ? "wrong" : query["nonce"].ToString(), Subject, "shared@example.test",
                failure == "issuer" ? "accounts.google.com" : Authority, failure == "audience" ? "wrong" : Client);
            var result = await host.Callback(start, failure == "state" ? "wrong" : query["state"].ToString());
            Assert.AreEqual(Origin + "/login?oidc=failed", result.Headers.Location?.AbsoluteUri, failure);
            Assert.IsFalse(Host.HasSessionCookie(result), failure);
        }
        Assert.AreEqual(baseline + 3, host.Google.TokenCalls);

        var unlinked = await host.Send("GET", "/api/v1/auth/oidc/signin/google");
        var unlinkedQuery = QueryHelpers.ParseQuery(unlinked.Headers.Location!.Query);
        host.Google.IdToken = host.Google.Token(unlinkedQuery["nonce"].ToString(), "100000000000000000002", "shared@example.test");
        var denied = await host.Callback(unlinked, unlinkedQuery["state"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=unlinked", denied.Headers.Location?.AbsoluteUri);
        Assert.IsFalse(Host.HasSessionCookie(denied));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", "/api/v1/auth/session")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/google", member)).StatusCode);
        Assert.AreEqual("viewer", (await Host.Json(await host.Send("GET", $"/api/v1/trips/{member.Trip}", member))).GetProperty("role").GetString());
        var afterUnlink = await host.Send("GET", "/api/v1/auth/oidc/signin/google");
        var afterQuery = QueryHelpers.ParseQuery(afterUnlink.Headers.Location!.Query);
        host.Google.IdToken = host.Google.Token(afterQuery["nonce"].ToString(), Subject, "shared@example.test");
        var afterDenied = await host.Callback(afterUnlink, afterQuery["state"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=unlinked", afterDenied.Headers.Location?.AbsoluteUri);
        Assert.IsFalse(Host.HasSessionCookie(afterDenied));
    }

    [TestMethod]
    public async Task Google_cross_site_callback_omits_strict_travel_session_and_keeps_oidc_cookies()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.InviteViewer(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link/google", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Json(start)).GetProperty("url").GetString()!).Query);
        host.Google.IdToken = host.Google.Token(query["nonce"].ToString(), Subject, "browser@example.test");
        var result = await host.Callback(start, query["state"].ToString());
        Host.Continuation(result);
        var identities = await Host.Json(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.IsEmpty(identities.GetProperty("identities").EnumerateArray());
        Assert.AreEqual(1, host.Google.TokenCalls);
        Assert.AreEqual("viewer", (await Host.Json(await host.Send("GET", $"/api/v1/trips/{member.Trip}", member))).GetProperty("role").GetString());
        Assert.IsFalse(Host.HasSessionCookie(result));
    }

    [TestMethod]
    public async Task Google_link_continuation_rejects_another_invited_session_without_reassigning_identity()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.InviteViewer(owner);
        var another = await host.InviteViewer(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link/google", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Json(start)).GetProperty("url").GetString()!).Query);
        host.Google.IdToken = host.Google.Token(query["nonce"].ToString(), Subject, "browser@example.test");
        var callback = await host.Callback(start, query["state"].ToString());
        Host.Continuation(callback);
        var wrong = await host.Complete(callback, another);
        Assert.AreEqual(HttpStatusCode.Forbidden, wrong.StatusCode);
        var memberIdentities = await Host.Json(await host.Send("GET", "/api/v1/auth/external-identities", member));
        var anotherIdentities = await Host.Json(await host.Send("GET", "/api/v1/auth/external-identities", another));
        Assert.IsEmpty(memberIdentities.GetProperty("identities").EnumerateArray());
        Assert.IsEmpty(anotherIdentities.GetProperty("identities").EnumerateArray());
    }

    [TestMethod]
    public async Task Google_link_continuation_returns_conflict_for_subject_linked_to_another_invited_account()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.InviteViewer(owner);
        var another = await host.InviteViewer(owner);
        var first = await host.Send("POST", "/api/v1/auth/oidc/link/google", member);
        var firstQuery = QueryHelpers.ParseQuery(new Uri((await Host.Json(first)).GetProperty("url").GetString()!).Query);
        host.Google.IdToken = host.Google.Token(firstQuery["nonce"].ToString(), Subject, "shared@example.test");
        var firstCallback = await host.Callback(first, firstQuery["state"].ToString());
        Assert.AreEqual("linked", await host.CompleteLink(firstCallback, member));

        var second = await host.Send("POST", "/api/v1/auth/oidc/link/google", another);
        var secondQuery = QueryHelpers.ParseQuery(new Uri((await Host.Json(second)).GetProperty("url").GetString()!).Query);
        host.Google.IdToken = host.Google.Token(secondQuery["nonce"].ToString(), Subject, "shared@example.test");
        var secondCallback = await host.Callback(second, secondQuery["state"].ToString());
        Assert.AreEqual("conflict", await host.CompleteLink(secondCallback, another, HttpStatusCode.Conflict));
        var memberIdentities = await Host.Json(await host.Send("GET", "/api/v1/auth/external-identities", member));
        var anotherIdentities = await Host.Json(await host.Send("GET", "/api/v1/auth/external-identities", another));
        Assert.AreEqual("google", Assert.ContainsSingle(memberIdentities.GetProperty("identities").EnumerateArray()).GetProperty("provider").GetString());
        Assert.IsEmpty(anotherIdentities.GetProperty("identities").EnumerateArray());
        Assert.AreEqual("viewer", (await Host.Json(await host.Send("GET", $"/api/v1/trips/{another.Trip}", another))).GetProperty("role").GetString());
    }

    [TestMethod]
    public async Task Google_link_continuation_requires_flow_and_keeps_two_tabs_independent()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.InviteViewer(owner);
        var first = await host.Send("POST", "/api/v1/auth/oidc/link/google", member);
        var firstQuery = QueryHelpers.ParseQuery(new Uri((await Host.Json(first)).GetProperty("url").GetString()!).Query);
        var second = await host.Send("POST", "/api/v1/auth/oidc/link/google", member);
        var secondQuery = QueryHelpers.ParseQuery(new Uri((await Host.Json(second)).GetProperty("url").GetString()!).Query);
        host.Google.IdToken = host.Google.Token(firstQuery["nonce"].ToString(), Subject, "first@example.test");
        var firstCallback = await host.Callback(first, firstQuery["state"].ToString());
        host.Google.IdToken = host.Google.Token(secondQuery["nonce"].ToString(), Subject, "second@example.test");
        var secondCallback = await host.Callback(second, secondQuery["state"].ToString());
        var firstContinuation = Host.Continuation(firstCallback);
        var secondContinuation = Host.Continuation(secondCallback);
        Assert.AreNotEqual(firstContinuation.Flow, secondContinuation.Flow);
        Assert.AreNotEqual(firstContinuation.Cookie.Split('=')[0], secondContinuation.Cookie.Split('=')[0]);

        var missing = await host.Complete(firstCallback, member, includeFlow: false);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        var identities = await Host.Json(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.IsEmpty(identities.GetProperty("identities").EnumerateArray());
        Assert.AreEqual("linked", await host.CompleteLink(secondCallback, member));
        Assert.AreEqual("linked", await host.CompleteLink(firstCallback, member));
        identities = await Host.Json(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual("google", Assert.ContainsSingle(identities.GetProperty("identities").EnumerateArray()).GetProperty("provider").GetString());
    }

    private static string Pkce(string verifier) => Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class Host(WebApplication app, GoogleFixture google) : IAsyncDisposable
    {
        private readonly HttpClient client = CreateClient(app);
        public GoogleFixture Google { get; } = google;

        private static HttpClient CreateClient(WebApplication app)
        {
            var client = app.GetTestClient();
            client.BaseAddress = new Uri(Api);
            return client;
        }

        public static async Task<Host> Start(string[]? scopes = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Travel.Api.Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            var prefix = "Travel:Oidc:Providers:google:";
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001", ["Travel:AllowedOrigins:0"] = Origin,
                ["Travel:Oidc:Enabled"] = "true", ["Travel:Oidc:UiOrigin"] = Origin,
                [prefix + "Authority"] = Authority, [prefix + "Issuer"] = Authority, [prefix + "DisplayName"] = "Google / Gmail",
                [prefix + "ClientId"] = Client, [prefix + "ClientSecret"] = Secret, [prefix + "RedirectUri"] = Api + CallbackPath,
                [prefix + "ClientAuthenticationMethod"] = "client_secret_post"
            });
            var selected = scopes ?? ["openid", "email"];
            for (var index = 0; index < selected.Length; index++)
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [prefix + "Scopes:" + index] = selected[index] });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            var google = new GoogleFixture();
            builder.Services.PostConfigure<OpenIdConnectOptions>(OidcRegistration.SchemeName("google"), oidc =>
            {
                oidc.Backchannel = new HttpClient(google);
                oidc.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(Authority + "/.well-known/openid-configuration",
                    new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever(oidc.Backchannel));
                var failure = oidc.Events.OnRemoteFailure;
                oidc.Events.OnRemoteFailure = context =>
                {
                    google.LastFailure = context.Failure?.ToString();
                    return failure(context);
                };
                var authentication = oidc.Events.OnAuthenticationFailed;
                oidc.Events.OnAuthenticationFailed = context =>
                {
                    google.LastFailure = context.Exception?.ToString();
                    return authentication(context);
                };
            });
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(new TestGateway());
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, google);
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, bootstrap: true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            return SessionFrom(await Json(response), response);
        }

        public async Task<Session> InviteViewer(Session owner)
        {
            var invite = await Json(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role = "viewer" }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", body: new { token = invite.GetProperty("token").GetString(), displayName = "Member" });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            return SessionFrom(await Json(response), response) with { Trip = owner.Trip };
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

        public async Task<HttpResponseMessage> Callback(HttpResponseMessage start, string state)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, CallbackPath);
            var cookies = start.Headers.GetValues("Set-Cookie").Where(value => value.Split(';').Any(part =>
                part.Trim().Equals("samesite=none", StringComparison.OrdinalIgnoreCase))).Select(value => value.Split(';')[0]).ToArray();
            Assert.IsTrue(cookies.Any(cookie => cookie.StartsWith(".Travel.Oidc.Correlation.", StringComparison.Ordinal)));
            Assert.IsTrue(cookies.Any(cookie => cookie.StartsWith(".Travel.Oidc.Nonce.", StringComparison.Ordinal)));
            Assert.IsFalse(cookies.Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)));
            Assert.IsFalse(cookies.Any(cookie => cookie.StartsWith(Http.CsrfCookie + "=", StringComparison.Ordinal)));
            request.Headers.Add("Cookie", string.Join("; ", cookies));
            request.Headers.Add("Origin", Authority);
            request.Headers.Add("Sec-Fetch-Site", "cross-site");
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["state"] = state, ["code"] = "synthetic-code" });
            return await client.SendAsync(request);
        }

        public static (string Flow, string Cookie) Continuation(HttpResponseMessage callback)
        {
            Assert.AreEqual(HttpStatusCode.Redirect, callback.StatusCode);
            Assert.AreEqual(Origin + "/login", callback.Headers.Location?.GetLeftPart(UriPartial.Path));
            var query = QueryHelpers.ParseQuery(callback.Headers.Location!.Query);
            Assert.AreEqual("continue", query["oidc"].ToString());
            Assert.AreEqual("google", query["provider"].ToString());
            Assert.IsTrue(query.TryGetValue("flow", out var flowValue), "The continuation must identify its own flow.");
            var flow = flowValue.ToString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(flow));
            var cookie = callback.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(CookieName(flow) + "=", StringComparison.Ordinal));
            var attributes = cookie.Split(';').Select(value => value.Trim()).ToArray();
            Assert.IsTrue(attributes.Any(value => value.Equals("httponly", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(attributes.Any(value => value.Equals("samesite=strict", StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(attributes.Any(value => value.Equals("secure", StringComparison.OrdinalIgnoreCase)));
            return (flow, attributes[0]);
        }

        private static string CookieName(string flow) => ".Travel.Oidc.Link.google." + flow;

        public async Task<HttpResponseMessage> Complete(HttpResponseMessage callback, Session session, bool includeFlow = true)
        {
            var continuation = Continuation(callback);
            var path = "/api/v1/auth/oidc/complete/google" + (includeFlow ? "?flow=" + Uri.EscapeDataString(continuation.Flow) : "");
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}; {continuation.Cookie}");
            request.Headers.Add(Http.CsrfHeader, session.Csrf);
            request.Headers.Add("Origin", Origin);
            request.Headers.Add("Sec-Fetch-Site", "same-site");
            return await client.SendAsync(request);
        }

        public async Task<string?> CompleteLink(HttpResponseMessage callback, Session session, HttpStatusCode status = HttpStatusCode.OK)
        {
            var completed = await Complete(callback, session);
            Assert.AreEqual(status, completed.StatusCode, await completed.Content.ReadAsStringAsync());
            var name = CookieName(Continuation(callback).Flow);
            var cookie = completed.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(name + "=", StringComparison.Ordinal));
            Assert.StartsWith(name + "=;", cookie);
            return (await Json(completed)).GetProperty("outcome").GetString();
        }

        public static bool HasSessionCookie(HttpResponseMessage response) => response.Headers.TryGetValues("Set-Cookie", out var cookies) &&
            cookies.Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
        public static Session Cookies(HttpResponseMessage response) =>
            new("", Cookie(response, Http.CsrfCookie), Cookie(response, Http.SessionCookie), "");
        private static string Cookie(HttpResponseMessage response, string name)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(name + "=", StringComparison.Ordinal)).Split(';');
            Assert.IsTrue(cookie.Skip(1).Any(value => value.Trim().Equals("samesite=strict", StringComparison.OrdinalIgnoreCase)), name);
            if (name == Http.SessionCookie)
                Assert.IsTrue(cookie.Skip(1).Any(value => value.Trim().Equals("httponly", StringComparison.OrdinalIgnoreCase)));
            return cookie[0].Split('=', 2)[1];
        }
        public static Session SessionFrom(System.Text.Json.JsonElement body, HttpResponseMessage response) =>
            Cookies(response) with { UserId = body.GetProperty("userId").GetString()!, Trip = body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "" };
        public static async Task<System.Text.Json.JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    private sealed record Session(string UserId, string Csrf, string Token, string Trip);

    private sealed class GoogleFixture : HttpMessageHandler
    {
        private readonly RSA signing = RSA.Create(2048);
        public string? IdToken { get; set; }
        public int DiscoveryCalls { get; private set; }
        public int JwksCalls { get; private set; }
        public int TokenCalls { get; private set; }
        public Dictionary<string, string>? Form { get; private set; }
        public string? LastFailure { get; set; }

        public string Token(string nonce, string subject, string email, string issuer = Authority, string audience = Client)
        {
            var claims = new[]
            {
                new Claim("sub", subject), new Claim("nonce", nonce), new Claim("email", email), new Claim("email_verified", "true", ClaimValueTypes.Boolean),
                new Claim("at_hash", Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes("synthetic-google-access"))[..16])),
                new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64)
            };
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience, claims, DateTime.UtcNow.AddMinutes(-5),
                DateTime.UtcNow.AddMinutes(5), new SigningCredentials(new RsaSecurityKey(signing) { KeyId = "synthetic-google-key" }, SecurityAlgorithms.RsaSha256)));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (request.Method == HttpMethod.Get && uri == Authority + "/.well-known/openid-configuration")
            {
                DiscoveryCalls++;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                {
                    issuer = Authority, authorization_endpoint = Authorization, token_endpoint = TokenEndpoint, jwks_uri = Jwks,
                    response_types_supported = new[] { "code", "token", "id_token", "code token", "code id_token", "token id_token", "code token id_token", "none" },
                    response_modes_supported = new[] { "query", "fragment", "form_post" }, subject_types_supported = new[] { "public" },
                    id_token_signing_alg_values_supported = new[] { "RS256" }, token_endpoint_auth_methods_supported = new[] { "client_secret_post", "client_secret_basic" },
                    scopes_supported = new[] { "openid", "email", "profile" }, code_challenge_methods_supported = new[] { "plain", "S256" },
                    authorization_response_iss_parameter_supported = true
                }) };
            }
            if (request.Method == HttpMethod.Get && uri == Jwks)
            {
                JwksCalls++;
                var key = signing.ExportParameters(false);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                {
                    keys = new[] { new { kty = "RSA", use = "sig", kid = "synthetic-google-key", alg = "RS256", n = Base64UrlEncoder.Encode(key.Modulus), e = Base64UrlEncoder.Encode(key.Exponent) } }
                }) };
            }
            if (request.Method == HttpMethod.Post && uri == TokenEndpoint)
            {
                TokenCalls++;
                Form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken)).ToDictionary(item => item.Key, item => item.Value.ToString());
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id_token = IdToken, access_token = "synthetic-google-access", token_type = "Bearer", expires_in = 300 }) };
            }
            Assert.Fail("Unexpected synthetic Google request: " + request.Method + " " + uri);
            return new(HttpStatusCode.NotFound);
        }

        protected override void Dispose(bool disposing) { if (disposing) signing.Dispose(); base.Dispose(disposing); }
    }
}
