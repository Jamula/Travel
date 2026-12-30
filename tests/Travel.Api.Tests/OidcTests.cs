using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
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
public sealed class OidcTests
{
    private const string Authority = "https://id.travel.test";
    private const string Client = "synthetic-client";
    private const string Secret = "synthetic-client-secret";
    private const string Origin = "https://travel.test";
    private const string Api = "https://api.travel.test";

    [TestMethod]
    public async Task Disabled_by_default_and_direct_proofs_cannot_bypass_the_flow()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var availability = await Host.Body(await host.Send("GET", "/api/v1/auth/oidc"));
        Assert.IsFalse(availability.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Send("GET", "/api/v1/auth/oidc/signin")).StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Send("POST", "/api/v1/auth/oidc/link", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Send("POST", "/api/v1/auth/oidc/callback")).StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Send("POST", "/api/v1/auth/oidc/callback/google")).StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner,
            new { provider = "oidc", proof = "arbitrary" })).StatusCode);
        Assert.AreEqual(0, host.Tokens.Calls);
    }

    [TestMethod]
    public async Task Authorization_code_links_existing_account_and_signs_in_without_granting_roles()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var availability = await Host.Body(await host.Send("GET", "/api/v1/auth/oidc"));
        Assert.IsTrue(availability.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("oidc", availability.GetProperty("provider").GetString());
        Assert.AreEqual("oidc", availability.GetProperty("providers")[0].GetProperty("id").GetString());
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("POST", "/api/v1/auth/oidc/link")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", "/api/v1/auth/external-identities/link", member,
            new { provider = "oidc", proof = "arbitrary" })).StatusCode);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link", member);
        Assert.AreEqual(HttpStatusCode.OK, start.StatusCode, await start.Content.ReadAsStringAsync());
        var challenge = new Uri((await Host.Body(start)).GetProperty("url").GetString()!);
        var query = QueryHelpers.ParseQuery(challenge.Query);
        Assert.AreEqual(Authority + "/authorize", challenge.GetLeftPart(UriPartial.Path));
        Assert.AreEqual("code", query["response_type"].ToString());
        Assert.AreEqual("form_post", query["response_mode"].ToString());
        Assert.AreEqual("S256", query["code_challenge_method"].ToString());
        Assert.AreEqual(43, query["code_challenge"].ToString().Length);
        Assert.IsFalse(string.IsNullOrEmpty(query["nonce"].ToString()));
        Assert.IsFalse(string.IsNullOrEmpty(query["state"].ToString()));
        Assert.AreEqual("openid", query["scope"].ToString());
        Assert.AreEqual(Api + OidcService.CallbackPath, query["redirect_uri"].ToString());
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        var linked = await host.Callback(start, query["state"].ToString(), member);
        Assert.AreEqual(Origin + "/login?oidc=linked", linked.Headers.Location?.AbsoluteUri);
        Assert.AreEqual(1, host.Tokens.Calls);
        Assert.AreEqual("authorization_code", host.Tokens.Form!["grant_type"]);
        Assert.AreEqual(Secret, host.Tokens.Form!["client_secret"]);
        Assert.IsTrue(host.Tokens.Form!["code_verifier"].Length >= 43);
        Assert.AreEqual(query["code_challenge"].ToString(), Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(host.Tokens.Form!["code_verifier"]))).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual("oidc", identities.GetProperty("identities")[0].GetProperty("provider").GetString());
        Assert.IsFalse(identities.GetRawText().Contains("synthetic-subject", StringComparison.Ordinal));
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{member.Trip}", member))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{member.Trip}/collaboration", member, new { title = "no", revision = 1 })).StatusCode);

        var anonymous = await host.Send("GET", "/api/v1/auth/oidc/signin");
        var signIn = QueryHelpers.ParseQuery(anonymous.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(signIn["nonce"].ToString());
        var signed = await host.Callback(anonymous, signIn["state"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=signed-in", signed.Headers.Location?.AbsoluteUri);
        var session = Host.SessionFrom(await Host.Body(await host.Send("GET", "/api/v1/auth/session", Host.Cookies(signed))), signed);
        Assert.AreEqual(member.UserId, session.UserId);
        Assert.AreNotEqual(member.Token, session.Token);
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{member.Trip}", session))).GetProperty("role").GetString());
        var another = await host.User(owner, await host.Create(owner));
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{another.Trip}", session)).StatusCode);
        var current = await Host.Body(await host.Send("GET", "/api/v1/auth/session", session));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{member.Trip}/sessions/{current.GetProperty("sessionId").GetString()}/revoke", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", $"/api/v1/trips/{member.Trip}", session)).StatusCode);

        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/oidc", member)).StatusCode);
        var unlinked = await host.Send("GET", "/api/v1/auth/oidc/signin");
        var unlinkedQuery = QueryHelpers.ParseQuery(unlinked.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(unlinkedQuery["nonce"].ToString());
        var denied = await host.Callback(unlinked, unlinkedQuery["state"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=unlinked", denied.Headers.Location?.AbsoluteUri);
        Assert.IsFalse(denied.Headers.Contains("Set-Cookie") && denied.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{member.Trip}", member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", "/api/v1/auth/logout", member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", $"/api/v1/trips/{member.Trip}", member)).StatusCode);
    }

    [TestMethod]
    public async Task Invalid_state_nonce_issuer_audience_signature_and_expiry_never_link_or_issue_sessions()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        foreach (var failure in new[] { "state", "nonce", "issuer", "audience", "signature", "unsigned", "expiry", "denied" })
        {
            var start = await host.Send("POST", "/api/v1/auth/oidc/link", member);
            var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
            host.Tokens.IdToken = host.Token(failure == "nonce" ? "wrong" : query["nonce"].ToString(),
                failure == "issuer" ? "https://wrong.test" : Authority, failure == "audience" ? "wrong" : Client,
                failure == "signature", failure == "expiry", failure == "unsigned");
            var result = await host.Callback(start, failure == "state" ? "wrong" : query["state"].ToString(), member, failure == "denied");
            Assert.AreEqual(Origin + "/login?oidc=failed", result.Headers.Location?.AbsoluteUri, failure);
            Assert.IsFalse(result.Headers.Contains("Set-Cookie") && result.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)), failure);
        }
        Assert.AreEqual(0, (await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member))).GetProperty("identities").GetArrayLength());
        Assert.AreEqual(6, host.Tokens.Calls);
    }

    [TestMethod]
    public async Task Explicit_issuer_must_match_the_token_even_when_discovery_has_another_issuer()
    {
        await using var host = await Host.Start(true, "https://configured.test");
        var start = await host.Send("GET", "/api/v1/auth/oidc/signin");
        var query = QueryHelpers.ParseQuery(start.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        var result = await host.Callback(start, query["state"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=failed", result.Headers.Location?.AbsoluteUri);
        Assert.AreEqual(1, host.Tokens.Calls);
    }

    [TestMethod]
    public async Task Missing_correlation_or_ambiguous_subjects_never_link()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        var missingCookie = await host.Callback(start, query["state"].ToString(), member, correlation: false);
        Assert.AreEqual(Origin + "/login?oidc=failed", missingCookie.Headers.Location?.AbsoluteUri);
        Assert.AreEqual(0, host.Tokens.Calls);
        foreach (var subjects in new[] { Array.Empty<string>(), new[] { "" }, new[] { "one", "two" } })
        {
            start = await host.Send("POST", "/api/v1/auth/oidc/link", member);
            query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
            host.Tokens.IdToken = host.Token(query["nonce"].ToString(), subjects: subjects);
            var result = await host.Callback(start, query["state"].ToString(), member);
            Assert.AreEqual(Origin + "/login?oidc=failed", result.Headers.Location?.AbsoluteUri);
        }
        Assert.AreEqual(0, (await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member))).GetProperty("identities").GetArrayLength());
    }

    [TestMethod]
    public async Task Basic_client_authentication_moves_the_secret_to_the_header_and_preserves_pkce()
    {
        await using var host = await Host.Start(true, clientAuth: "client_secret_basic");
        var handler = host.BasicHandler();
        handler.InnerHandler!.Dispose();
        handler.InnerHandler = host.Tokens;
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, Authority + "/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["client_id"] = Client, ["client_secret"] = Secret, ["code_verifier"] = "synthetic-verifier", ["code"] = "synthetic-code"
            })
        };
        using var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(Uri.EscapeDataString(Client) + ":" + Uri.EscapeDataString(Secret))), host.Tokens.Authorization);
        Assert.IsFalse(host.Tokens.Form!.ContainsKey("client_secret"));
        Assert.AreEqual("synthetic-verifier", host.Tokens.Form["code_verifier"]);
        Assert.AreEqual("authorization_code", host.Tokens.Form["grant_type"]);
    }

    [TestMethod]
    public async Task Meta_style_get_exchange_sends_pkce_and_optional_secret_only_to_exact_token_endpoint()
    {
        var handler = (DelegatingHandler)Activator.CreateInstance(typeof(Travel.Api.Api).Assembly.GetType("Travel.Api.OidcGetHandler")!,
            "https://graph.facebook.com/v27.0/oauth/access_token", true)!;
        var tokens = new TokenHandler();
        handler.InnerHandler!.Dispose();
        handler.InnerHandler = tokens;
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://graph.facebook.com/v27.0/oauth/access_token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["client_id"] = Client, ["client_secret"] = Secret, ["code_verifier"] = "synthetic-verifier", ["code"] = "synthetic-code"
            })
        };
        using var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(HttpMethod.Get, tokens.Method);
        Assert.AreEqual(Secret, tokens.Form!["client_secret"]);
        Assert.AreEqual("synthetic-verifier", tokens.Form["code_verifier"]);
        Assert.AreEqual("synthetic-code", tokens.Form["code"]);
        Assert.IsNull(tokens.Body);
        var noSecret = (DelegatingHandler)Activator.CreateInstance(typeof(Travel.Api.Api).Assembly.GetType("Travel.Api.OidcGetHandler")!,
            "https://graph.facebook.com/v27.0/oauth/access_token", false)!;
        noSecret.InnerHandler!.Dispose();
        noSecret.InnerHandler = tokens;
        using var secondClient = new HttpClient(noSecret);
        using var second = new HttpRequestMessage(HttpMethod.Post, "https://graph.facebook.com/v27.0/oauth/access_token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_secret"] = Secret, ["code_verifier"] = "synthetic-verifier" })
        };
        using var secondResponse = await secondClient.SendAsync(second);
        Assert.IsFalse(tokens.Form!.ContainsKey("client_secret"));
        Assert.AreEqual("synthetic-verifier", tokens.Form["code_verifier"]);
    }

    [TestMethod]
    public async Task Meta_explicit_endpoints_complete_code_flow_and_reject_invalid_nonce()
    {
        await using var host = await Host.Start(true, named: true, meta: true);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link/meta", member);
        Assert.AreEqual(HttpStatusCode.OK, start.StatusCode);
        var challenge = new Uri((await Host.Body(start)).GetProperty("url").GetString()!);
        var query = QueryHelpers.ParseQuery(challenge.Query);
        Assert.AreEqual("https://www.facebook.com/v27.0/dialog/oauth", challenge.GetLeftPart(UriPartial.Path));
        Assert.AreEqual("query", query["response_mode"].ToString());
        Assert.AreEqual("S256", query["code_challenge_method"].ToString());
        host.Tokens.IdToken = host.Token("wrong", issuer: "https://www.facebook.com", audience: "meta-client");
        var invalid = await host.Callback(start, query["state"].ToString(), member, provider: "meta");
        Assert.AreEqual(Origin + "/login?oidc=failed", invalid.Headers.Location?.AbsoluteUri);
        start = await host.Send("POST", "/api/v1/auth/oidc/link/meta", member);
        query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString(), issuer: "https://www.facebook.com", audience: "meta-client");
        var linked = await host.Callback(start, query["state"].ToString(), member, provider: "meta");
        Assert.AreEqual(Origin + "/login?oidc=linked", linked.Headers.Location?.AbsoluteUri);
        Assert.AreEqual("meta", (await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member))).GetProperty("identities")[0].GetProperty("provider").GetString());
        var signin = await host.Send("GET", "/api/v1/auth/oidc/signin/meta");
        var signinQuery = QueryHelpers.ParseQuery(signin.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(signinQuery["nonce"].ToString(), issuer: "https://www.facebook.com", audience: "meta-client");
        Assert.AreEqual(Origin + "/login?oidc=signed-in", (await host.Callback(signin, signinQuery["state"].ToString(), provider: "meta")).Headers.Location?.AbsoluteUri);
    }

    [TestMethod]
    public async Task Meta_get_exchange_can_opt_out_of_the_secret_without_bypassing_pkce_or_roles()
    {
        await using var host = await Host.Start(true, named: true, meta: true, metaSecret: false);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link/meta", member);
        Assert.AreEqual(HttpStatusCode.OK, start.StatusCode);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        Assert.AreEqual("S256", query["code_challenge_method"].ToString());
        host.Tokens.IdToken = host.Token(query["nonce"].ToString(), issuer: "https://www.facebook.com", audience: "meta-client");
        var linked = await host.Callback(start, query["state"].ToString(), member, provider: "meta");
        Assert.AreEqual(Origin + "/login?oidc=linked", linked.Headers.Location?.AbsoluteUri);
        Assert.AreEqual(HttpMethod.Get, host.Tokens.Method);
        Assert.IsFalse(host.Tokens.Form!.ContainsKey("client_secret"));
        Assert.AreEqual("meta-client", host.Tokens.Form["client_id"]);
        Assert.AreEqual(Api + OidcService.ProviderCallback("meta"), host.Tokens.Form["redirect_uri"]);
        Assert.AreEqual(query["code_challenge"].ToString(), Convert.ToBase64String(SHA256.HashData(
            Encoding.ASCII.GetBytes(host.Tokens.Form["code_verifier"]))).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{member.Trip}", member))).GetProperty("role").GetString());
        var other = await host.User(owner, await host.Create(owner));
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{other.Trip}", member)).StatusCode);
    }

    [TestMethod]
    public async Task Linking_requires_the_same_live_session_and_does_not_reassign_an_identity()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var another = await host.User(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        var wrong = await host.Callback(start, query["state"].ToString(), another);
        Assert.AreEqual(Origin + "/login?oidc=failed", wrong.Headers.Location?.AbsoluteUri);
        start = await host.Send("POST", "/api/v1/auth/oidc/link", member);
        query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", "/api/v1/auth/logout", member)).StatusCode);
        var revoked = await host.Callback(start, query["state"].ToString(), member);
        Assert.AreEqual(Origin + "/login?oidc=failed", revoked.Headers.Location?.AbsoluteUri);
        start = await host.Send("POST", "/api/v1/auth/oidc/link", owner);
        query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=linked", (await host.Callback(start, query["state"].ToString(), owner)).Headers.Location?.AbsoluteUri);
        start = await host.Send("POST", "/api/v1/auth/oidc/link", another);
        query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=conflict", (await host.Callback(start, query["state"].ToString(), another)).Headers.Location?.AbsoluteUri);
    }

    [TestMethod]
    public async Task Cross_site_link_requires_same_origin_completion_bound_to_the_initiating_session()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var another = await host.User(owner, await host.Create(owner));
        var start = await host.Send("POST", "/api/v1/auth/oidc/link", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString());
        var callback = await host.Callback(start, query["state"].ToString());
        var flow = QueryHelpers.ParseQuery(callback.Headers.Location!.Query)["flow"].ToString();
        Assert.IsTrue(TokenService.IsToken(flow));
        Assert.AreEqual(Origin + "/login?oidc=continue&provider=oidc&flow=" + flow, callback.Headers.Location?.AbsoluteUri);
        Assert.IsFalse(callback.Headers.Location!.AbsoluteUri.Contains("synthetic-subject", StringComparison.Ordinal));
        var pending = callback.Headers.GetValues("Set-Cookie").Single(cookie => cookie.StartsWith(OidcService.LinkCookie("oidc", flow) + "=", StringComparison.Ordinal));
        Assert.IsTrue(pending.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(pending.Contains("httponly", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(pending.Contains("secure", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(callback.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)));
        Assert.AreEqual(0, (await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member))).GetProperty("identities").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Complete(member: another, cookie: pending, flow: flow)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Complete(cookie: pending, flow: flow)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Complete(member, flow: flow)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Complete(member, pending)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Complete(member, OidcService.LinkCookie("oidc", flow) + "=invalid", flow)).StatusCode);
        var completed = await host.Complete(member, pending, flow);
        Assert.AreEqual(HttpStatusCode.OK, completed.StatusCode);
        Assert.AreEqual("linked", (await Host.Body(completed)).GetProperty("outcome").GetString());
        Assert.IsTrue(completed.Headers.GetValues("Set-Cookie").Any(cookie => cookie.StartsWith(OidcService.LinkCookie("oidc", flow) + "=;", StringComparison.Ordinal)));
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{member.Trip}", member))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{member.Trip}", another)).StatusCode);
        Assert.AreEqual(1, (await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member))).GetProperty("identities").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Complete(member, pending, flow)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/oidc", member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Complete(member, pending, flow)).StatusCode);
        Assert.AreEqual(0, (await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member))).GetProperty("identities").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", "/api/v1/auth/external-identities/oidc", member)).StatusCode);
        Assert.AreEqual(0, await host.UnlinkCommands());
    }

    [TestMethod]
    public async Task Parallel_tabs_keep_distinct_pending_proofs_for_the_same_provider()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var first = await host.Send("POST", "/api/v1/auth/oidc/link", member);
        var second = await host.Send("POST", "/api/v1/auth/oidc/link", member);
        var firstQuery = QueryHelpers.ParseQuery(new Uri((await Host.Body(first)).GetProperty("url").GetString()!).Query);
        var secondQuery = QueryHelpers.ParseQuery(new Uri((await Host.Body(second)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(firstQuery["nonce"].ToString(), subjects: ["first-subject"]);
        var firstCallback = await host.Callback(first, firstQuery["state"].ToString());
        host.Tokens.IdToken = host.Token(secondQuery["nonce"].ToString(), subjects: ["second-subject"]);
        var secondCallback = await host.Callback(second, secondQuery["state"].ToString());
        var firstFlow = QueryHelpers.ParseQuery(firstCallback.Headers.Location!.Query)["flow"].ToString();
        var secondFlow = QueryHelpers.ParseQuery(secondCallback.Headers.Location!.Query)["flow"].ToString();
        Assert.AreNotEqual(firstFlow, secondFlow);
        var firstCookie = firstCallback.Headers.GetValues("Set-Cookie").Single(cookie => cookie.StartsWith(OidcService.LinkCookie("oidc", firstFlow) + "=", StringComparison.Ordinal));
        var secondCookie = secondCallback.Headers.GetValues("Set-Cookie").Single(cookie => cookie.StartsWith(OidcService.LinkCookie("oidc", secondFlow) + "=", StringComparison.Ordinal));
        Assert.AreNotEqual(firstCookie, secondCookie);
        var completed = await host.Complete(member, firstCookie, firstFlow);
        Assert.AreEqual("linked", (await Host.Body(completed)).GetProperty("outcome").GetString());
        var signIn = await host.Send("GET", "/api/v1/auth/oidc/signin");
        var signQuery = QueryHelpers.ParseQuery(signIn.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(signQuery["nonce"].ToString(), subjects: ["first-subject"]);
        Assert.AreEqual(Origin + "/login?oidc=signed-in", (await host.Callback(signIn, signQuery["state"].ToString())).Headers.Location?.AbsoluteUri);
        signIn = await host.Send("GET", "/api/v1/auth/oidc/signin");
        signQuery = QueryHelpers.ParseQuery(signIn.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(signQuery["nonce"].ToString(), subjects: ["second-subject"]);
        Assert.AreEqual(Origin + "/login?oidc=unlinked", (await host.Callback(signIn, signQuery["state"].ToString())).Headers.Location?.AbsoluteUri);
        var conflict = await host.Complete(member, secondCookie, secondFlow);
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.AreEqual("conflict", (await Host.Body(conflict)).GetProperty("outcome").GetString());
    }

    [TestMethod]
    public async Task Continuation_rejects_expired_cross_provider_and_unconfigured_proofs_without_linking()
    {
        await using var host = await Host.Start(true, named: true);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var start = await host.Send("POST", "/api/v1/auth/oidc/link/google", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(start)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(query["nonce"].ToString(), issuer: "https://google.travel.test", audience: "google-client");
        var callback = await host.Callback(start, query["state"].ToString(), provider: "google");
        var flow = QueryHelpers.ParseQuery(callback.Headers.Location!.Query)["flow"].ToString();
        var pending = callback.Headers.GetValues("Set-Cookie").Single(cookie => cookie.StartsWith(OidcService.LinkCookie("google", flow) + "=", StringComparison.Ordinal));
        var value = pending.Split(';')[0].Split('=', 2)[1];
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Complete(member, OidcService.LinkCookie("microsoft", flow) + "=" + value, flow, "microsoft")).StatusCode);
        var otherFlow = TokenService.NewToken();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Complete(member, OidcService.LinkCookie("google", otherFlow) + "=" + value, otherFlow, "google")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Complete(member, pending, flow, "unknown")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Complete(member, pending, flow, "meta")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Complete(member, pending, "invalid", "google")).StatusCode);
        var session = (await Host.Body(await host.Send("GET", "/api/v1/auth/session", member))).GetProperty("sessionId").GetString()!;
        var expired = host.ExpiredCookie("google", "synthetic-subject", member.UserId, session, flow);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Complete(member, expired, flow, "google")).StatusCode);
        Assert.AreEqual(0, (await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member))).GetProperty("identities").GetArrayLength());
        await using var disabled = await Host.Start();
        var disabledOwner = await disabled.Bootstrap();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await disabled.Complete(disabledOwner, flow: flow)).StatusCode);
    }

    [TestMethod]
    public async Task Unlink_while_a_flow_is_at_the_provider_invalidates_its_later_callback()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var first = await host.Send("POST", "/api/v1/auth/oidc/link", member);
        var firstQuery = QueryHelpers.ParseQuery(new Uri((await Host.Body(first)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(firstQuery["nonce"].ToString(), subjects: ["first-subject"]);
        Assert.AreEqual(Origin + "/login?oidc=linked", (await host.Callback(first, firstQuery["state"].ToString(), member)).Headers.Location?.AbsoluteUri);
        var pending = await host.Send("POST", "/api/v1/auth/oidc/link", member);
        var pendingQuery = QueryHelpers.ParseQuery(new Uri((await Host.Body(pending)).GetProperty("url").GetString()!).Query);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/oidc", member)).StatusCode);
        host.Tokens.IdToken = host.Token(pendingQuery["nonce"].ToString(), subjects: ["second-subject"]);
        var callback = await host.Callback(pending, pendingQuery["state"].ToString());
        Assert.AreEqual(Origin + "/login?oidc=failed", callback.Headers.Location?.AbsoluteUri);
        Assert.AreEqual(0, (await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member))).GetProperty("identities").GetArrayLength());
    }

    [TestMethod]
    public async Task Unknown_provider_unlinks_do_not_allocate_generation_markers()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        for (var index = 0; index < 3; index++)
            Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", "/api/v1/auth/external-identities/unknown-" + index, owner)).StatusCode);
        Assert.AreEqual(0, await host.GenerationCount());
        Assert.AreEqual(0, await host.UnlinkCommands());
    }

    [TestMethod]
    public async Task Named_providers_coexist_and_same_subject_at_different_providers_remains_isolated()
    {
        await using var host = await Host.Start(true, named: true);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var another = await host.User(owner);
        var availability = await Host.Body(await host.Send("GET", "/api/v1/auth/oidc"));
        Assert.IsTrue(availability.GetProperty("enabled").GetBoolean());
        CollectionAssert.AreEqual(new[] { "google", "microsoft" }, availability.GetProperty("providers").EnumerateArray().Select(provider => provider.GetProperty("id").GetString()).ToArray());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/auth/oidc/signin")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/auth/oidc/signin/meta")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("POST", "/api/v1/auth/oidc/link/google")).StatusCode);
        foreach (var provider in new[] { "microsoft", "google" })
        {
            var start = await host.Send("POST", "/api/v1/auth/oidc/link/" + provider, member);
            Assert.AreEqual(HttpStatusCode.OK, start.StatusCode);
            var challenge = new Uri((await Host.Body(start)).GetProperty("url").GetString()!);
            var query = QueryHelpers.ParseQuery(challenge.Query);
            Assert.AreEqual(Api + OidcService.ProviderCallback(provider), query["redirect_uri"].ToString());
            host.Tokens.IdToken = host.Token(query["nonce"].ToString(), issuer: "https://" + provider + ".travel.test", audience: provider + "-client");
            var linked = await host.Callback(start, query["state"].ToString(), member, provider: provider);
            Assert.AreEqual(Origin + "/login?oidc=linked", linked.Headers.Location?.AbsoluteUri);
        }
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        CollectionAssert.AreEqual(new[] { "google", "microsoft" }, identities.GetProperty("identities").EnumerateArray().Select(identity => identity.GetProperty("provider").GetString()).ToArray());
        var startGoogle = await host.Send("POST", "/api/v1/auth/oidc/link/google", another);
        var google = QueryHelpers.ParseQuery(new Uri((await Host.Body(startGoogle)).GetProperty("url").GetString()!).Query);
        host.Tokens.IdToken = host.Token(google["nonce"].ToString(), issuer: "https://google.travel.test", audience: "google-client");
        Assert.AreEqual(Origin + "/login?oidc=conflict", (await host.Callback(startGoogle, google["state"].ToString(), another, provider: "google")).Headers.Location?.AbsoluteUri);
        var startMicrosoft = await host.Send("GET", "/api/v1/auth/oidc/signin/microsoft");
        var microsoft = QueryHelpers.ParseQuery(startMicrosoft.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(microsoft["nonce"].ToString(), issuer: "https://microsoft.travel.test", audience: "microsoft-client");
        var signed = await host.Callback(startMicrosoft, microsoft["state"].ToString(), provider: "microsoft");
        Assert.AreEqual(Origin + "/login?oidc=signed-in", signed.Headers.Location?.AbsoluteUri);
        var session = Host.SessionFrom(await Host.Body(await host.Send("GET", "/api/v1/auth/session", Host.Cookies(signed))), signed);
        Assert.AreEqual(member.UserId, session.UserId);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/microsoft", member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/google", member)).StatusCode);
        var unlinked = await host.Send("GET", "/api/v1/auth/oidc/signin/google");
        var unlinkedQuery = QueryHelpers.ParseQuery(unlinked.Headers.Location!.Query);
        host.Tokens.IdToken = host.Token(unlinkedQuery["nonce"].ToString(), issuer: "https://google.travel.test", audience: "google-client");
        Assert.AreEqual(Origin + "/login?oidc=unlinked", (await host.Callback(unlinked, unlinkedQuery["state"].ToString(), provider: "google")).Headers.Location?.AbsoluteUri);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{member.Trip}", member)).StatusCode);
    }

    [TestMethod]
    public async Task Provider_scopes_are_opt_in_and_preserve_the_openid_default()
    {
        await using var host = await Host.Start(true, named: true, scopes: ["openid", "email"]);
        var owner = await host.Bootstrap();
        var member = await host.User(owner);
        var microsoft = await host.Send("POST", "/api/v1/auth/oidc/link/microsoft", member);
        Assert.AreEqual("openid", QueryHelpers.ParseQuery(new Uri((await Host.Body(microsoft)).GetProperty("url").GetString()!).Query)["scope"].ToString());
        var google = await host.Send("POST", "/api/v1/auth/oidc/link/google", member);
        var query = QueryHelpers.ParseQuery(new Uri((await Host.Body(google)).GetProperty("url").GetString()!).Query);
        Assert.AreEqual("openid email", query["scope"].ToString());
        Assert.AreEqual("S256", query["code_challenge_method"].ToString());
        host.Tokens.IdToken = host.Token(query["nonce"].ToString(), issuer: "https://google.travel.test", audience: "google-client");
        var linked = await host.Callback(google, query["state"].ToString(), member, provider: "google");
        Assert.AreEqual(Origin + "/login?oidc=linked", linked.Headers.Location?.AbsoluteUri);
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{member.Trip}", member))).GetProperty("role").GetString());
    }

    [TestMethod]
    public void Enabled_configuration_rejects_insecure_or_incomplete_values()
    {
        var environment = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" }).Environment;
        var validator = new TravelOptionsValidator(environment, new ConfigurationBuilder().Build());
        var options = new TravelOptions { BootstrapSecret = "synthetic-bootstrap-secret-for-test-only-0001" };
        options.Oidc = new() { Enabled = true, Authority = "http://id.test", ClientId = Client, ClientSecret = Secret, RedirectUri = "https://api.travel.test/elsewhere" };
        var invalid = validator.Validate(null, options);
        Assert.IsTrue(invalid.Failed);
        Assert.IsTrue(invalid.Failures.Any(failure => failure.Contains("Authority", StringComparison.Ordinal)));
        Assert.IsTrue(invalid.Failures.Any(failure => failure.Contains("RedirectUri", StringComparison.Ordinal)));
        options.Oidc = new() { Enabled = true, Authority = Authority, ClientId = Client, ClientSecret = Secret, RedirectUri = Api + OidcService.CallbackPath, UiOrigin = options.AllowedOrigins[0] };
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        options.Oidc.Providers = new(StringComparer.Ordinal)
        {
            ["microsoft"] = new() { Authority = Authority, ClientId = Client, ClientSecret = Secret, RedirectUri = Api + OidcService.ProviderCallback("microsoft") },
            ["google"] = new() { Authority = Authority, ClientId = Client, ClientSecret = Secret, RedirectUri = Api + OidcService.ProviderCallback("google") }
        };
        options.Oidc.RedirectUri = null;
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        options.Oidc.Providers["google"].RedirectUri = options.Oidc.Providers["microsoft"].RedirectUri;
        Assert.IsTrue(validator.Validate(null, options).Failures!.Any(value => value.Contains("unique", StringComparison.Ordinal)));
        options.Oidc.Providers["bad id"] = new() { Enabled = false };
        Assert.IsTrue(validator.Validate(null, options).Failures!.Any(value => value.Contains("lowercase", StringComparison.Ordinal)));
        options.Oidc.Providers.Remove("bad id");
        options.Oidc.Providers["google"].RedirectUri = Api + OidcService.ProviderCallback("google");
        var google = options.Oidc.Providers["google"];
        google.Scopes = ["openid", "email"];
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        foreach (var scopes in new[] { Array.Empty<string>(), ["email"], ["email", "openid"], ["openid", "openid"], ["openid", "bad scope"], ["openid", ""] })
        {
            google.Scopes = scopes;
            Assert.IsTrue(validator.Validate(null, options).Failures!.Any(value => value.Contains("Scopes", StringComparison.Ordinal)));
        }
        google.Scopes = null;
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        options.Oidc.Providers["meta"] = new() { Authority = "https://www.facebook.com", ClientId = Client, ClientSecret = Secret,
            RedirectUri = Api + OidcService.ProviderCallback("meta"), AuthorizationEndpoint = "https://www.facebook.com/v27.0/dialog/oauth",
            TokenEndpoint = "https://graph.facebook.com/v27.0/oauth/access_token", JwksUri = "https://www.facebook.com/.well-known/oauth/openid/jwks/",
            ResponseMode = "query", TokenEndpointMethod = "get", ClientAuthenticationMethod = "query" };
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        var meta = options.Oidc.Providers["meta"];
        meta.ClientSecret = null;
        Assert.IsTrue(validator.Validate(null, options).Failures!.Any(value => value.Contains("ClientSecret", StringComparison.Ordinal)));
        meta.SendClientSecret = false;
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        meta.ClientSecret = Secret;
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        meta.ClientSecret = " ";
        Assert.IsTrue(validator.Validate(null, options).Failed);
        meta.ClientSecret = null;
        meta.TokenEndpointMethod = "post";
        Assert.IsTrue(validator.Validate(null, options).Failed);
        meta.ClientAuthenticationMethod = "client_secret_post";
        Assert.IsTrue(validator.Validate(null, options).Failures!.Any(value => value.Contains("ClientSecret", StringComparison.Ordinal)));
        meta.TokenEndpointMethod = "get";
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        meta.ClientAuthenticationMethod = "query";
        meta.TokenEndpoint = null;
        Assert.IsTrue(validator.Validate(null, options).Failures!.Any(value => value.Contains("explicit TokenEndpoint", StringComparison.Ordinal)));
        meta.TokenEndpoint = "https://graph.facebook.com/v27.0/oauth/access_token";
        options.Oidc.Providers["meta"].JwksUri = null;
        Assert.IsTrue(validator.Validate(null, options).Failures!.Any(value => value.Contains("together", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Production_requires_the_same_public_browser_and_callback_origin()
    {
        var environment = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" }).Environment;
        var validator = new TravelOptionsValidator(environment, new ConfigurationBuilder().Build());
        var options = new TravelOptions { BootstrapSecret = "synthetic-bootstrap-secret-for-test-only-0001" };
        options.Oidc = new() { Enabled = true, UiOrigin = options.AllowedOrigins[0], Authority = Authority, ClientId = Client,
            ClientSecret = Secret, RedirectUri = "https://api.travel.jamula.net" + OidcService.CallbackPath };
        Assert.IsTrue(validator.Validate(null, options).Failures!.Any(value => value.Contains("same public origin", StringComparison.Ordinal)));
        options.Oidc.RedirectUri = options.AllowedOrigins[0] + OidcService.CallbackPath;
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        public TokenHandler Tokens { get; }
        private readonly RSA signing = RSA.Create(2048);
        private Host(WebApplication app, TokenHandler tokens) { this.app = app; client = app.GetTestClient(); client.BaseAddress = new Uri(Api); Tokens = tokens; }
        public static async Task<Host> Start(bool enabled = false, string? issuer = null, string clientAuth = "client_secret_post", bool named = false, bool meta = false, bool metaSecret = true, string[]? scopes = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Travel.Api.Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001", ["Travel:AllowedOrigins:0"] = Origin,
                ["Travel:Oidc:Enabled"] = enabled.ToString(), ["Travel:Oidc:Authority"] = Authority, ["Travel:Oidc:ClientId"] = Client,
                ["Travel:Oidc:ClientSecret"] = Secret, ["Travel:Oidc:RedirectUri"] = Api + OidcService.CallbackPath, ["Travel:Oidc:UiOrigin"] = Origin,
                ["Travel:Oidc:Issuer"] = issuer, ["Travel:Oidc:ClientAuthenticationMethod"] = clientAuth
            });
            if (named)
                foreach (var provider in new[] { "microsoft", "google" })
                {
                    var prefix = "Travel:Oidc:Providers:" + provider + ":";
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [prefix + "Authority"] = "https://" + provider + ".travel.test", [prefix + "ClientId"] = provider + "-client",
                        [prefix + "ClientSecret"] = Secret, [prefix + "RedirectUri"] = Api + OidcService.ProviderCallback(provider),
                        [prefix + "DisplayName"] = provider == "microsoft" ? "Microsoft / Hotmail" : "Google / Gmail"
                    });
                }
            if (scopes is not null)
            {
                var prefix = named ? "Travel:Oidc:Providers:google:Scopes:" : "Travel:Oidc:Scopes:";
                for (var index = 0; index < scopes.Length; index++)
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [prefix + index] = scopes[index] });
            }
            if (meta)
            {
                const string prefix = "Travel:Oidc:Providers:meta:";
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [prefix + "Authority"] = "https://www.facebook.com", [prefix + "ClientId"] = "meta-client",
                    [prefix + "ClientSecret"] = metaSecret ? Secret : null, [prefix + "SendClientSecret"] = metaSecret.ToString(),
                    [prefix + "RedirectUri"] = Api + OidcService.ProviderCallback("meta"),
                    [prefix + "AuthorizationEndpoint"] = "https://www.facebook.com/v27.0/dialog/oauth",
                    [prefix + "TokenEndpoint"] = "https://graph.facebook.com/v27.0/oauth/access_token",
                    [prefix + "JwksUri"] = "https://www.facebook.com/.well-known/oauth/openid/jwks/",
                    [prefix + "ResponseMode"] = "query", [prefix + "TokenEndpointMethod"] = "get", [prefix + "ClientAuthenticationMethod"] = "query"
                });
            }
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            var tokens = new TokenHandler();
            if (enabled)
            {
                using var discoveryKey = RSA.Create(2048);
                tokens.Key = discoveryKey.ExportParameters(true);
                foreach (var provider in named ? (meta ? new[] { "microsoft", "google", "meta" } : new[] { "microsoft", "google" }) : new[] { "oidc" })
                builder.Services.PostConfigure<OpenIdConnectOptions>(OidcRegistration.SchemeName(provider), oidc =>
                {
                    var authority = provider == "meta" ? "https://www.facebook.com" : named ? "https://" + provider + ".travel.test" : Authority;
                    oidc.Configuration = new OpenIdConnectConfiguration { Issuer = authority, AuthorizationEndpoint = provider == "meta" ? authority + "/v27.0/dialog/oauth" : authority + "/authorize",
                        TokenEndpoint = provider == "meta" ? "https://graph.facebook.com/v27.0/oauth/access_token" : authority + "/token" };
                    using var publicKey = RSA.Create();
                    publicKey.ImportParameters(new RSAParameters { Modulus = tokens.Key.Value.Modulus, Exponent = tokens.Key.Value.Exponent });
                    oidc.Configuration.SigningKeys.Add(new RsaSecurityKey(publicKey.ExportParameters(false)) { KeyId = "synthetic" });
                    oidc.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(oidc.Configuration);
                    if (provider == "meta" && oidc.BackchannelHttpHandler is DelegatingHandler handler)
                    {
                        handler.InnerHandler!.Dispose();
                        handler.InnerHandler = tokens;
                        oidc.Backchannel = new HttpClient(handler);
                    }
                    else oidc.Backchannel = new HttpClient(tokens);
                });
            }
            var gateway = new TestGateway();
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton<IWorkerGateway>(gateway);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, tokens);
        }
        public string Token(string nonce, string issuer = Authority, string audience = Client, bool wrongSignature = false, bool expired = false, bool unsigned = false, string[]? subjects = null)
        {
            using var rsa = RSA.Create();
            rsa.ImportParameters(wrongSignature ? signing.ExportParameters(true) : Tokens.Key!.Value);
            var claims = (subjects ?? ["synthetic-subject"]).Select(subject => new Claim("sub", subject)).ToList();
            claims.Add(new Claim("nonce", nonce));
            claims.Add(new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64));
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience,
                claims, DateTime.UtcNow.AddMinutes(-5),
                DateTime.UtcNow.AddMinutes(expired ? -1 : 5), unsigned ? null : new SigningCredentials(new RsaSecurityKey(rsa.ExportParameters(true)) { KeyId = "synthetic" }, SecurityAlgorithms.RsaSha256)));
        }
        public DelegatingHandler BasicHandler() => (DelegatingHandler)app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(OidcRegistration.SchemeName("oidc")).BackchannelHttpHandler!;
        public async Task<long> UnlinkCommands() => (await app.Services.GetRequiredService<IWorkerGateway>()
            .Query("SELECT COUNT(*) AS count FROM oidc_continuations WHERE kind='unlink'", [], default)).First!.Value.Number("count");
        public async Task<long> GenerationCount() => (await app.Services.GetRequiredService<IWorkerGateway>()
            .Query("SELECT COUNT(*) AS count FROM oidc_generations", [], default)).First!.Value.Number("count");
        public string ExpiredCookie(string provider, string subject, string user, string session, string flow)
        {
            var protector = app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Travel.Oidc.Link.v1").ToTimeLimitedDataProtector();
            var encoded = protector.Protect(JsonSerializer.Serialize(new { Provider = provider, Subject = subject, User = user, Session = session, Flow = flow }),
                DateTimeOffset.UtcNow.AddMinutes(-1));
            return OidcService.LinkCookie(provider, flow) + "=" + encoded;
        }
        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, bootstrap: true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }
        public async Task<Session> User(Session owner)
            => await User(owner, owner.Trip);
        public async Task<Session> User(Session owner, string trip)
        {
            var invite = await Body(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = trip, role = "viewer" }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", body: new { token = invite.GetProperty("token").GetString(), displayName = "Member" });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var session = SessionFrom(await Body(response), response);
            return session with { Trip = trip };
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
            request.Headers.Add("Origin", Origin);
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-bootstrap-secret-for-test-only-0001");
            return await client.SendAsync(request);
        }
        public async Task<HttpResponseMessage> Callback(HttpResponseMessage start, string state, Session? session = null, bool denied = false, bool correlation = true, string? provider = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, provider is null ? OidcService.CallbackPath : OidcService.ProviderCallback(provider));
            var cookies = start.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0]).ToList();
            if (!correlation) cookies = cookies.Where(cookie => !cookie.StartsWith(".Travel.Oidc.Correlation.", StringComparison.Ordinal)).ToList();
            if (session is not null) cookies.AddRange([$"{Http.SessionCookie}={session.Token}", $"{Http.CsrfCookie}={session.Csrf}"]);
            request.Headers.Add("Cookie", string.Join("; ", cookies));
            request.Headers.Add("Origin", Authority);
            var fields = new Dictionary<string, string> { ["state"] = state };
            if (denied) fields["error"] = "access_denied"; else fields["code"] = "synthetic-code";
            request.Content = new FormUrlEncodedContent(fields);
            return await client.SendAsync(request);
        }
        public async Task<HttpResponseMessage> Complete(Session? member = null, string? cookie = null, string? flow = null, string? provider = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/oidc/complete" + (provider is null ? "" : "/" + provider) +
                (flow is null ? "" : "?flow=" + Uri.EscapeDataString(flow)));
            var cookies = new List<string>();
            if (member is not null)
            {
                cookies.AddRange([$"{Http.SessionCookie}={member.Token}", $"{Http.CsrfCookie}={member.Csrf}"]);
                request.Headers.Add(Http.CsrfHeader, member.Csrf);
            }
            if (cookie is not null) cookies.Add(cookie.Split(';')[0]);
            if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
            request.Headers.Add("Origin", Origin);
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

    private sealed class TokenHandler : HttpMessageHandler
    {
        public RSAParameters? Key { get; set; }
        public string? IdToken { get; set; }
        public int Calls { get; private set; }
        public Dictionary<string, string>? Form { get; private set; }
        public string? Authorization { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Method = request.Method;
            Assert.IsTrue(request.RequestUri!.GetLeftPart(UriPartial.Path) is Authority + "/token" or "https://microsoft.travel.test/token" or "https://google.travel.test/token" or "https://graph.facebook.com/v27.0/oauth/access_token");
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Form = QueryHelpers.ParseQuery(request.Method == HttpMethod.Get ? request.RequestUri.Query : Body ?? "").ToDictionary(item => item.Key, item => item.Value.ToString());
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id_token = IdToken, access_token = "synthetic-access", token_type = "Bearer", expires_in = 300 }) };
        }
    }
}
