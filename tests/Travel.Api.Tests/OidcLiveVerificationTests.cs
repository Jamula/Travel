using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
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
public sealed class OidcLiveVerificationTests
{
    private const string Origin = "https://travel.test";
    private const string Api = Origin;
    private const string Subject = "fixture-shared-subject";

    [TestMethod]
    public async Task Two_provider_links_preserve_invited_roles_and_revoke_independently()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner, "editor");
        var otherTrip = await host.CreateTrip(owner);
        var providers = new[] { "google", "microsoft" };

        var availability = await host.Send("GET", "/api/v1/auth/oidc");
        CollectionAssert.AreEqual(providers, (await Host.Body(availability)).GetProperty("providers").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()).ToArray());
        foreach (var provider in providers)
        {
            var link = await host.StartFlow(provider, true, member);
            Assert.AreEqual(Api + OidcService.ProviderCallback(provider), link.Query["redirect_uri"].ToString());
            Assert.AreEqual("code", link.Query["response_type"].ToString());
            Assert.AreEqual("S256", link.Query["code_challenge_method"].ToString());
            Assert.IsFalse(string.IsNullOrWhiteSpace(link.Query["nonce"].ToString()));
            Assert.AreEqual("linked", await host.Complete(link, provider, Subject));
            await host.Role(member, owner.Trip, "editor");
            var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
            Assert.IsFalse(identities.GetRawText().Contains(Subject, StringComparison.Ordinal));
        }

        var google = await host.SignIn("google", Subject);
        var microsoft = await host.SignIn("microsoft", Subject);
        foreach (var session in new[] { google, microsoft })
        {
            Assert.AreEqual(member.UserId, session.UserId);
            Assert.AreNotEqual(member.Token, session.Token);
            await host.Role(session, owner.Trip, "editor");
            Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/trips/" + otherTrip, session)).StatusCode);
        }
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", google,
            new { title = "Synthetic edit", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{member.UserId}", owner,
            new { role = "viewer" })).StatusCode);
        foreach (var session in new[] { member, google, microsoft })
        {
            await host.Role(session, owner.Trip, "viewer");
            Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", session,
                new { title = "Not allowed", revision = 2 })).StatusCode);
        }

        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", "/api/v1/auth/logout", google)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", "/api/v1/trips/" + owner.Trip, google)).StatusCode);
        await host.Role(microsoft, owner.Trip, "viewer");
        var replacement = await host.SignIn("google", Subject);
        Assert.AreEqual(member.UserId, replacement.UserId);
        Assert.AreNotEqual(google.Token, replacement.Token);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/google", member)).StatusCode);
        await host.Unlinked("google", Subject);
        await host.Role(await host.SignIn("microsoft", Subject), owner.Trip, "viewer");
        await host.Role(member, owner.Trip, "viewer");
        await host.Role(replacement, owner.Trip, "viewer");
        var relink = await host.StartFlow("google", true, member);
        Assert.AreEqual("linked", await host.Complete(relink, "google", Subject));
        await host.Role(await host.SignIn("google", Subject), owner.Trip, "viewer");

        var current = await Host.Body(await host.Send("GET", "/api/v1/auth/session", microsoft));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/sessions/{current.GetProperty("sessionId").GetString()}/revoke", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", "/api/v1/trips/" + owner.Trip, microsoft)).StatusCode);
        await host.Role(member, owner.Trip, "viewer");
        await host.Role(replacement, owner.Trip, "viewer");
        var next = await host.SignIn("microsoft", Subject);
        Assert.AreEqual(member.UserId, next.UserId);
        await host.Role(next, owner.Trip, "viewer");

        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{member.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/trips/" + owner.Trip, member)).StatusCode);
        var afterRemoval = await host.SignIn("microsoft", Subject);
        Assert.AreEqual(member.UserId, afterRemoval.UserId);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/trips/" + owner.Trip, afterRemoval)).StatusCode);
        await host.Add(owner, member, "viewer");
        await host.Role(await host.SignIn("microsoft", Subject), owner.Trip, "viewer");

        foreach (var provider in providers)
        {
            Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/" + provider, member)).StatusCode);
            await host.Unlinked(provider, Subject);
            await host.Unlinked(provider, "fixture-unlinked-subject");
        }
        var finalIdentities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual(0, finalIdentities.GetProperty("identities").GetArrayLength());
        await host.Role(member, owner.Trip, "viewer");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", "/api/v1/trips/" + owner.Trip)).StatusCode);
    }

    [TestMethod]
    public async Task Callback_from_another_provider_cannot_complete_a_link()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner, "viewer");
        var google = await host.StartFlow("google", true, member);
        Assert.AreEqual("failed", await host.Complete(google, "microsoft", Subject));
        Assert.AreEqual(0, host.TokenCalls);
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual(0, identities.GetProperty("identities").GetArrayLength());
        await host.Unlinked("google", Subject);
        await host.Unlinked("microsoft", Subject);
        await host.Role(member, owner.Trip, "viewer");
    }

    [TestMethod]
    public async Task Invalid_callbacks_fail_without_reflecting_input_or_redeeming_tokens()
    {
        await using var host = await Host.Start();
        foreach (var path in new[] { "/api/v1/auth/oidc/callback", OidcService.ProviderCallback("unknown"), OidcService.ProviderCallback("disabled"),
            OidcService.ProviderCallback("google") })
        {
            foreach (var method in new[] { "GET", "POST" })
            {
                var response = await host.Send(method, path + "?state=synthetic-private-state&code=synthetic-private-code",
                    body: method == "POST" ? new { error = "synthetic-private-error" } : null);
                Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, path);
                Assert.AreEqual(Origin + "/login?oidc=failed", response.Headers.Location?.AbsoluteUri);
                Assert.IsFalse(response.Headers.Contains("Set-Cookie"));
                Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("synthetic", StringComparison.Ordinal));
            }
        }
        Assert.AreEqual(0, host.TokenCalls);
        var availability = await Host.Body(await host.Send("GET", "/api/v1/auth/oidc"));
        CollectionAssert.AreEqual(new[] { "google", "microsoft" }, availability.GetProperty("providers").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()).ToArray());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/auth/oidc/signin/disabled")).StatusCode);
    }

    [TestMethod]
    public async Task A_browser_cannot_replay_a_consumed_signin_callback_after_correlation_is_cleared()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner, "viewer");
        var link = await host.StartFlow("google", true, member);
        Assert.AreEqual("linked", await host.Complete(link, "google", Subject));
        var signin = await host.StartFlow("google", false);
        var callback = await host.Callback(signin, "google", Subject);
        Assert.AreEqual(Origin + "/login?oidc=signed-in", callback.Headers.Location?.AbsoluteUri);
        var calls = host.TokenCalls;
        var cookies = callback.Headers.GetValues("Set-Cookie").ToArray();
        var correlation = signin.Response.Headers.GetValues("Set-Cookie").Single(cookie => cookie.StartsWith(".Travel.Oidc.Correlation.google.", StringComparison.Ordinal));
        var correlationName = correlation.Split('=')[0];
        Assert.IsTrue(cookies.Any(cookie => cookie.StartsWith(correlationName + "=;", StringComparison.Ordinal)));
        Assert.IsFalse(cookies.Any(cookie => cookie.StartsWith(correlationName + "=", StringComparison.Ordinal) &&
            !cookie.StartsWith(correlationName + "=;", StringComparison.Ordinal)));
        var nonce = signin.Response.Headers.GetValues("Set-Cookie").Single(cookie => cookie.StartsWith(".Travel.Oidc.Nonce.google.", StringComparison.Ordinal));
        var nonceName = nonce.Split('=')[0];
        Assert.IsTrue(cookies.Any(cookie => cookie.StartsWith(nonceName + "=;", StringComparison.Ordinal)));
        var replay = await host.Callback(signin, "google", Subject, cookies: [nonce]);
        Assert.AreEqual(Origin + "/login?oidc=failed", replay.Headers.Location?.AbsoluteUri);
        Assert.IsFalse(Host.HasSessionCookie(replay));
        Assert.AreEqual(calls, host.TokenCalls);
    }

    [TestMethod]
    public async Task Invalid_callbacks_for_each_provider_never_link_or_issue_sessions()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner, "viewer");
        var providers = new[] { "google", "microsoft" };
        foreach (var provider in providers)
            Assert.AreEqual("linked", await host.Complete(await host.StartFlow(provider, true, member), provider, Subject));

        foreach (var provider in providers)
        {
            foreach (var failure in new[] { "state", "correlation", "denied" })
            {
                foreach (var link in new[] { true, false })
                {
                    var calls = host.TokenCalls;
                    var flow = await host.StartFlow(provider, link, link ? member : null);
                    var callback = await host.Callback(flow, provider, link ? "fixture-invalid-subject" : Subject, failure);
                    Assert.AreEqual(Origin + "/login?oidc=failed", callback.Headers.Location?.AbsoluteUri, provider + ":" + failure);
                    Assert.IsFalse(Host.HasSessionCookie(callback), provider + ":" + failure);
                    Assert.AreEqual(calls, host.TokenCalls, provider + ":" + failure);
                }
            }
            var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
            CollectionAssert.AreEqual(providers, identities.GetProperty("identities").EnumerateArray()
                .Select(item => item.GetProperty("provider").GetString()).ToArray());
            Assert.IsFalse(identities.GetRawText().Contains(Subject, StringComparison.Ordinal));
            await host.Role(member, owner.Trip, "viewer");
        }
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", "/api/v1/trips/" + owner.Trip)).StatusCode);
    }

    [TestMethod]
    public async Task Consumed_callbacks_for_each_provider_cannot_replay_from_copied_cookies()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner, "viewer");
        foreach (var provider in new[] { "google", "microsoft" })
        {
            var link = await host.StartFlow(provider, true, member);
            Assert.AreEqual("linked", await host.Complete(link, provider, Subject));
            var linkCalls = host.TokenCalls;
            var repeatedLink = await host.Callback(link, provider, Subject);
            Assert.AreEqual(Origin + "/login?oidc=failed", repeatedLink.Headers.Location?.AbsoluteUri);
            Assert.IsFalse(Host.HasSessionCookie(repeatedLink));
            Assert.AreEqual(linkCalls + 1, host.TokenCalls);
            var linkWithoutCookies = await host.Callback(link, provider, Subject, "correlation");
            Assert.AreEqual(Origin + "/login?oidc=failed", linkWithoutCookies.Headers.Location?.AbsoluteUri);
            Assert.AreEqual(linkCalls + 1, host.TokenCalls);
            await host.Role(member, owner.Trip, "viewer");

            var signin = await host.StartFlow(provider, false);
            Assert.AreEqual("signed-in", await host.Complete(signin, provider, Subject));
            Assert.AreEqual(member.UserId, signin.Session!.UserId);
            var signinCalls = host.TokenCalls;
            var repeatedSignin = await host.Callback(signin, provider, Subject);
            Assert.AreEqual(Origin + "/login?oidc=failed", repeatedSignin.Headers.Location?.AbsoluteUri);
            Assert.IsFalse(Host.HasSessionCookie(repeatedSignin));
            Assert.AreEqual(signinCalls + 1, host.TokenCalls);
            var signinWithoutCookies = await host.Callback(signin, provider, Subject, "correlation");
            Assert.AreEqual(Origin + "/login?oidc=failed", signinWithoutCookies.Headers.Location?.AbsoluteUri);
            Assert.AreEqual(signinCalls + 1, host.TokenCalls);
            await host.Role(signin.Session, owner.Trip, "viewer");
        }
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        CollectionAssert.AreEqual(new[] { "google", "microsoft" }, identities.GetProperty("identities").EnumerateArray()
            .Select(item => item.GetProperty("provider").GetString()).ToArray());
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", "/api/v1/trips/" + owner.Trip)).StatusCode);
    }

    [TestMethod]
    [DataRow("google")]
    [DataRow("microsoft")]
    public async Task Revoking_the_initiating_session_invalidates_cross_site_link_completion(string provider)
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner, "viewer");
        var other = provider == "google" ? "microsoft" : "google";
        Assert.AreEqual("linked", await host.Complete(await host.StartFlow(other, true, member), other, Subject));
        var independent = await host.SignIn(other, Subject);
        Assert.AreEqual(member.UserId, independent.UserId);
        Assert.AreNotEqual(member.Token, independent.Token);
        var flow = await host.StartFlow(provider, true, member);
        var callback = await host.Callback(flow, provider, Subject);
        var session = await Host.Body(await host.Send("GET", "/api/v1/auth/session", member));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST",
            $"/api/v1/trips/{owner.Trip}/sessions/{session.GetProperty("sessionId").GetString()}/revoke", owner)).StatusCode);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Finish(callback, provider, member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Finish(callback, provider, independent)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", "/api/v1/trips/" + owner.Trip, member)).StatusCode);
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", independent));
        CollectionAssert.AreEqual(new[] { other }, identities.GetProperty("identities").EnumerateArray()
            .Select(item => item.GetProperty("provider").GetString()).ToArray());
        await host.Unlinked(provider, Subject);
        await host.Role(await host.SignIn(other, Subject), owner.Trip, "viewer");
        Assert.AreEqual("linked", await host.Complete(await host.StartFlow(provider, true, independent), provider, Subject));
        await host.Role(await host.SignIn(provider, Subject), owner.Trip, "viewer");
    }

    [TestMethod]
    public async Task Subjects_are_stable_per_provider_and_cannot_be_reassigned_to_another_invited_account()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var first = await host.Invite(owner, "viewer");
        var second = await host.Invite(owner, "viewer");
        var google = await host.StartFlow("google", true, first);
        Assert.AreEqual("linked", await host.Complete(google, "google", Subject));
        var microsoft = await host.StartFlow("microsoft", true, second);
        Assert.AreEqual("linked", await host.Complete(microsoft, "microsoft", Subject));

        var reassigned = await host.StartFlow("google", true, second);
        Assert.AreEqual("conflict", await host.Complete(reassigned, "google", Subject));
        var replaced = await host.StartFlow("google", true, first);
        Assert.AreEqual("conflict", await host.Complete(replaced, "google", "fixture-different-subject"));
        await host.Unlinked("google", "fixture-different-subject");

        Assert.AreEqual(first.UserId, (await host.SignIn("google", Subject)).UserId);
        Assert.AreEqual(second.UserId, (await host.SignIn("microsoft", Subject)).UserId);
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", first));
        CollectionAssert.AreEqual(new[] { "google" }, identities.GetProperty("identities").EnumerateArray()
            .Select(item => item.GetProperty("provider").GetString()).ToArray());
        await host.Role(first, owner.Trip, "viewer");
        await host.Role(second, owner.Trip, "viewer");
    }

    [TestMethod]
    public async Task Cross_site_link_completion_requires_the_original_live_session()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner, "viewer");
        var another = await host.Invite(owner, "viewer");
        var initiallyUnlinked = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual(0, initiallyUnlinked.GetProperty("identities").GetArrayLength());
        var microsoft = await host.StartFlow("microsoft", true, member);
        Assert.AreEqual("linked", await host.Complete(microsoft, "microsoft", "fixture-second-session"));
        var independent = await host.SignIn("microsoft", "fixture-second-session");
        Assert.AreEqual(member.UserId, independent.UserId);
        Assert.AreNotEqual(member.Token, independent.Token);
        var sameUser = await host.Invite(owner, "viewer", member.UserId, member);
        Assert.AreEqual(member.UserId, sameUser.UserId);
        Assert.AreEqual(member.Token, sameUser.Token);
        var originalSession = await Host.Body(await host.Send("GET", "/api/v1/auth/session", member));
        var otherSession = await Host.Body(await host.Send("GET", "/api/v1/auth/session", sameUser));
        Assert.AreEqual(originalSession.GetProperty("sessionId").GetString(), otherSession.GetProperty("sessionId").GetString());
        var independentSession = await Host.Body(await host.Send("GET", "/api/v1/auth/session", independent));
        Assert.AreNotEqual(originalSession.GetProperty("sessionId").GetString(), independentSession.GetProperty("sessionId").GetString());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/auth/oidc/complete/google", member)).StatusCode);
        var missingFlow = await host.StartFlow("google", true, member);
        var missingFlowCallback = await host.Callback(missingFlow, "google", Subject);
        var missingFlowCookie = Host.PendingCookie(missingFlowCallback, "google");
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/auth/oidc/complete/google", member,
            extraCookie: missingFlowCookie.Split(';')[0])).StatusCode);
        var wrong = await host.StartFlow("google", true, member);
        var wrongCallback = await host.Callback(wrong, "google", Subject);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Finish(wrongCallback, "google", another)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Finish(wrongCallback, "google", independent)).StatusCode);

        var anonymous = await host.StartFlow("google", true, member);
        var anonymousCallback = await host.Callback(anonymous, "google", Subject);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Finish(anonymousCallback, "google")).StatusCode);

        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        CollectionAssert.AreEqual(new[] { "microsoft" }, identities.GetProperty("identities").EnumerateArray()
            .Select(item => item.GetProperty("provider").GetString()).ToArray());
        var correct = await host.StartFlow("google", true, member);
        Assert.AreEqual("linked", await host.Complete(correct, "google", Subject));
        await host.Role(member, owner.Trip, "viewer");
        var linked = await host.SignIn("google", Subject);
        Assert.AreEqual(member.UserId, linked.UserId);
        Assert.AreNotEqual(member.Token, linked.Token);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Finish(wrongCallback, "google", linked)).StatusCode);
    }

    [TestMethod]
    public async Task Two_tabs_for_one_provider_keep_their_continuation_cookies_separate()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.Invite(owner, "viewer");
        var first = await host.StartFlow("google", true, member);
        var second = await host.StartFlow("google", true, member);
        var firstCallback = await host.Callback(first, "google", Subject);
        var secondCallback = await host.Callback(second, "google", "fixture-second-tab-subject");
        var firstFlow = Host.FlowId(firstCallback);
        var secondFlow = Host.FlowId(secondCallback);
        Assert.AreNotEqual(firstFlow, secondFlow);
        var firstCookie = Host.PendingCookie(firstCallback, "google");
        var secondCookie = Host.PendingCookie(secondCallback, "google");
        Assert.AreNotEqual(firstCookie.Split('=')[0], secondCookie.Split('=')[0]);

        var completed = await host.Finish(firstCallback, "google", member, secondCookie);
        Assert.AreEqual(HttpStatusCode.OK, completed.StatusCode, await completed.Content.ReadAsStringAsync());
        Assert.AreEqual("linked", (await Host.Body(completed)).GetProperty("outcome").GetString());
        Assert.IsFalse(completed.Headers.GetValues("Set-Cookie").Any(cookie =>
            cookie.StartsWith(secondCookie.Split('=')[0] + "=;", StringComparison.Ordinal)));
        var conflict = await host.Finish(secondCallback, "google", member, firstCookie);
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode, await conflict.Content.ReadAsStringAsync());
        Assert.AreEqual("conflict", (await Host.Body(conflict)).GetProperty("outcome").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Finish(secondCallback, "google", member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Finish(firstCallback, "google", member)).StatusCode);
        Assert.AreEqual(member.UserId, (await host.SignIn("google", Subject)).UserId);
        await host.Unlinked("google", "fixture-second-tab-subject");
    }

    private sealed class Host(WebApplication app, HttpClient client, ProviderTokens tokens) : IAsyncDisposable
    {
        private const string BootstrapSecret = "synthetic-bootstrap-secret-for-test-only-0001";
        public static async Task<Host> Start()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Travel.Api.Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            var settings = new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = BootstrapSecret, ["Travel:AllowedOrigins:0"] = Origin,
                ["Travel:Oidc:Enabled"] = "true", ["Travel:Oidc:UiOrigin"] = Origin
            };
            foreach (var provider in new[] { "google", "microsoft" })
            {
                var prefix = "Travel:Oidc:Providers:" + provider + ":";
                settings[prefix + "Authority"] = Authority(provider);
                settings[prefix + "ClientId"] = provider + "-client";
                settings[prefix + "ClientSecret"] = "synthetic-secret";
                settings[prefix + "RedirectUri"] = Api + OidcService.ProviderCallback(provider);
            }
            settings["Travel:Oidc:Providers:disabled:Enabled"] = "false";
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            var tokens = new ProviderTokens();
            foreach (var provider in new[] { "google", "microsoft" })
                builder.Services.PostConfigure<OpenIdConnectOptions>(OidcRegistration.SchemeName(provider), oidc =>
                {
                    oidc.Configuration = new OpenIdConnectConfiguration { Issuer = Authority(provider), AuthorizationEndpoint = Authority(provider) + "/authorize",
                        TokenEndpoint = Authority(provider) + "/token" };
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
            client.BaseAddress = new Uri(Api);
            return new Host(app, client, tokens);
        }

        public int TokenCalls => tokens.Calls;

        public async Task<Session> Bootstrap()
        {
            var result = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, bootstrap: true);
            Assert.AreEqual(HttpStatusCode.Created, result.StatusCode, await result.Content.ReadAsStringAsync());
            return SessionFrom(await Body(result), result);
        }

        public async Task<Session> Invite(Session owner, string role, string? targetUserId = null, Session? target = null)
        {
            var invite = await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role, targetUserId });
            Assert.AreEqual(HttpStatusCode.Created, invite.StatusCode, await invite.Content.ReadAsStringAsync());
            var result = await Send("POST", "/api/v1/auth/accept-invite", target, new { token = (await Body(invite)).GetProperty("token").GetString(),
                displayName = targetUserId is null ? "Member" : null });
            Assert.AreEqual(HttpStatusCode.OK, result.StatusCode, await result.Content.ReadAsStringAsync());
            return SessionFrom(await Body(result), result);
        }

        public async Task Add(Session owner, Session target, string role)
        {
            var pending = await Send("POST", $"/api/v1/trips/{owner.Trip}/members", owner, new { userId = target.UserId, role });
            Assert.AreEqual(HttpStatusCode.Accepted, pending.StatusCode);
            var invitation = (await Body(pending)).GetProperty("token").GetString();
            var accepted = await Send("POST", "/api/v1/auth/accept-invite", target, new { token = invitation, consent = true });
            Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        }

        public async Task<string> CreateTrip(Session owner)
        {
            var result = await Send("POST", "/api/v1/trips", owner, new { title = "Other trip", slug = "other" });
            Assert.AreEqual(HttpStatusCode.Created, result.StatusCode, await result.Content.ReadAsStringAsync());
            return (await Body(result)).GetProperty("id").GetString()!;
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, bool bootstrap = false,
            string? extraCookie = null, IEnumerable<string>? extraCookies = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            var cookies = new List<string>();
            if (session is not null)
            {
                cookies.AddRange([$"{Http.SessionCookie}={session.Token}", $"{Http.CsrfCookie}={session.Csrf}"]);
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            if (extraCookie is not null) cookies.Add(extraCookie);
            if (extraCookies is not null) cookies.AddRange(extraCookies);
            if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
            request.Headers.Add("Origin", Origin);
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, BootstrapSecret);
            return await client.SendAsync(request);
        }

        public async Task<Flow> StartFlow(string provider, bool link, Session? session = null)
        {
            var response = await Send(link ? "POST" : "GET", "/api/v1/auth/oidc/" + (link ? "link/" : "signin/") + provider, session);
            Assert.AreEqual(link ? HttpStatusCode.OK : HttpStatusCode.Redirect, response.StatusCode, await response.Content.ReadAsStringAsync());
            var uri = link ? new Uri((await Body(response)).GetProperty("url").GetString()!) : response.Headers.Location!;
            return new Flow(response, QueryHelpers.ParseQuery(uri.Query), session);
        }

        public async Task<HttpResponseMessage> Callback(Flow flow, string provider, string subject, string? failure = null, string[]? cookies = null)
        {
            tokens.IdToken = tokens.Token(provider, flow.Query["nonce"].ToString(), subject);
            using var request = new HttpRequestMessage(HttpMethod.Post, OidcService.ProviderCallback(provider));
            var cookieHeaders = flow.Response.Headers.GetValues("Set-Cookie").ToArray();
            var sentCookies = cookies ?? cookieHeaders.Where(value => value.Contains("samesite=none", StringComparison.OrdinalIgnoreCase))
                .Select(value => value.Split(';')[0])
                .Where(value => failure != "correlation" || !value.StartsWith(".Travel.Oidc.Correlation.", StringComparison.Ordinal)).ToArray();
            var expectedProvider = flow.Query["redirect_uri"].ToString().Split('/')[^1];
            if (cookies is null)
                Assert.AreEqual(failure != "correlation", sentCookies.Any(cookie => cookie.StartsWith(".Travel.Oidc.Correlation." + expectedProvider + ".", StringComparison.Ordinal)));
            Assert.IsTrue(sentCookies.Any(cookie => cookie.StartsWith(".Travel.Oidc.Nonce." + expectedProvider + ".", StringComparison.Ordinal)));
            Assert.IsFalse(sentCookies.Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal) ||
                cookie.StartsWith(Http.CsrfCookie + "=", StringComparison.Ordinal)));
            if (sentCookies.Length > 0) request.Headers.Add("Cookie", string.Join("; ", sentCookies.Select(cookie => cookie.Split(';')[0])));
            request.Headers.Add("Origin", Authority(provider));
            var fields = new Dictionary<string, string> { ["state"] = failure == "state" ? "invalid-state" : flow.Query["state"].ToString() };
            if (failure == "denied") fields["error"] = "access_denied";
            else fields["code"] = "synthetic-" + TokenService.Hash(flow.Query["state"].ToString());
            request.Content = new FormUrlEncodedContent(fields);
            var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, await response.Content.ReadAsStringAsync());
            return response;
        }

        public async Task<string> Complete(Flow flow, string provider, string subject)
        {
            var response = await Callback(flow, provider, subject);
            var uri = response.Headers.Location!;
            Assert.AreEqual(Origin + "/login", uri.GetLeftPart(UriPartial.Path));
            var outcome = QueryHelpers.ParseQuery(uri.Query)["oidc"].ToString();
            if (outcome == "continue")
            {
                Assert.IsNotNull(flow.Initiator);
                Assert.AreEqual(provider, QueryHelpers.ParseQuery(uri.Query)["provider"].ToString());
                var completion = await Finish(response, provider, flow.Initiator);
                var result = await Body(completion);
                outcome = result.GetProperty("outcome").GetString()!;
                Assert.AreEqual(outcome == "conflict" ? HttpStatusCode.Conflict : HttpStatusCode.OK, completion.StatusCode, await completion.Content.ReadAsStringAsync());
                Assert.IsTrue(completion.Headers.Contains("Set-Cookie") && completion.Headers.GetValues("Set-Cookie").Any(cookie =>
                    cookie.StartsWith(PendingCookie(response, provider).Split('=')[0] + "=;", StringComparison.Ordinal)));
            }
            if (outcome == "signed-in") flow.Session = SessionFrom(await Body(await Send("GET", "/api/v1/auth/session", Cookies(response))), response);
            else Assert.IsFalse(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie")
                .Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)));
            return outcome;
        }

        public async Task<HttpResponseMessage> Finish(HttpResponseMessage callback, string provider, Session? session = null, string? otherCookie = null)
        {
            var uri = callback.Headers.Location!;
            Assert.AreEqual(Origin + "/login", uri.GetLeftPart(UriPartial.Path));
            Assert.AreEqual("continue", QueryHelpers.ParseQuery(uri.Query)["oidc"].ToString());
            Assert.AreEqual(provider, QueryHelpers.ParseQuery(uri.Query)["provider"].ToString());
            var flow = FlowId(callback);
            var pending = PendingCookie(callback, provider);
            Assert.IsTrue(pending.Contains("httponly", StringComparison.OrdinalIgnoreCase));
            Assert.IsTrue(pending.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
            return await Send("POST", "/api/v1/auth/oidc/complete/" + provider + "?flow=" + Uri.EscapeDataString(flow), session,
                extraCookie: pending.Split(';')[0], extraCookies: otherCookie is null ? null : [otherCookie.Split(';')[0]]);
        }

        public static string FlowId(HttpResponseMessage callback)
        {
            Assert.IsTrue(QueryHelpers.ParseQuery(callback.Headers.Location!.Query).TryGetValue("flow", out var flow));
            Assert.IsFalse(string.IsNullOrWhiteSpace(flow));
            return flow.ToString();
        }

        public static string PendingCookie(HttpResponseMessage callback, string provider) =>
            callback.Headers.GetValues("Set-Cookie").Single(cookie =>
                cookie.StartsWith(".Travel.Oidc.Link." + provider + "." + FlowId(callback) + "=", StringComparison.Ordinal));

        public static bool HasSessionCookie(HttpResponseMessage callback) =>
            callback.Headers.TryGetValues("Set-Cookie", out var cookies) &&
            cookies.Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));

        public async Task<Session> SignIn(string provider, string subject)
        {
            var flow = await StartFlow(provider, false);
            Assert.AreEqual("signed-in", await Complete(flow, provider, subject));
            return flow.Session!;
        }

        public async Task Unlinked(string provider, string subject)
        {
            var flow = await StartFlow(provider, false);
            Assert.AreEqual("unlinked", await Complete(flow, provider, subject));
        }

        public async Task Role(Session session, string trip, string role)
        {
            var response = await Send("GET", "/api/v1/trips/" + trip, session);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.AreEqual(role, (await Body(response)).GetProperty("role").GetString());
        }

        public static Task<JsonElement> Body(HttpResponseMessage response) => response.Content.ReadFromJsonAsync<JsonElement>();
        private static string Authority(string provider) => "https://" + provider + ".travel.test";
        private static Session Cookies(HttpResponseMessage response)
        {
            var session = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            var csrf = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.CsrfCookie + "=", StringComparison.Ordinal));
            return new("", csrf.Split(';')[0].Split('=', 2)[1], session.Split(';')[0].Split('=', 2)[1], "");
        }
        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = Cookies(response);
            return new(body.GetProperty("userId").GetString()!, cookie.Csrf, cookie.Token, body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            tokens.Dispose();
        }
    }

    private sealed record Session(string UserId, string Csrf, string Token, string Trip);
    private sealed class Flow(HttpResponseMessage response, Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query, Session? session)
    {
        public HttpResponseMessage Response { get; } = response;
        public Dictionary<string, Microsoft.Extensions.Primitives.StringValues> Query { get; } = query;
        public Session? Initiator { get; } = session;
        public Session? Session { get; set; }
    }

    private sealed class ProviderTokens : HttpMessageHandler
    {
        private readonly RSA signing = RSA.Create(2048);
        private readonly HashSet<string> codes = new(StringComparer.Ordinal);
        public RSAParameters PublicKey => signing.ExportParameters(false);
        public string? IdToken { get; set; }
        public int Calls { get; private set; }
        public string Token(string provider, string nonce, string subject)
        {
            var claims = new[] { new Claim("sub", subject), new Claim("nonce", nonce),
                new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64) };
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("https://" + provider + ".travel.test", provider + "-client",
                claims, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(5),
                new SigningCredentials(new RsaSecurityKey(signing.ExportParameters(true)) { KeyId = "synthetic" }, SecurityAlgorithms.RsaSha256)));
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.IsTrue(request.RequestUri!.GetLeftPart(UriPartial.Path) is "https://google.travel.test/token" or "https://microsoft.travel.test/token");
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            var code = form["code"].ToString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(code));
            if (!codes.Add(request.RequestUri.Host + ":" + code))
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "invalid_grant" }) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { id_token = IdToken, access_token = "synthetic-access",
                token_type = "Bearer", expires_in = 300 }) };
        }
        protected override void Dispose(bool disposing) { if (disposing) signing.Dispose(); base.Dispose(disposing); }
    }
}
