using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TravelOptionsCoverageTests
{
    private const string Secret = "synthetic-options-bootstrap-secret-for-tests";
    private const string Origin = "https://travel.test";
    private const string Issuer = "https://issuer.test/tenant";

    [TestMethod]
    public void Validate_TripIt_rejects_invalid_credentials_callback_and_revocation_but_accepts_explicit_https()
    {
        var options = Options();
        options.TripIt = new() { Enabled = true, ConsumerKey = "key", ConsumerSecret = "secret",
            CallbackUrl = Origin + "/api/v1/integrations/tripit/callback", TokenProtectionKey = Convert.ToBase64String(new byte[32]),
            RevocationUrl = "https://api.tripit.com/oauth/revoke" };
        Assert.IsTrue(Validator().Validate(null, options).Succeeded);
        options.TripIt.RevocationUrl = null;
        Assert.IsTrue(Validator().Validate(null, options).Succeeded);
        foreach (var key in new string?[] { null, " ", new('x', 257) })
        {
            options.TripIt.ConsumerKey = key;
            Assert.Contains("Travel:TripIt:ConsumerKey and ConsumerSecret must be configured when enabled.", Validator().Validate(null, options).Failures!);
        }
        options.TripIt.ConsumerKey = "key";
        options.TripIt.ConsumerSecret = new string('x', 4097);
        options.TripIt.TokenProtectionKey = "invalid";
        foreach (var callback in new[] { "http://travel.test/api/v1/integrations/tripit/callback",
            "https://user@travel.test/api/v1/integrations/tripit/callback", Origin + "/api/v1/integrations/tripit/callback?private",
            Origin + "/api/v1/integrations/tripit/callback#private", Origin + "/wrong" })
        {
            options.TripIt.CallbackUrl = callback;
            var result = Validator().Validate(null, options);
            Assert.Contains("Travel:TripIt:ConsumerKey and ConsumerSecret must be configured when enabled.", result.Failures!);
            Assert.Contains("Travel:TripIt:TokenProtectionKey must be a protected base64-encoded 32-byte key.", result.Failures!);
            Assert.Contains("Travel:TripIt:CallbackUrl must be HTTPS and end in /api/v1/integrations/tripit/callback.", result.Failures!);
        }
        foreach (var url in new[] { "http://api.tripit.com/oauth/revoke", "https://other.test/oauth/revoke",
            "https://user@api.tripit.com/oauth/revoke", "https://api.tripit.com/oauth/revoke?private",
            "https://api.tripit.com/oauth/revoke#private", "https://api.tripit.com/v1/revoke" })
        {
            options.TripIt.RevocationUrl = url;
            Assert.Contains("Travel:TripIt:RevocationUrl must be an explicit HTTPS api.tripit.com OAuth endpoint without query or fragment.",
                Validator().Validate(null, options).Failures!);
        }
    }

    [TestMethod]
    public void Validate_Oidc_checks_provider_inventory_scopes_and_explicit_endpoint_invariants()
    {
        var options = Options();
        options.Oidc = new() { Enabled = true, UiOrigin = Origin, Providers = new() { ["google"] = Provider("google") } };
        Assert.IsTrue(Validator().Validate(null, options).Succeeded);
        options.Oidc.Providers.Clear();
        Assert.IsTrue(Validator().Validate(null, options).Failed);
        options.Oidc.Providers["google"] = new() { Enabled = false };
        Assert.Contains("Travel:Oidc:Providers must contain between 1 and 32 entries and at least one enabled provider.",
            Validator().Validate(null, options).Failures!);
        options.Oidc.Providers["google"] = Provider("google");
        var provider = options.Oidc.Providers["google"];
        provider.DisplayName = "bad\nname";
        provider.Authority = "https://user@issuer.test";
        provider.Issuer = "https://issuer.test?private";
        provider.AuthorizationEndpoint = "https://user@issuer.test/auth";
        provider.TokenEndpoint = null;
        provider.JwksUri = null;
        provider.ResponseMode = "fragment";
        provider.TokenEndpointMethod = "put";
        provider.ClientId = "";
        provider.ClientSecret = " ";
        provider.RedirectUri = Origin + "/wrong";
        provider.ClientAuthenticationMethod = "invalid";
        provider.Scopes = ["profile", "openid"];
        var failures = Validator().Validate(null, options).Failures!.ToArray();
        foreach (var prefix in new[] { "display names", "Authority", "explicit endpoints", "ResponseMode", "TokenEndpointMethod",
            "Scopes", "explicit protocol", "ClientId", "ClientSecret", "RedirectUri", "ClientAuthenticationMethod" })
            Assert.IsTrue(failures.Any(value => value.Contains(prefix, StringComparison.Ordinal)), prefix);
        provider = options.Oidc.Providers["google"] = Provider("google");
        provider.TokenEndpointMethod = "get";
        provider.TokenEndpoint = null;
        provider.ClientAuthenticationMethod = "query";
        var get = Validator().Validate(null, options).Failures!.ToArray();
        Assert.IsTrue(get.Any(value => value.Contains("GET token exchange requires", StringComparison.Ordinal)));
        Assert.IsTrue(get.Any(value => value.Contains("query client authentication", StringComparison.Ordinal)) == false);
        provider.TokenEndpoint = "https://issuer.test/token";
        provider.ClientAuthenticationMethod = "client_secret_post";
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("get token exchange must use query", StringComparison.Ordinal)));
        provider.SendClientSecret = false;
        provider.ClientSecret = null;
        provider.AuthorizationEndpoint = "https://issuer.test/auth";
        provider.JwksUri = "https://issuer.test/keys";
        Assert.IsTrue(Validator().Validate(null, options).Succeeded);
        provider.ClientSecret = " ";
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("ClientSecret must", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Validate_Oidc_rejects_duplicate_redirects_cross_origin_and_invalid_inventory()
    {
        var options = Options();
        options.Oidc = new() { Enabled = true, UiOrigin = Origin, Providers = new() { ["google"] = Provider("google"), ["microsoft"] = Provider("microsoft") } };
        options.Oidc.Providers["microsoft"].RedirectUri = options.Oidc.Providers["google"].RedirectUri;
        var failures = Validator().Validate(null, options).Failures!.ToArray();
        Assert.IsTrue(failures.Any(value => value.Contains("unique per provider", StringComparison.Ordinal)));
        Assert.IsTrue(failures.Any(value => value.Contains("exact /api/v1/auth", StringComparison.Ordinal)));
        options.Oidc.Providers["microsoft"].RedirectUri = "https://other.test/api/v1/auth/oidc/callback/microsoft";
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("same public origin", StringComparison.Ordinal)));
        options.Oidc.Providers.Clear();
        for (var index = 0; index < 33; index++) options.Oidc.Providers["provider" + index] = Provider("provider" + index);
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("between 1 and 32", StringComparison.Ordinal)));
        options.Oidc.Providers.Clear();
        options.Oidc.Providers["Bad"] = Provider("Bad");
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("stable lowercase", StringComparison.Ordinal)));
        options.Oidc.UiOrigin = "https://unlisted.test";
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("exact allowlisted", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Validate_Mcp_rejects_unmapped_or_conflicting_scope_grants_and_invalid_issuers()
    {
        var options = Mcp();
        options.McpOAuthIssuers = [new() { Issuer = Issuer, JwksUri = "https://issuer.test/keys", TokenAudience = "11111111-2222-4333-8444-555555555555",
            ScopeGrants = new() { ["travel:read"] = "read", ["custom"] = "write" }, ScopeMappings = [new() { Scope = "another", Grant = "read" }],
            Algorithms = ["RS256", "ES256"] }];
        options.McpOAuthScopes = ["travel:read", "custom", "another"];
        Assert.IsTrue(Validator().Validate(null, options).Succeeded);
        options.McpOAuthScopes = ["unmapped"];
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("built-in MCP scopes", StringComparison.Ordinal)));
        options.McpOAuthScopes = ["travel:read"];
        var issuer = options.McpOAuthIssuers[0];
        issuer.ScopeGrants["travel:read"] = "write";
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("explicit scope grants", StringComparison.Ordinal)));
        issuer.ScopeGrants["travel:read"] = "read";
        issuer.ScopeMappings = [new() { Scope = "custom", Grant = "read" }];
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("explicit scope grants", StringComparison.Ordinal)));
        issuer.ScopeMappings = [new() { Scope = "scope", Grant = "invalid" }];
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("explicit scope grants", StringComparison.Ordinal)));
        issuer.ScopeMappings = [];
        issuer.JwksUri = "http://issuer.test/keys";
        issuer.TokenAudience = "not-a-uri";
        issuer.Algorithms = ["none", "RS256", "RS256"];
        options.McpOAuthIssuers = [issuer, issuer];
        Assert.IsTrue(Validator().Validate(null, options).Failures!.Any(value => value.Contains("distinct advertised issuers", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Validate_general_configuration_rejects_insecure_or_incompatible_environment_values()
    {
        var options = Options();
        options.DataProvider = "invalid";
        options.ReminderSchedulingHost = "invalid";
        options.CosmosDatabase = "";
        options.CosmosContainer = new string('x', 256);
        options.CosmosEndpoint = "https://user@cosmos.test";
        options.AllowedOrigins = [Origin + "/path", Origin + "?private", Origin + "#private", "http://remote.test"];
        options.OtelEndpoint = "http://remote.test";
        options.FeedbackGatewayUrl = "https://travel-feedback.internal";
        options.FeedbackOrigin = Origin + "/wrong";
        options.McpPublicOrigin = Origin + "/wrong";
        options.McpAuthorizationServers = [Issuer, Issuer];
        options.McpOAuthScopes = ["bad scope"];
        options.McpOAuthAudience = Origin + "/wrong";
        options.McpOAuthGatewayUrl = "http://travel-mcp-oauth.internal";
        var failures = Validator().Validate(null, options).Failures!.ToArray();
        foreach (var prefix in new[] { "DataProvider", "ReminderSchedulingHost", "CosmosDatabase", "CosmosEndpoint",
            "AllowedOrigins", "OtelEndpoint", "FeedbackGatewayUrl", "FeedbackOrigin", "McpPublicOrigin",
            "McpAuthorizationServers", "McpOAuthScopes", "McpOAuthAudience", "McpOAuthGatewayUrl" })
            Assert.IsTrue(failures.Any(value => value.Contains(prefix, StringComparison.Ordinal)), prefix);
        options = Options();
        options.DataProvider = "worker";
        options.GatewayUrl = "http://localhost:8788";
        Assert.IsTrue(Validator().Validate(null, options).Failed);
        Assert.IsTrue(Validator("Development").Validate(null, options).Succeeded);
        options.FeedbackGatewayUrl = "http://localhost:8789";
        options.McpOAuthGatewayUrl = "http://localhost:8790";
        options.AllowedOrigins = ["http://localhost:5000"];
        options.CosmosEndpoint = "http://localhost:8081";
        Assert.IsTrue(Validator("Development").Validate(null, options).Succeeded);
        options.McpOAuthGatewayUrl = "http://localhost:8790?private";
        Assert.IsTrue(Validator("Development").Validate(null, options).Failed);
    }

    private static TravelOptions Options() => new() { BootstrapSecret = Secret, AllowedOrigins = [Origin] };
    private static TravelOptions Mcp() => new() { BootstrapSecret = Secret, McpPublicOrigin = Origin, McpAuthorizationServers = [Issuer],
        McpOAuthAudience = Origin };
    private static OidcProviderOptions Provider(string name) => new() { Authority = "https://issuer.test", ClientId = "synthetic",
        ClientSecret = "synthetic", RedirectUri = Origin + "/api/v1/auth/oidc/callback/" + name };
    private static TravelOptionsValidator Validator(string environment = "Production") =>
        new(new HostingEnvironment { EnvironmentName = environment }, new ConfigurationBuilder().Build());
}
