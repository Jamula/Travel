using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapSurfaceTests
{
    private const string Secret = "synthetic-bootstrap-secret-for-test-only-0001";
    private const string Origin = "https://travel.test";
    private static readonly byte[] ProtectionKey = new byte[32];

    [TestMethod]
    public void Validator_rejects_tripit_gateway_cosmos_and_origin_failures_and_accepts_the_nearby_success_path()
    {
        Expect("Production", Baseline(), null);
        Expect("Development", Baseline(), null);

        var missingKey = TripIt();
        missingKey.ConsumerKey = " ";
        Expect("Production", With(Baseline(), options => options.TripIt = missingKey), "ConsumerKey");
        var longKey = TripIt();
        longKey.ConsumerKey = new string('k', 257);
        Expect("Production", With(Baseline(), options => options.TripIt = longKey), "ConsumerKey");
        var longSecret = TripIt();
        longSecret.ConsumerSecret = new string('s', 4097);
        Expect("Production", With(Baseline(), options => options.TripIt = longSecret), "ConsumerSecret");
        foreach (var callback in new[]
        {
            "http://travel.test/api/v1/integrations/tripit/callback",
            "https://user:pass@travel.test/api/v1/integrations/tripit/callback",
            "https://travel.test/api/v1/integrations/tripit/callback?x=1",
            "https://travel.test/api/v1/integrations/tripit/callback#fragment",
            "https://travel.test/callback"
        })
        {
            var broken = TripIt();
            broken.CallbackUrl = callback;
            Expect("Production", With(Baseline(), options => options.TripIt = broken), "CallbackUrl");
        }
        var badKey = TripIt();
        badKey.TokenProtectionKey = "not-base64";
        Expect("Production", With(Baseline(), options => options.TripIt = badKey), "TokenProtectionKey");
        foreach (var revocation in new[]
        {
            "http://api.tripit.com/oauth/revoke",
            "https://example.test/oauth/revoke",
            "https://user@api.tripit.com/oauth/revoke",
            "https://api.tripit.com/oauth/revoke?x=1",
            "https://api.tripit.com/oauth/revoke#x",
            "https://api.tripit.com/revoke"
        })
        {
            var broken = TripIt();
            broken.RevocationUrl = revocation;
            Expect("Production", With(Baseline(), options => options.TripIt = broken), "RevocationUrl");
        }
        var tripIt = TripIt();
        tripIt.RevocationUrl = null;
        Expect("Production", With(Baseline(), options => options.TripIt = tripIt), null);
        Expect("Production", With(Baseline(), options => options.TripIt = TripIt()), null);

        Expect("Production", With(Baseline(), options => options.BootstrapSecret = "short"), "BootstrapSecret");
        Expect("Production", With(Baseline(), options => options.BootstrapSecret = "   "), "BootstrapSecret");
        Expect("Production", With(Baseline(), options => options.DataProvider = "sql"), "DataProvider");
        Expect("Production", With(Baseline(), options => options.DataProvider = "worker"), null);
        Expect("Production", With(Baseline(), options => options.ReminderSchedulingHost = "cron"), "ReminderSchedulingHost");
        Expect("Production", With(Baseline(), options => options.ReminderSchedulingHost = TravelOptions.StandaloneSchedulingHost), null);
        Expect("Production", With(Baseline(), options => options.ReminderSchedulingHost = TravelOptions.AzureFunctionsSchedulingHost), null);

        Expect("Production", With(Baseline(), options => { options.DataProvider = "worker"; options.GatewayUrl = "not a uri"; }), "GatewayUrl");
        Expect("Production", With(Baseline(), options => { options.DataProvider = "worker"; options.GatewayUrl = "ftp://travel-data.internal"; }), "GatewayUrl");
        Expect("Production", With(Baseline(), options => { options.DataProvider = "worker"; options.GatewayUrl = "http://evil.test"; }), "GatewayUrl");
        Expect("Development", With(Baseline(), options => { options.DataProvider = "worker"; options.GatewayUrl = "http://evil.test"; }), "GatewayUrl");
        Expect("Development", With(Baseline(), options => { options.DataProvider = "worker"; options.GatewayUrl = "http://127.0.0.1:9/"; }), null);
        Expect("Production", With(Baseline(), options => { options.DataProvider = "worker"; options.GatewayUrl = TravelOptions.DefaultGateway; }), null);

        Expect("Production", With(Baseline(), options => options.CosmosDatabase = " "), "CosmosDatabase");
        Expect("Production", With(Baseline(), options => options.CosmosContainer = new string('c', 256)), "CosmosContainer");
        Expect("Production", With(Baseline(), options => options.CosmosDatabase = "travel"), null);
        Expect("Production", With(Baseline(), options => options.CosmosEndpoint = "not a uri"), "CosmosEndpoint");
        Expect("Production", With(Baseline(), options => options.CosmosEndpoint = "https://user@cosmos.example.test"), "CosmosEndpoint");
        Expect("Production", With(Baseline(), options => options.CosmosEndpoint = "http://127.0.0.1:8081"), "CosmosEndpoint");
        Expect("Development", With(Baseline(), options => options.CosmosEndpoint = "http://example.test"), "CosmosEndpoint");
        Expect("Development", With(Baseline(), options => options.CosmosEndpoint = "http://127.0.0.1:8081"), null);
        Expect("Production", With(Baseline(), options => options.CosmosEndpoint = "https://cosmos.example.test"), null);

        var emulator = "AccountEndpoint=https://localhost:8081/;AccountKey=synthetic";
        var remote = "AccountEndpoint=https://example.documents.azure.com:443/;AccountKey=synthetic";
        Expect("Development", Baseline(), null, Configuration("ConnectionStrings:cosmos", emulator));
        Expect("Development", Baseline(), "CosmosConnectionString", Configuration("ConnectionStrings:cosmos", remote));
        Expect("Production", With(Baseline(), options => options.CosmosConnectionString = emulator), "CosmosConnectionString");
        Expect("Development", With(Baseline(), options => options.CosmosConnectionString = "not a connection"), "CosmosConnectionString");

        Expect("Production", With(Baseline(), options => options.AllowedOrigins = []), "AllowedOrigins");
        foreach (var origin in new[] { "notauri", "https://travel.test/app", "https://travel.test?x=1", "https://travel.test#x", "https://user@travel.test", "http://127.0.0.1:5173" })
            Expect("Production", With(Baseline(), options => options.AllowedOrigins = [origin]), "AllowedOrigins");
        Expect("Development", With(Baseline(), options => options.AllowedOrigins = ["http://127.0.0.1:5173"]), null);
        Expect("Production", With(Baseline(), options => options.OtelEndpoint = "http://evil.test"), "OtelEndpoint");
        Expect("Production", With(Baseline(), options => options.OtelEndpoint = "https://otel.example.test"), null);
        Expect("Production", With(Baseline(), options => options.OtelEndpoint = "http://127.0.0.1:4318"), null);
        Expect("Production", With(Baseline(), options => options.OtelEndpoint = "http://travel-otel.internal"), null);

        Expect("Production", With(Baseline(), options => options.FeedbackGatewayUrl = "https://travel-feedback.internal"), "FeedbackGatewayUrl");
        Expect("Production", With(Baseline(), options => options.FeedbackGatewayUrl = "http://127.0.0.1:9"), "FeedbackGatewayUrl");
        Expect("Production", With(Baseline(), options => options.FeedbackGatewayUrl = "http://user@travel-feedback.internal"), "FeedbackGatewayUrl");
        Expect("Production", With(Baseline(), options => options.FeedbackGatewayUrl = "http://travel-feedback.internal"), null);
        Expect("Development", With(Baseline(), options => options.FeedbackGatewayUrl = "http://evil.test"), "FeedbackGatewayUrl");
        Expect("Development", With(Baseline(), options => options.FeedbackGatewayUrl = "http://127.0.0.1:9"), null);
        Expect("Development", With(Baseline(), options => options.FeedbackGatewayUrl = "http://travel-feedback.internal"), null);
        Expect("Production", With(Baseline(), options => options.FeedbackOrigin = "https://travel.test/app"), "FeedbackOrigin");
        Expect("Production", With(Baseline(), options => options.FeedbackOrigin = "http://127.0.0.1:5173"), "FeedbackOrigin");
        Expect("Development", With(Baseline(), options => options.FeedbackOrigin = "http://127.0.0.1:5173"), null);
        Expect("Production", With(Baseline(), options => options.FeedbackOrigin = Origin), null);
    }

    [TestMethod]
    public void Validator_rejects_oidc_mcp_and_pdf_branches_and_accepts_explicit_success_configurations()
    {
        Expect("Production", With(Baseline(), options => options.Oidc.Enabled = true), "UiOrigin");
        Expect("Production", With(Baseline(), options => { options.Oidc.Enabled = true; options.Oidc.UiOrigin = "https://other.test"; }), "UiOrigin");
        Expect("Production", With(Baseline(), options => { options.Oidc.Enabled = true; options.Oidc.UiOrigin = Origin + "/app"; }), "UiOrigin");
        var disabled = Provider("oidc");
        disabled.Enabled = false;
        Expect("Production", Oidc(disabled), "at least one enabled");
        var many = new Dictionary<string, OidcProviderOptions>(StringComparer.Ordinal);
        for (var index = 0; index < 33; index++) many["p" + index.ToString("00")] = Provider("p" + index.ToString("00"));
        Expect("Production", With(Baseline(), options => { options.Oidc.Enabled = true; options.Oidc.UiOrigin = Origin; options.Oidc.Providers = many; }), "32");

        var invalidKey = Provider("oidc");
        Expect("Production", Oidc(invalidKey, "OIDC"), "lowercase");
        var skipped = Provider("skip");
        skipped.Enabled = false;
        skipped.Authority = "not-a-url";
        skipped.ClientId = "";
        Expect("Production", Oidc(Provider("oidc"), extra: ("skip", skipped)), null);
        var blankName = Provider("oidc");
        blankName.DisplayName = " ";
        Expect("Production", Oidc(blankName), "display names");
        var controlName = Provider("oidc");
        controlName.DisplayName = "bad\nname";
        Expect("Production", Oidc(controlName), "display names");
        var named = Provider("oidc");
        named.DisplayName = "Synthetic provider";
        Expect("Production", Oidc(named), null);

        var badAuthority = Provider("oidc");
        badAuthority.Authority = "http://id.travel.test";
        Expect("Production", Oidc(badAuthority), "Authority");
        var badIssuer = Provider("oidc");
        badIssuer.Issuer = "https://user@id.travel.test";
        Expect("Production", Oidc(badIssuer), "Issuer");
        Expect("Development", Oidc(new OidcProviderOptions
        {
            Enabled = true, Authority = "http://127.0.0.1:8080", ClientId = "synthetic-client", ClientSecret = "synthetic-client-secret",
            RedirectUri = "http://127.0.0.1:8080" + OidcService.CallbackPath
        }, origins: ["http://127.0.0.1:8080"]), null);

        var badEndpoint = Provider("oidc");
        badEndpoint.AuthorizationEndpoint = "http://id.travel.test/authorize";
        badEndpoint.TokenEndpoint = "https://id.travel.test/token";
        badEndpoint.JwksUri = "https://id.travel.test/jwks";
        Expect("Production", Oidc(badEndpoint), "explicit endpoints");
        var partial = Provider("oidc");
        partial.AuthorizationEndpoint = "https://id.travel.test/authorize";
        Expect("Production", Oidc(partial), "explicit protocol");
        var explicitProvider = Provider("google");
        explicitProvider.AuthorizationEndpoint = "https://id.travel.test/authorize";
        explicitProvider.TokenEndpoint = "https://id.travel.test/token";
        explicitProvider.JwksUri = "https://id.travel.test/jwks";
        explicitProvider.ResponseMode = "query";
        explicitProvider.RedirectUri = Origin + OidcService.ProviderCallback("google");
        Expect("Production", Oidc(explicitProvider, "google"), null);
        var badMode = Provider("oidc");
        badMode.ResponseMode = "fragment";
        Expect("Production", Oidc(badMode), "ResponseMode");
        var badMethod = Provider("oidc");
        badMethod.TokenEndpointMethod = "put";
        Expect("Production", Oidc(badMethod), "TokenEndpointMethod");
        var missingToken = Provider("oidc");
        missingToken.TokenEndpointMethod = "get";
        Expect("Production", Oidc(missingToken), "GET token");
        var secretOnGet = Provider("oidc");
        secretOnGet.TokenEndpointMethod = "get";
        secretOnGet.TokenEndpoint = "https://id.travel.test/token";
        secretOnGet.AuthorizationEndpoint = "https://id.travel.test/authorize";
        secretOnGet.JwksUri = "https://id.travel.test/jwks";
        Expect("Production", Oidc(secretOnGet), "query client authentication");
        var queryWithoutGet = Provider("oidc");
        queryWithoutGet.ClientAuthenticationMethod = "query";
        Expect("Production", Oidc(queryWithoutGet), "only valid with GET");
        var pkce = Provider("oidc");
        pkce.TokenEndpointMethod = "get";
        pkce.SendClientSecret = false;
        pkce.ClientSecret = null;
        pkce.TokenEndpoint = "https://id.travel.test/token";
        pkce.AuthorizationEndpoint = "https://id.travel.test/authorize";
        pkce.JwksUri = "https://id.travel.test/jwks";
        Expect("Production", Oidc(pkce), null);
        var badScopes = Provider("oidc");
        badScopes.Scopes = ["profile"];
        Expect("Production", Oidc(badScopes), "Scopes");
        var duplicateScopes = Provider("oidc");
        duplicateScopes.Scopes = ["openid", "openid"];
        Expect("Production", Oidc(duplicateScopes), "Scopes");
        var goodScopes = Provider("oidc");
        goodScopes.Scopes = ["openid", "profile"];
        Expect("Production", Oidc(goodScopes), null);
        var missingClient = Provider("oidc");
        missingClient.ClientId = " ";
        Expect("Production", Oidc(missingClient), "ClientId");
        var longClient = Provider("oidc");
        longClient.ClientId = new string('c', 257);
        Expect("Production", Oidc(longClient), "ClientId");
        var missingSecret = Provider("oidc");
        missingSecret.ClientSecret = " ";
        Expect("Production", Oidc(missingSecret), "ClientSecret");
        var badRedirect = Provider("oidc");
        badRedirect.RedirectUri = Origin + "/callback";
        Expect("Production", Oidc(badRedirect), "RedirectUri");
        var crossOrigin = Provider("oidc");
        crossOrigin.RedirectUri = "https://api.travel.test" + OidcService.CallbackPath;
        Expect("Production", Oidc(crossOrigin), "same public origin");
        Expect("Development", Oidc(crossOrigin), null);
        var legacy = Provider("oidc");
        legacy.RedirectUri = Origin + OidcService.CallbackPath;
        var duplicate = Provider("google");
        duplicate.RedirectUri = legacy.RedirectUri;
        Expect("Production", Oidc(legacy, extra: ("google", duplicate)), "unique");
        var badAuth = Provider("oidc");
        badAuth.ClientAuthenticationMethod = "none";
        Expect("Production", Oidc(badAuth), "ClientAuthenticationMethod");
        var basic = Provider("oidc");
        basic.ClientAuthenticationMethod = "client_secret_basic";
        Expect("Production", Oidc(basic), null);

        Expect("Production", With(Baseline(), options => options.McpPublicOrigin = "http://travel.test"), "McpPublicOrigin");
        Expect("Production", With(Baseline(), options => options.McpPublicOrigin = Origin + "/mcp"), "McpPublicOrigin");
        Expect("Development", With(Baseline(), options => options.McpPublicOrigin = "http://127.0.0.1:8080"), null);
        Expect("Production", With(Baseline(), options => options.McpPublicOrigin = Origin), null);
        Expect("Production", With(Baseline(), options => options.McpAuthorizationServers = [Origin, Origin]), "McpAuthorizationServers");
        Expect("Production", With(Baseline(), options => options.McpAuthorizationServers = ["https://user@issuer.test"]), "McpAuthorizationServers");
        Expect("Development", With(Baseline(), options => options.McpAuthorizationServers = ["http://127.0.0.1:8080"]), "McpPublicOrigin is required");
        Expect("Production", With(Baseline(), options => { options.McpPublicOrigin = Origin; options.McpAuthorizationServers = [Issuer]; }), null);
        Expect("Production", With(Baseline(), options => options.McpOAuthScopes = [""]), "McpOAuthScopes");
        Expect("Production", With(Baseline(), options => options.McpOAuthScopes = ["read write"]), "McpOAuthScopes");
        Expect("Production", With(Baseline(), options => options.McpOAuthScopes = ["travel:read", "travel:read"]), "McpOAuthScopes");
        Expect("Production", With(Baseline(), options => { options.McpPublicOrigin = Origin; options.McpAuthorizationServers = [Issuer]; options.McpOAuthScopes = ["travel:read"]; }), null);
        Expect("Production", With(Baseline(), options => { options.McpPublicOrigin = Origin; options.McpAuthorizationServers = [Issuer]; options.McpOAuthScopes = ["custom"]; }), "built-in MCP scopes");
        var mapped = Baseline();
        mapped.McpPublicOrigin = Origin;
        mapped.McpAuthorizationServers = [Issuer];
        mapped.McpOAuthScopes = ["custom"];
        mapped.McpOAuthAudience = Origin + "/mcp";
        mapped.McpOAuthIssuers = [new McpOAuthIssuerOptions { Issuer = Issuer, ScopeGrants = new Dictionary<string, string> { ["custom"] = "read" } }];
        Expect("Production", mapped, null);
        Expect("Production", With(Baseline(), options => options.McpOAuthAudience = Origin + "/mcp"), "McpOAuthAudience");
        Expect("Production", With(Baseline(), options => { options.McpPublicOrigin = Origin; options.McpAuthorizationServers = [Issuer]; options.McpOAuthAudience = Origin + "/other"; }), "McpOAuthAudience");
        Expect("Production", With(Baseline(), options => { options.McpPublicOrigin = Origin; options.McpAuthorizationServers = [Issuer]; options.McpOAuthAudience = Origin; }), null);

        var blankIssuer = IssuerOptions();
        blankIssuer.Issuer = " ";
        Expect("Production", McpIssuers(blankIssuer), "McpOAuthIssuers");
        var unknownIssuer = IssuerOptions();
        unknownIssuer.Issuer = "https://other.test";
        Expect("Production", McpIssuers(unknownIssuer), "McpOAuthIssuers");
        var badJwks = IssuerOptions();
        badJwks.JwksUri = "http://issuer.test/jwks";
        Expect("Production", McpIssuers(badJwks), "McpOAuthIssuers");
        var badAudience = IssuerOptions();
        badAudience.TokenAudience = "not a uri";
        Expect("Production", McpIssuers(badAudience), "McpOAuthIssuers");
        var badAlgorithm = IssuerOptions();
        badAlgorithm.Algorithms = ["none"];
        Expect("Production", McpIssuers(badAlgorithm), "McpOAuthIssuers");
        var duplicateAlgorithm = IssuerOptions();
        duplicateAlgorithm.Algorithms = ["RS256", "RS256"];
        Expect("Production", McpIssuers(duplicateAlgorithm), "McpOAuthIssuers");
        Expect("Production", McpIssuers(IssuerOptions(), IssuerOptions()), "McpOAuthIssuers");
        var missingAudience = McpIssuers(IssuerOptions());
        missingAudience.McpOAuthAudience = null;
        Expect("Production", missingAudience, "McpOAuthIssuers");
        var nullGrants = IssuerOptions();
        nullGrants.ScopeGrants = null!;
        Expect("Production", McpIssuers(nullGrants), "McpOAuthIssuers");
        var tooMany = IssuerOptions();
        tooMany.ScopeGrants = Enumerable.Range(0, 65).ToDictionary(index => "scope" + index, _ => "read");
        Expect("Production", McpIssuers(tooMany), "McpOAuthIssuers");
        var builtInMismatch = IssuerOptions();
        builtInMismatch.ScopeGrants = new Dictionary<string, string> { ["travel:read"] = "write" };
        Expect("Production", McpIssuers(builtInMismatch), "McpOAuthIssuers");
        Expect("Production", McpIssuers(IssuerOptions()), null);
        Expect("Development", McpIssuers([new McpOAuthIssuerOptions { Issuer = Issuer, JwksUri = "http://127.0.0.1:8080/jwks", TokenAudience = Guid.NewGuid().ToString("D") }], "Development"), null);

        Expect("Production", With(Baseline(), options => options.McpOAuthGatewayUrl = "http://travel-mcp-oauth.internal"), "McpOAuthGatewayUrl");
        Expect("Production", With(Baseline(), options => { options.DataProvider = "worker"; options.McpOAuthGatewayUrl = "http://127.0.0.1:9"; }), "McpOAuthGatewayUrl");
        Expect("Production", With(Baseline(), options => { options.DataProvider = "worker"; options.McpOAuthGatewayUrl = "http://travel-mcp-oauth.internal"; }), null);
        Expect("Development", With(Baseline(), options => { options.DataProvider = "worker"; options.McpOAuthGatewayUrl = "http://127.0.0.1:9/"; }), null);
        Expect("Production", With(Baseline(), options => options.PdfImport = new() { AzureEnabled = true, AzureEndpoint = "http://pdf.test" }), "AzureEndpoint");
        Expect("Production", With(Baseline(), options => options.PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test/path" }), "AzureEndpoint");
        Expect("Production", With(Baseline(), options => options.PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test" }), null);
        Expect("Production", With(Baseline(), options => options.PdfImport = new() { AllowOwnerApprovedRealDocuments = true }), "AllowOwnerApprovedRealDocuments");
        Expect("Production", With(Baseline(), options => options.PdfImport = new() { AzureEnabled = true, AllowOwnerApprovedRealDocuments = true, AzureEndpoint = "https://pdf.test" }), null);
    }

    [TestMethod]
    public void Scope_grants_merge_conflicts_and_null_mappings()
    {
        var empty = new McpOAuthIssuerOptions().EffectiveScopeGrants();
        Assert.HasCount(0, empty);
        var conflict = new McpOAuthIssuerOptions
        {
            ScopeGrants = new Dictionary<string, string> { ["custom"] = "read" },
            ScopeMappings = [new() { Scope = "custom", Grant = "write" }]
        }.EffectiveScopeGrants();
        Assert.HasCount(0, conflict);
        var missing = new McpOAuthIssuerOptions { ScopeMappings = [null!] }.EffectiveScopeGrants();
        Assert.HasCount(0, missing);
        var merged = new McpOAuthIssuerOptions
        {
            ScopeGrants = new Dictionary<string, string> { ["custom"] = "read" },
            ScopeMappings = [new() { Scope = "other", Grant = "write" }]
        }.EffectiveScopeGrants();
        Assert.AreEqual("read", merged["custom"]);
        Assert.AreEqual("write", merged["other"]);
    }

    [TestMethod]
    public void Public_contracts_cover_invalid_and_success_branches()
    {
        Assert.AreEqual("email", IntegrationContracts.Kind(IntegrationKind.Email));
        Assert.AreEqual("credit-card", IntegrationContracts.Kind(IntegrationKind.CreditCard));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => IntegrationContracts.Kind((IntegrationKind)99));
        Assert.AreEqual(IntegrationKind.Loyalty, IntegrationContracts.ParseKind("loyalty"));
        Assert.IsNull(IntegrationContracts.ParseKind("unknown"));
        Assert.AreEqual("cancelled", IntegrationContracts.Status(IntegrationEventStatus.Cancelled));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => IntegrationContracts.Status((IntegrationEventStatus)99));
        Assert.AreEqual(IntegrationEventStatus.Conflicted, IntegrationContracts.ParseStatus("conflicted"));
        Assert.ThrowsExactly<FormatException>(() => IntegrationContracts.ParseStatus("nope"));
        Assert.AreEqual("rate_limited", IntegrationContracts.FailureCode(IntegrationFailure.RateLimited));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => IntegrationContracts.FailureCode((IntegrationFailure)99));
        Assert.IsFalse(IntegrationContracts.ValidIdentifier(null));
        Assert.IsFalse(IntegrationContracts.ValidIdentifier("bad id"));
        Assert.IsTrue(IntegrationContracts.ValidIdentifier("synthetic-provider"));
        Assert.IsFalse(IntegrationContracts.ValidReference(""));
        Assert.IsTrue(IntegrationContracts.ValidReference("synthetic/reference"));
        Assert.IsFalse(IntegrationContracts.ValidKind((IntegrationKind)99));
        Assert.IsFalse(IntegrationContracts.ValidEvent(null));
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var valid = Event(now);
        Assert.IsTrue(IntegrationContracts.ValidEvent(valid));
        Assert.IsFalse(IntegrationContracts.ValidEvent(valid with { Sequence = 0 }));
        Assert.AreEqual(IntegrationFailure.InvalidRequest, IntegrationContracts.SuggestionFailure(new(IntegrationKind.Email, "bad id", IntegrationSuggestionType.Benefit)));
        Assert.AreEqual(IntegrationFailure.InvalidRequest, IntegrationContracts.SuggestionFailure(new(IntegrationKind.Email, "synthetic", IntegrationSuggestionType.Benefit)));
        Assert.AreEqual(IntegrationFailure.InvalidRequest, IntegrationContracts.SuggestionFailure(new(IntegrationKind.CreditCard, "synthetic", IntegrationSuggestionType.Benefit)));
        Assert.IsNull(IntegrationContracts.SuggestionFailure(new(IntegrationKind.Loyalty, "synthetic", IntegrationSuggestionType.Benefit)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => IntegrationContracts.Suggest(new((IntegrationKind)99, "synthetic", IntegrationSuggestionType.Benefit), now));
        var sourced = IntegrationContracts.Suggest(new(IntegrationKind.Loyalty, "synthetic", IntegrationSuggestionType.Benefit,
            new("synthetic", IntegrationKind.Loyalty, IntegrationSuggestionType.Benefit, "synthetic/reference", now)), now);
        Assert.AreEqual(IntegrationSuggestionStatus.Sourced, sourced.Status);
        var unverified = IntegrationContracts.Suggest(new(IntegrationKind.Loyalty, "synthetic", IntegrationSuggestionType.Benefit), now);
        Assert.AreEqual(IntegrationSuggestionStatus.Unverified, unverified.Status);
        Assert.IsNull(IntegrationContracts.Fallback(new("bad id", "synthetic/reference", now), now));
        Assert.IsNull(IntegrationContracts.Fallback(new("synthetic", "synthetic/reference", now, true), now));
        Assert.IsNotNull(IntegrationContracts.Fallback(new("synthetic", "synthetic/reference", now), now));
        Assert.AreEqual(IntegrationFailure.Timeout, IntegrationContracts.NormalizedFailure(IntegrationFailure.Timeout));
        Assert.AreEqual(IntegrationFailure.Unavailable, IntegrationContracts.NormalizedFailure((IntegrationFailure)99));
        Assert.IsTrue(IntegrationContracts.Transient(IntegrationFailure.Unavailable));
        Assert.IsFalse(IntegrationContracts.Transient(IntegrationFailure.Forbidden));
        var credential = new IntegrationCredential("credential", "synthetic", "synthetic-secret");
        var signature = IntegrationSignature.Sign(credential, valid);
        Assert.IsTrue(IntegrationSignature.Valid(credential, valid, signature));
        Assert.IsFalse(IntegrationSignature.Valid(credential, valid, "hmac-sha256:" + new string('0', 64)));
        Assert.IsFalse(IntegrationSignature.Valid(new("credential", "other", "synthetic-secret"), valid, signature));
        Assert.ThrowsExactly<ArgumentException>(() => IntegrationSignature.Sign(new("credential", "synthetic", " "), valid));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new IntegrationRetryPolicy(0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new IntegrationRetryPolicy(1, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)));
        var policy = new IntegrationRetryPolicy(1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        Assert.AreEqual(TimeSpan.Zero, policy.InitialDelay);
        Assert.AreEqual("archived", MultiTripService.State(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 2), "2026-12-21T00:00:00Z", "UTC", now));
        Assert.AreEqual("unscheduled", MultiTripService.State(null, null, null, "UTC", now));
        Assert.AreEqual("upcoming", MultiTripService.State(new DateOnly(2026, 12, 22), new DateOnly(2026, 12, 23), null, "UTC", now));
        Assert.AreEqual("past", MultiTripService.State(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 2), null, "Not/AZone", now));
        Assert.AreEqual("active", MultiTripService.State(new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 22), null, "UTC", now));
        Assert.AreEqual(new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero), TripImport.ToUtc("2026-12-21T12:00:00+08:00"));
        Assert.ThrowsExactly<FormatException>(() => TripImport.ToUtc("2026-12-21T12:00:00"));
        Assert.AreEqual("2026-12-21", TripImport.LocalDate(now, "UTC"));
        Assert.AreEqual("2026-12-21T12:00:00Z", TripImport.UtcText(now));
        Assert.IsTrue(OidcService.ValidProvider("oidc"));
        Assert.IsFalse(OidcService.ValidProvider("OIDC"));
        Assert.IsTrue(OidcService.IsCallback(OidcService.CallbackPath));
        Assert.IsTrue(OidcService.IsCallback(OidcService.ProviderCallback("google")));
        Assert.IsFalse(OidcService.IsCallback("/api/v1/auth/oidc/callback/BAD"));
        Assert.AreEqual(".Travel.Oidc.Link.oidc.flow", OidcService.LinkCookie("oidc", "flow"));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType(null));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType("not a type"));
        Assert.IsFalse(PdfImportPolicy.AllowsContentType("text/plain"));
        Assert.IsTrue(PdfImportPolicy.AllowsContentType("application/pdf; charset=binary"));
        Assert.IsFalse(PdfImportPolicy.AllowsMode("cloud"));
        Assert.IsTrue(PdfImportPolicy.AllowsMode(null));
        Assert.IsFalse(PdfImportPolicy.AllowsProvider("azure", approved: false, owner: true));
        Assert.IsTrue(PdfImportPolicy.AllowsProvider("azure", approved: true, owner: true));
        Assert.IsFalse(PdfImportPolicy.CanRead("viewer"));
        Assert.IsTrue(PdfImportPolicy.CanDelete("owner"));
        Assert.IsFalse(PdfImportPolicy.HasPdfHeader("hello"u8));
        Assert.IsTrue(PdfImportPolicy.HasPdfHeader("%PDF-1.7\n"u8));
        Assert.HasCount(0, PdfCandidates.Extract([new(1, ["Synthetic note"])]));
        Assert.ThrowsExactly<PdfImportException>(() => PdfCandidates.Extract([new(0, ["Category: flight"])]));
        Assert.ThrowsExactly<PdfImportException>(() => PdfCandidates.Extract([new(1, [new string('A', 513)])]));
        Assert.ThrowsExactly<PdfImportException>(() => PdfCandidates.Extract([new(1, Enumerable.Repeat("Note", 401).ToArray())]));
        var property = new string('A', 180);
        var extracted = PdfCandidates.Extract([new(1,
        [
            "Category: flight", "Origin: sin", "Destination: JFK", "Flight number: bad id", "Departure: yesterday",
            "Arrival: 2027-04-02T01:30Z", "Time zone: Not/AZone", "Property: bad@hotel", "Property: " + property,
            "Check-in: 2027-13-40", "Category:", "lodging"
        ])]);
        Assert.IsTrue(extracted.Length > 0);
        Assert.AreEqual("endsAtUtc", extracted[0].Fields.Single(field => field.Name == "endsAtUtc").Name);
    }

    [TestMethod]
    public async Task Pdf_layout_and_azure_failures_return_explicit_errors()
    {
        var local = new LocalPdfLayoutProvider();
        var encrypted = await Assert.ThrowsExactlyAsync<UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException>(
            async () => await local.Read(PdfFixtures.Document([["Category: flight"]], encrypted: true), default));
        Assert.IsNotNull(encrypted);
        var blank = await local.Read(PdfFixtures.Document([[]]), default);
        Assert.HasCount(1, blank);
        Assert.HasCount(0, PdfCandidates.Extract(blank));
        var table = await local.Read(PdfFixtures.Document([["from", "SIN", "to", "JFK", "flight", "XY123", "departure", "09:30"]], table: true), default);
        Assert.IsNotEmpty(table[0].Lines);
        var unsupported = Encoding.Latin1.GetString(PdfFixtures.Document([["Category: flight"]], compressed: true)).Replace("/FlateDecode", "/ASCII85Decode", StringComparison.Ordinal);
        var complex = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await local.Read(Encoding.Latin1.GetBytes(unsupported), default));
        Assert.AreEqual("pdf_too_complex", complex.Code);
        var filters = new BoundedPdfFilters();
        Assert.IsEmpty(filters.GetFilters(new UglyToad.PdfPig.Tokens.DictionaryToken(new Dictionary<UglyToad.PdfPig.Tokens.NameToken, UglyToad.PdfPig.Tokens.IToken>())));
        Assert.IsTrue(filters.GetAllFilters()[0].IsSupported);

        var disabled = Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = false } });
        var disabledProvider = new AzurePdfLayoutProvider(new HttpClient(new ScriptHandler(_ => new(HttpStatusCode.OK))), disabled, new FakeCredential());
        var disabledError = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await disabledProvider.Read("%PDF-1.7"u8.ToArray(), default));
        Assert.AreEqual("pdf_provider_disabled", disabledError.Code);

        await AssertAzure("missing", "pdf_provider_unavailable");
        await AssertAzure("many", "pdf_provider_unavailable");
        await AssertAzure("poll-rejected", "pdf_provider_unavailable");
        await AssertAzure("invalid-page", "pdf_provider_unavailable");
        await AssertAzure("canceled", "pdf_provider_unavailable");
        await AssertAzure("running", "pdf_provider_unavailable");
        var pages = await Azure("ok").Read("%PDF-1.7"u8.ToArray(), default);
        Assert.AreEqual("Category: flight", pages[0].Lines[0]);
    }

    [TestMethod]
    public async Task Access_reliability_and_integration_services_cover_validation_and_failure_results()
    {
        var user = Guid.NewGuid().ToString("D");
        var session = Guid.NewGuid().ToString("D");
        var trip = Guid.NewGuid().ToString("D");
        var csrf = TokenService.NewToken();
        var gateway = new ScriptGateway();
        var clock = new TestClock();
        var options = Options.Create(Baseline());
        var access = new AccessService(gateway, options, clock);
        var context = Context(user, session, csrf);
        context.Request.Headers[Http.BootstrapHeader] = "wrong-secret";
        Assert.AreEqual(403, await Status(await access.Bootstrap(new("Owner", null, null), context, default)));
        context.Request.Headers[Http.BootstrapHeader] = Secret;
        Assert.AreEqual(403, await Status(await access.Bootstrap(new(" ", null, null), context, default)));
        Assert.AreEqual(403, await Status(await access.Bootstrap(new("Owner", null, "Bad Slug"), context, default)));
        gateway.Rows = [];
        Assert.AreEqual(409, await Status(await access.Bootstrap(new("Owner", "Starter", "starter"), context, default)));
        Assert.AreEqual(400, await Status(await access.Invite(new("not-a-guid", "owner", null), context, default)));
        Assert.AreEqual(400, await Status(await access.Invite(new(trip, "admin", null), context, default)));
        Assert.AreEqual(400, await Status(await access.Invite(new(trip, "owner", "not-a-guid"), context, default)));
        Assert.AreEqual(404, await Status(await access.Invite(new(trip, "owner", null), context, default)));
        gateway.Rows = [Row(new { role = "editor" })];
        Assert.AreEqual(403, await Status(await access.Invite(new(trip, "owner", null), context, default)));
        gateway.Sequence = [Result(new { role = "owner" }), None()];
        Assert.AreEqual(409, await Status(await access.Invite(new(trip, "viewer", null), context, default)));
        Assert.AreEqual(404, await Status(await access.CancelInvite("not-a-guid", trip, context, default)));
        gateway.Rows = [];
        Assert.AreEqual(404, await Status(await access.CancelInvite(trip, Guid.NewGuid().ToString("D"), context, default)));
        gateway.Sequence = [Result(new { role = "owner" }), None()];
        Assert.AreEqual(404, await Status(await access.CancelInvite(trip, Guid.NewGuid().ToString("D"), context, default)));
        Assert.AreEqual(400, await Status(await access.Redeem(new("short", "Member"), context, default)));
        Assert.AreEqual(403, await Status(await access.Redeem(new(TokenService.NewToken(), null), context, default)));
        var inviteToken = TokenService.NewToken();
        gateway.Sequence =
        [
            Result(new { target_user_id = user, role = "editor" }),
            Result(new { user_id = user, session_id = session, trip_id = trip, expires_at = "2026-12-22T12:00:00.0000000Z" })
        ];
        var redeemed = await access.Redeem(new(inviteToken, null, true), context, default);
        Assert.AreEqual(200, await Status(redeemed));
        gateway.Sequence = [Result(new { target_user_id = user, role = "editor" }), None()];
        Assert.AreEqual(403, await Status(await access.Redeem(new(TokenService.NewToken(), null, true), context, default)));
        Assert.AreEqual(403, await Status(await access.Recover(new("short"), context, default)));
        gateway.Rows = [];
        Assert.AreEqual(403, await Status(await access.Recover(new(TokenService.NewToken()), context, default)));
        context.Items[typeof(Principal)] = new Principal(user, session, TokenService.Hash(csrf), false);
        Assert.AreEqual(403, await Status(await access.RotateRecovery(context, default)));
        context.Items[typeof(Principal)] = new Principal(user, session, TokenService.Hash(csrf), true);
        gateway.Rows = [];
        Assert.AreEqual(403, await Status(await access.RotateRecovery(context, default)));
        gateway.Rows = [Row(new { token = "synthetic" })];
        Assert.AreEqual(200, await Status(await access.RotateRecovery(context, default)));
        Assert.AreEqual(200, await Status(AccessService.Session(context)));
        gateway.Rows = [];
        Assert.AreEqual(401, await Status(await access.Logout(context, default)));
        Assert.AreEqual(400, await Status(await access.Revoke("bad", "bad", context, default)));
        Assert.AreEqual(404, await Status(await access.Revoke(trip, session, context, default)));
        gateway.Rows = [Row(new { role = "viewer" })];
        Assert.AreEqual(403, await Status(await access.Revoke(trip, session, context, default)));
        gateway.HealthOk = false;
        Assert.AreEqual(503, await Status(await access.Health(default)));
        gateway.HealthOk = true;
        gateway.Rows = [];
        Assert.AreEqual(503, await Status(await access.Health(default)));
        gateway.Rows = [Row(new { ok = 1 })];
        Assert.AreEqual(200, await Status(await access.Health(default)));
        gateway.Rows = [];
        Assert.AreEqual(200, await Status(await access.Trips(context, default)));
        Assert.AreEqual(200, await Status(await access.Memberships(context, default)));
        Assert.AreEqual(404, await Status(await access.Trip("bad", context, default)));
        Assert.AreEqual(404, await Status(await access.Trip(trip, context, default)));
        Assert.AreEqual(404, await Status(await access.Edit("bad", new("Title", 1), context, default)));
        Assert.AreEqual(400, await Status(await access.Edit(trip, new(" ", 0), context, default)));
        Assert.AreEqual(404, await Status(await access.Edit(trip, new("Title", 1), context, default)));
        Assert.AreEqual(404, await Status(await access.Members("bad", context, default)));
        Assert.AreEqual(400, await Status(await access.ChangeMember(trip, "bad", new("owner"), context, default)));
        Assert.AreEqual(404, await Status(await access.ChangeMember(trip, user, new("owner"), context, default)));
        gateway.Rows = [Row(new { role = "viewer" })];
        Assert.AreEqual(403, await Status(await access.ChangeMember(trip, user, new("editor"), context, default)));
        gateway.Sequence = [Result(new { role = "owner" }), None()];
        Assert.AreEqual(409, await Status(await access.ChangeMember(trip, user, new("editor"), context, default)));
        Assert.AreEqual(400, await Status(await access.RemoveMember(trip, "bad", context, default)));
        gateway.Rows = [];
        Assert.AreEqual(404, await Status(await access.RemoveMember(trip, user, context, default)));
        Assert.AreEqual(404, await Status(await access.Document(trip, "bad key", context, default)));
        gateway.Rows = [];
        Assert.AreEqual(404, await Status(await access.Document(trip, "notes", context, default)));
        gateway.Sequence = [Result(new { role = "owner" }), Result(new { object_key = "synthetic" })];
        Assert.AreEqual(404, await Status(await access.Document(trip, "notes", context, default)));
        context.Request.ContentLength = 1_048_577;
        gateway.Rows = [Row(new { role = "owner" })];
        Assert.AreEqual(400, await Status(await access.SaveDocument(trip, "notes", context, default)));
        context.Request.ContentLength = null;
        context.Request.Body = new MemoryStream(new byte[1_048_577]);
        Assert.AreEqual(400, await Status(await access.SaveDocument(trip, "notes", context, default)));
        context.Request.Body = new MemoryStream("synthetic"u8.ToArray());
        gateway.Sequence = [Result(new { role = "owner" }), None()];
        Assert.AreEqual(409, await Status(await access.SaveDocument(trip, "notes", context, default)));

        var reliability = new ReliabilityService(gateway, clock, new UnavailableTravelNotificationDelivery());
        Assert.AreEqual(TravelNotificationStatus.Unavailable, (await new UnavailableTravelNotificationDelivery().SubmitAsync(
            new(trip, Guid.NewGuid().ToString("D"), "key", "deadline", "Synthetic", clock.GetUtcNow()), default)).Status);
        gateway.Rows = [];
        Assert.AreEqual(404, await Status(await reliability.Reminders(trip, context, default)));
        Assert.AreEqual(404, await Status(await reliability.Reminder(trip, "bad", context, default)));
        gateway.Rows = [Row(new { role = "owner" })];
        Assert.AreEqual(404, await Status(await reliability.Reminder(trip, "bad", context, default)));
        gateway.Rows = [Row(new { role = "viewer" })];
        Assert.AreEqual(403, await Status(await reliability.Schedule(trip, new("key", "deadline", "Synthetic", "2026-12-21T12:00:00Z"), context, default)));
        gateway.Rows = [Row(new { role = "owner" })];
        Assert.AreEqual(400, await Status(await reliability.Schedule(trip, new("bad key", "deadline", "Synthetic", "2026-12-21T12:00:00Z"), context, default)));
        Assert.AreEqual(400, await Status(await reliability.Schedule(trip, new("key", "deadline", "Synthetic", "not-a-time"), context, default)));
        gateway.Rows = [Row(new { role = "viewer" })];
        Assert.AreEqual(403, await Status(await reliability.Dispatch(trip, context, default)));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await reliability.DispatchDueAsync(null, 0, default));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () => await reliability.DispatchDueAsync("bad", 1, default));
        gateway.Rows = [];
        Assert.HasCount(0, await reliability.DispatchDueAsync(null, 1, default));
        gateway.Rows = [Row(new { role = "owner" })];
        Assert.AreEqual(400, await Status(await reliability.Retry(trip, "bad", new(0), context, default)));
        gateway.Rows = [Row(new { role = "owner" })];
        Assert.AreEqual(400, await Status(await reliability.Retry(trip, "bad", null, context, default)));
        Assert.AreEqual(404, await Status(await reliability.Sources("missing", context, default)));
        Assert.AreEqual(404, await Status(await reliability.Source(trip, "bad key", context, default)));
        gateway.Rows = [Row(new { role = "viewer" })];
        Assert.AreEqual(403, await Status(await reliability.Freshness(trip, "hotel", new(true), context, default)));
        gateway.Rows = [Row(new { role = "owner" })];
        Assert.AreEqual(404, await Status(await reliability.Freshness(trip, "bad key", new(true), context, default)));
        Assert.AreEqual(400, await Status(await reliability.AddEntry(trip, new(" ", "Synthetic body"), "memory", context, default)));
        Assert.AreEqual(400, await Status(await reliability.AddEntry(trip, new("Title", "Synthetic body"), "other", context, default)));
        var throwing = new ThrowingDelivery(new DataUnavailableException());
        var delivered = new ReliabilityService(gateway, clock, throwing);
        gateway.Handler = sql => sql.Contains("interrupted", StringComparison.Ordinal) ? new([]) :
            sql.Contains("state='pending'", StringComparison.Ordinal) ? new([ReminderRow(trip)]) :
            sql.Contains("last_failure", StringComparison.Ordinal) || sql.Contains("state='submitting'", StringComparison.Ordinal) ? new([ReminderRow(trip)]) :
            new([]);
        Assert.IsNotEmpty(await delivered.DispatchDueAsync(trip, 1, default));
        throwing.Exception = new HttpRequestException("synthetic");
        Assert.IsNotEmpty(await delivered.DispatchDueAsync(trip, 1, default));
        throwing.Exception = new TimeoutException("synthetic");
        Assert.IsNotEmpty(await delivered.DispatchDueAsync(trip, 1, default));
        throwing.Exception = new TravelNotificationException();
        Assert.IsNotEmpty(await delivered.DispatchDueAsync(trip, 1, default));
        throwing.Exception = new OperationCanceledException();
        Assert.IsNotEmpty(await delivered.DispatchDueAsync(trip, 1, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await delivered.DispatchDueAsync(trip, 1, cancelled.Token));

        var credentials = new ScriptCredentials();
        var calls = 0;
        var adapter = new ScriptAdapter(_ =>
        {
            calls++;
            if (calls == 1) throw new IntegrationProviderException(IntegrationFailure.RateLimited, TimeSpan.FromMilliseconds(1));
            if (calls == 2) throw new HttpRequestException("synthetic");
            if (calls == 3) throw new TimeoutException("synthetic");
            if (calls == 4) throw new OperationCanceledException();
            return Task.FromResult<IReadOnlyList<IntegrationEvent>>([Event(clock.GetUtcNow())]);
        });
        var integrations = new IntegrationService(gateway, credentials, [adapter], clock, new IntegrationRetryPolicy(2, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        gateway.Handler = _ => new([]);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await integrations.FetchAsync("bad id", user, IntegrationKind.Email, "synthetic", "credential")).Failure);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await integrations.FetchAsync(trip, user, IntegrationKind.Email, "synthetic", "credential")).Failure);
        gateway.Handler = sql => sql.Contains("trip_members", StringComparison.Ordinal) ? new([Row(new { role = "owner" })]) : new([]);
        var fetched = await integrations.FetchAsync(trip, user, IntegrationKind.Email, "synthetic", "credential");
        Assert.IsTrue(fetched.Failure is IntegrationFailure.RateLimited or IntegrationFailure.Unavailable or IntegrationFailure.Timeout || fetched.Succeeded);
        credentials.Exception = new HttpRequestException("synthetic");
        Assert.AreEqual(IntegrationFailure.CredentialUnavailable, (await integrations.FetchAsync(trip, user, IntegrationKind.Email, "synthetic", "credential")).Failure);
        credentials.Exception = null;
        Assert.AreEqual(IntegrationFailure.ProviderUnavailable, (await integrations.FetchAsync(trip, user, IntegrationKind.Email, "missing", "credential")).Failure);
        credentials.Credential = null;
        Assert.AreEqual(IntegrationFailure.CredentialUnavailable, (await integrations.FetchAsync(trip, user, IntegrationKind.Email, "synthetic", "credential")).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await integrations.RevokeAsync("bad id", user, IntegrationKind.Email, "synthetic", "credential")).Failure);
        gateway.Handler = _ => new([]);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await integrations.RevokeAsync(trip, user, IntegrationKind.Email, "synthetic", "credential")).Failure);
        gateway.Handler = sql => sql.Contains("trip_members", StringComparison.Ordinal) ? new([Row(new { role = "owner" })]) : new([]);
        Assert.AreEqual(IntegrationFailure.NotFound, (await integrations.RevokeAsync(trip, user, IntegrationKind.Email, "synthetic", "credential")).Failure);
        Assert.AreEqual(IntegrationFailure.NotFound, (await integrations.SelectFallbackAsync(trip, user, IntegrationKind.Email, new("synthetic", "synthetic/reference", clock.GetUtcNow()))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await integrations.SelectFallbackAsync(trip, user, IntegrationKind.Email, new("bad id", "synthetic/reference", clock.GetUtcNow()))).Failure);
        Assert.AreEqual(IntegrationFailure.NotFound, (await integrations.FallbackAsync(trip, user, IntegrationKind.Email, "synthetic")).Failure);
        Assert.AreEqual(IntegrationFailure.NotFound, (await integrations.StateAsync(trip, user, IntegrationKind.Email, "synthetic")).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await integrations.SuggestAsync(trip, user, new(IntegrationKind.Email, "bad", IntegrationSuggestionType.Benefit))).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await integrations.IngestAsync("bad id", new("synthetic", IntegrationKind.Email, "credential", "event", 1, clock.GetUtcNow(), null, "{}"))).Failure);
        Assert.ThrowsExactly<InvalidOperationException>(() => new IntegrationService(gateway, credentials, [adapter, adapter], clock));
        var activity = IntegrationTelemetry.Start(IntegrationKind.Email, "fetch");
        IntegrationTelemetry.Retry(activity, IntegrationFailure.Timeout);
        IntegrationTelemetry.Finish(activity, "failure", 2);
        IntegrationTelemetry.Finish(null, "ok");
        Assert.IsNull(IntegrationTelemetry.Start((IntegrationKind)99, "fetch"));
    }

    [TestMethod]
    public async Task Mcp_protocol_and_oauth_cover_validation_discovery_and_signature_failures()
    {
        await new FakeMcpExternalAction().ExecuteAsync("trip", "booking", "target", "effect", default);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
        var app = builder.Build();
        IEndpointRouteBuilder grouped = app.MapGroup("/group");
        Assert.IsNotNull(grouped.MapMcp());
        Assert.IsNotNull(app.MapMcp());
        Assert.IsNotNull(app.MapReliability());
        Assert.IsNotNull(app.MapGroup("/reliability").MapReliability());
        Assert.IsNotNull(app.MapMultiTrip());
        Assert.IsNotNull(app.MapGroup("/trips").MapMultiTrip());
        Assert.IsNotNull(app.MapTripImport());
        Assert.IsNotNull(((IEndpointRouteBuilder)app.MapGroup("/imports")).MapTripImport());
        OidcRegistration.MapOidc(app);
        OidcRegistration.MapOidc(app.MapGroup("/oidc"));

        var clock = new TestClock();
        var options = McpOptions();
        options.McpAuthorizationServers = [];
        var handler = new ScriptHandler(_ => new(HttpStatusCode.InternalServerError));
        var factory = new ScriptClientFactory(handler);
        var jwt = new McpJwtValidator(Options.Create(options), factory, clock, new HostingEnvironment { EnvironmentName = "Development" });
        var gateway = new ScriptGateway();
        var service = new McpService(gateway, clock, Options.Create(options), LoggerFactory.Create(_ => { }).CreateLogger<McpService>(),
            new FakeMcpExternalAction(), new FeedbackService(factory, Options.Create(options)), jwt);
        var metadata = service.Metadata(new DefaultHttpContext(), "/mcp");
        Assert.AreEqual(404, await Status(metadata));
        options.McpAuthorizationServers = [Issuer];
        options.McpOAuthAudience = Origin + "/api/mcp";
        Assert.AreEqual(404, await Status(service.Metadata(new DefaultHttpContext(), "/mcp")));
        options.McpOAuthAudience = Origin + "/mcp";
        options.McpOAuthScopes = ["travel:read", "custom"];
        options.McpOAuthIssuers = [new McpOAuthIssuerOptions { Issuer = Issuer, JwksUri = "https://issuer.test/jwks", ScopeGrants = new Dictionary<string, string> { ["custom"] = "read" } }];
        metadata = service.Metadata(new DefaultHttpContext(), "/mcp");
        Assert.AreEqual(200, await Status(metadata));
        Assert.AreEqual(401, await Status(await service.Unsupported(new DefaultHttpContext(), default)));
        var user = Guid.NewGuid().ToString("D");
        var session = Guid.NewGuid().ToString("D");
        var csrf = TokenService.NewToken();
        var authed = Context(user, session, csrf);
        authed.Request.Headers.Origin = "https://evil.test";
        Assert.AreEqual(403, await Status(await service.Unsupported(authed, default)));
        authed.Request.Headers.Origin = Origin;
        Assert.AreEqual(405, await Status(await service.Unsupported(authed, default)));

        var grant = Context(user, session, csrf);
        grant.Request.Body = new MemoryStream("[]"u8.ToArray());
        grant.Request.ContentType = "application/json";
        Assert.AreEqual(400, await Status(await service.Grant(grant, default)));
        grant = JsonContext(user, session, csrf, """{"tripId":"bad","scope":"read"}""");
        Assert.AreEqual(400, await Status(await service.Grant(grant, default)));
        grant = JsonContext(user, session, csrf, $$"""{"tripId":"{{Guid.NewGuid()}}","scope":"nope"}""");
        Assert.AreEqual(400, await Status(await service.Grant(grant, default)));
        grant = JsonContext(user, session, csrf, $$"""{"tripId":"{{Guid.NewGuid()}}","scope":"read","issuer":"http://issuer.test","subject":"synthetic","proof":"bad"}""");
        Assert.AreEqual(400, await Status(await service.Grant(grant, default)));
        gateway.Rows = [];
        grant = JsonContext(user, session, csrf, $$"""{"tripId":"{{Guid.NewGuid()}}","scope":"read write"}""");
        Assert.AreEqual(404, await Status(await service.Grant(grant, default)));
        Assert.AreEqual(404, await Status(await service.Bind("bad", JsonContext(user, session, csrf, "{}"), default)));
        Assert.AreEqual(400, await Status(await service.Bind(Guid.NewGuid().ToString("D"), JsonContext(user, session, csrf, "{}"), default)));
        Assert.AreEqual(404, await Status(await service.Revoke("bad", Context(user, session, csrf), default)));
        Assert.AreEqual(404, await Status(await service.Unbind("bad", Context(user, session, csrf), default)));

        Assert.AreEqual(401, await Status(await service.Protocol(RpcContext("""{"jsonrpc":"2.0","id":1,"method":"ping"}"""), default)));
        var denied = RpcContext("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        denied.Request.Headers.Append("Authorization", "Bearer one");
        denied.Request.Headers.Append("Authorization", "Bearer two");
        Assert.AreEqual(401, await Status(await service.Protocol(denied, default)));
        var mismatch = RpcContext("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        mismatch.Request.Headers.Authorization = "Bearer one";
        mismatch.Request.Headers["X-Travel-MCP-Authorization"] = "Bearer two";
        Assert.AreEqual(401, await Status(await service.Protocol(mismatch, default)));
        Assert.AreEqual(401, await Status(await service.Protocol(RpcContext("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", "Bearer nodot"), default)));
        Assert.AreEqual(401, await Status(await service.Protocol(RpcContext("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", "Bearer " + new string('a', 20_000)), default)));
        Assert.AreEqual(401, await Status(await service.Protocol(RpcContext("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", "Bearer aaa.bbb"), default)));
        Assert.AreEqual(401, await Status(await service.Protocol(RpcContext("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", "Bearer " + Token("{\"alg\":\"none\",\"kid\":\"k\"}", "{\"iss\":\"" + Issuer + "\"}")), default)));

        var principal = Context(user, session, csrf);
        var accepted = RpcContext("""{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        CopyAuth(principal, accepted);
        accepted.Request.Headers.Accept = "text/plain";
        Assert.AreEqual(406, await Status(await service.Protocol(accepted, default)));
        var typed = RpcContext("not-json");
        CopyAuth(principal, typed);
        typed.Request.ContentType = "text/plain";
        Assert.AreEqual(400, await Status(await service.Protocol(typed, default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, "not-json"), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"1.0","id":1,"method":"ping"}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1.5,"method":"ping"}"""), default)));
        var forbidden = Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        forbidden.Request.Headers.Origin = "https://evil.test";
        Assert.AreEqual(403, await Status(await service.Protocol(forbidden, default)));
        var version = Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        version.Request.Headers["MCP-Protocol-Version"] = "1999-01-01";
        Assert.AreEqual(400, await Status(await service.Protocol(version, default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"ping","params":[]}"""), default)));
        Assert.AreEqual(202, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","method":"notifications/cancelled"}"""), default)));
        Assert.AreEqual(202, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","method":"notifications/unknown"}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","method":"ping"}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""), default)));
        Assert.AreEqual(200, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":"init","method":"initialize","params":{"protocolVersion":"1999-01-01","capabilities":{},"clientInfo":{"name":"synthetic","version":"0"}}}"""), default)));
        Assert.AreEqual(200, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"ping"}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{"cursor":"next"}}"""), default)));
        Assert.AreEqual(200, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{"cursor":""}}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"missing"}}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"travel.get_trip","arguments":[]}}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"travel.get_trip"}}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"travel.send_feedback","arguments":{"kind":"Bug","extra":true}}}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"travel.send_feedback","arguments":{"kind":"Bug","title":"Synthetic title","details":"Synthetic details for coverage.","publish":false}}}"""), default)));
        Assert.AreEqual(503, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"travel.send_feedback","arguments":{"kind":"Bug","title":"Synthetic title","details":"Synthetic details for coverage.","publish":true}}}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"travel.get_trip","arguments":{}}}"""), default)));
        Assert.AreEqual(404, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"travel.get_trip","arguments":{"tripId":"bad"}}}"""), default)));
        Assert.AreEqual(400, await Status(await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"nope"}"""), default)));
        var huge = Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        huge.Request.ContentLength = 70_000;
        Assert.AreEqual(400, await Status(await service.Protocol(huge, default)));
        var overflowing = Authed(principal, new string('{', 70_000));
        overflowing.Request.ContentLength = null;
        Assert.AreEqual(400, await Status(await service.Protocol(overflowing, default)));
        var badRequest = Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        badRequest.Request.Body = new ThrowingStream(new BadHttpRequestException("synthetic"));
        Assert.AreEqual(400, await Status(await service.Protocol(badRequest, default)));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () => await service.Protocol(Authed(principal, """{"jsonrpc":"2.0","id":1,"method":"ping"}"""), cancel.Token));

        using var rsa = RSA.Create(2048);
        handler.Response = new(HttpStatusCode.OK) { Content = new StringContent(Jwks(rsa, "synthetic-key"), Encoding.UTF8, "application/json") };
        var signed = Signed(rsa, clock, "synthetic-key", "travel:read");
        gateway.Handler = sql => sql.Contains("mcp_oauth_bindings", StringComparison.Ordinal) ? new([Row(new { actor_id = user, trip_id = Guid.NewGuid().ToString("D"), scope = "read", session_id = session, csrf_hash = TokenService.Hash(csrf), is_owner = 1 })]) : new([]);
        Assert.AreEqual(200, await Status(await service.Protocol(RpcContext("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", "Bearer " + signed), default)));
        options.McpOAuthIssuers[0].JwksUri = "https://issuer.test/jwks-empty";
        handler.Response = new(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        Assert.AreEqual(401, await Status(await service.Protocol(RpcContext("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", "Bearer " + signed), default)));
    }

    [TestMethod]
    public async Task Oidc_registration_and_ticket_failures_do_not_require_a_live_provider()
    {
        var development = new HostingEnvironment { EnvironmentName = "Development" };
        var production = new HostingEnvironment { EnvironmentName = "Production" };
        var disabled = new ServiceCollection();
        OidcRegistration.AddTravelOidc(disabled, new() { Enabled = false }, development);
        Assert.IsFalse(disabled.Any(descriptor => descriptor.ServiceType == typeof(IExternalIdentityProvider)));
        var services = new ServiceCollection();
        services.AddLogging();
        var provider = Provider("oidc");
        provider.ClientAuthenticationMethod = "client_secret_basic";
        provider.Issuer = "https://issuer.travel.test";
        var getProvider = Provider("google");
        getProvider.ResponseMode = "query";
        getProvider.TokenEndpointMethod = "get";
        getProvider.SendClientSecret = false;
        getProvider.ClientSecret = null;
        getProvider.ClientAuthenticationMethod = "query";
        getProvider.AuthorizationEndpoint = "https://id.travel.test/authorize";
        getProvider.TokenEndpoint = "https://id.travel.test/token";
        getProvider.JwksUri = "https://id.travel.test/jwks";
        getProvider.RedirectUri = Origin + OidcService.ProviderCallback("google");
        getProvider.Scopes = ["openid", "profile"];
        var skipped = Provider("skip");
        skipped.Enabled = false;
        OidcRegistration.AddTravelOidc(services, new()
        {
            Enabled = true,
            Providers = new(StringComparer.Ordinal) { ["oidc"] = provider, ["google"] = getProvider, ["skip"] = skipped }
        }, development);
        await using var built = services.BuildServiceProvider();
        var schemes = built.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.IsNotNull(await schemes.GetSchemeAsync(OidcRegistration.SchemeName("oidc")));
        Assert.IsNotNull(await schemes.GetSchemeAsync(OidcRegistration.SchemeName("google")));
        Assert.IsNull(await schemes.GetSchemeAsync(OidcRegistration.SchemeName("skip")));
        OidcRegistration.AddTravelOidc(new ServiceCollection(), new() { Enabled = true, Authority = "https://id.travel.test", ClientId = "synthetic-client", ClientSecret = "synthetic-client-secret", RedirectUri = Origin + OidcService.CallbackPath }, production);

        var gateway = new ScriptGateway();
        var clock = new TestClock();
        var oidc = new OidcService(Options.Create(new TravelOptions { Oidc = new() { Enabled = false, UiOrigin = Origin } }), gateway, clock, new EphemeralDataProtectionProvider());
        Assert.AreEqual(503, await Status(oidc.Callback()));
        Assert.AreEqual(503, await Status(await oidc.Start(new DefaultHttpContext(), false)));
        var enabled = new OidcService(Options.Create(new TravelOptions
        {
            Oidc = new() { Enabled = true, UiOrigin = Origin, Providers = new(StringComparer.Ordinal) { ["oidc"] = Provider("oidc") } },
            AllowedOrigins = [Origin]
        }), gateway, clock, new EphemeralDataProtectionProvider());
        Assert.AreEqual(404, await Status(await enabled.Start(new DefaultHttpContext(), false, "missing")));
        Assert.AreEqual(401, await Status(await enabled.Start(new DefaultHttpContext(), true, "oidc")));
        Assert.IsFalse(enabled.Availability().ToString()!.Contains("throw", StringComparison.Ordinal));
        var http = new DefaultHttpContext();
        await enabled.Failure(new AccessDeniedContext(http, new(OidcRegistration.SchemeName("oidc"), "oidc", typeof(OpenIdConnectHandler)), new()));
        Assert.AreEqual(302, http.Response.StatusCode);
        StringAssert.Contains(http.Response.Headers.Location.ToString(), "oidc=failed");
        var remote = new DefaultHttpContext();
        await enabled.Failure(new RemoteFailureContext(remote, new(OidcRegistration.SchemeName("oidc"), "oidc", typeof(OpenIdConnectHandler)), new(), new InvalidOperationException("synthetic")));
        Assert.AreEqual(302, remote.Response.StatusCode);
        var ticketContext = new DefaultHttpContext();
        await enabled.Ticket(Ticket(ticketContext, null, new()));
        Assert.AreEqual(302, ticketContext.Response.StatusCode);
        StringAssert.Contains(ticketContext.Response.Headers.Location.ToString(), "oidc=failed");
        var link = new DefaultHttpContext();
        var properties = new AuthenticationProperties();
        properties.Items["travel-mode"] = "link";
        await enabled.Ticket(Ticket(link, "synthetic-subject", properties));
        StringAssert.Contains(link.Response.Headers.Location.ToString(), "oidc=failed");
        var signin = new DefaultHttpContext();
        var signinProperties = new AuthenticationProperties();
        signinProperties.Items["travel-mode"] = "signin";
        gateway.Rows = [];
        await enabled.Ticket(Ticket(signin, "synthetic-subject", signinProperties));
        StringAssert.Contains(signin.Response.Headers.Location.ToString(), "oidc=unlinked");
        Assert.IsNull(await new OidcIdentityProvider().VerifyAsync("oidc", "proof", default));
    }

    [TestMethod]
    public async Task Http_surface_rejects_import_pdf_multi_trip_and_reliability_requests()
    {
        await using var host = await SurfaceHost.Start();
        var owner = await host.Bootstrap();
        var viewer = await host.User("Viewer", "viewer", owner);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "OTHER" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST", scenario = "unknown" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST", scenario = "malformed" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST", scenario = "missing-reference" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/sources/bad key", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/sources/missing", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", viewer, new { fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/preview", owner, new { source = "unknown" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/preview", owner, new { source = "synthetic", fixture = "OTHER" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/preview", owner, new { source = "icalendar" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/preview", owner, new { source = "synthetic", scenario = "unknown", fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/imports/not-a-guid", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/{Guid.NewGuid():D}/confirm", owner, new { revision = 0 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/preview", viewer, new { source = "synthetic", fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/trips", owner, new { title = "Bad", slug = "Bad Slug" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", "/api/v1/trips/not-a-guid", owner, new { revision = 1, title = "Synthetic" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}", owner, new { revision = 0, title = "Synthetic" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/templates/not-a-guid", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/templates", owner, new { name = " " })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/trips/not-a-guid/template-entries", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=cloud", owner, "%PDF-1.7"u8.ToArray(), contentType: "application/pdf")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, "not a pdf"u8.ToArray(), contentType: "text/plain")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, "not a pdf"u8.ToArray(), contentType: "application/pdf")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?ownerApproved=true", owner, PdfFixtures.Document([["Category: flight"]]), contentType: "application/pdf")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf?mode=azure&ownerApproved=true&dataClassification=synthetic", owner, PdfFixtures.Document([["Category: flight"]]), contentType: "application/pdf")).StatusCode);
        var empty = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, PdfFixtures.Document([["Synthetic note"]]), contentType: "application/pdf");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, empty.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", owner, PdfFixtures.Document([["Category: flight"]], encrypted: true), contentType: "application/pdf")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/imports/pdf/not-a-draft", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/imports/pdf/not-a-draft", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/pdf", viewer, PdfFixtures.Document([["Category: flight"]]), contentType: "application/pdf")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner, new { key = "bad key", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", viewer, new { key = "deadline", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/freshness/missing", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/auth/accept-invite", null, new { token = "short", displayName = "Member" })).StatusCode);
        var large = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/trips/{owner.Trip}/imports/pdf") { Content = new ByteArrayContent("%PDF-1.7"u8.ToArray()) };
        large.Content.Headers.ContentType = new("application/pdf");
        large.Content.Headers.ContentLength = 1_048_577;
        large.Headers.Add("Cookie", $"{Http.SessionCookie}={owner.Token}; {Http.CsrfCookie}={owner.Csrf}");
        large.Headers.Add(Http.CsrfHeader, owner.Csrf);
        large.Headers.Add("Origin", Origin);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Client.SendAsync(large)).StatusCode);
    }

    private static async Task AssertAzure(string failure, string code)
    {
        var error = await Assert.ThrowsExactlyAsync<PdfImportException>(async () => await Azure(failure).Read("%PDF-1.7"u8.ToArray(), default));
        Assert.AreEqual(code, error.Code);
    }

    private static AzurePdfLayoutProvider Azure(string failure) => new(new HttpClient(new ScriptHandler(request => AzureResponse(request, failure))),
        Options.Create(new TravelOptions { PdfImport = new() { AzureEnabled = true, AzureEndpoint = "https://pdf.test" } }), new FakeCredential(), TimeSpan.FromMilliseconds(400));

    private static HttpResponseMessage AzureResponse(HttpRequestMessage request, string failure)
    {
        if (request.Method == HttpMethod.Post)
        {
            if (failure == "missing") return new(HttpStatusCode.Accepted);
            if (failure == "many")
            {
                var many = new HttpResponseMessage(HttpStatusCode.Accepted);
                many.Headers.TryAddWithoutValidation("Operation-Location", "https://pdf.test/one");
                many.Headers.TryAddWithoutValidation("Operation-Location", "https://pdf.test/two");
                return many;
            }
            var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
            accepted.Headers.Location = new("https://pdf.test/result");
            return accepted;
        }
        return failure switch
        {
            "poll-rejected" => new(HttpStatusCode.BadGateway),
            "invalid-page" => new(HttpStatusCode.OK) { Content = new StringContent("""{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":0}]}}""") },
            "canceled" => new(HttpStatusCode.OK) { Content = new StringContent("""{"status":"canceled"}""") },
            "running" => new(HttpStatusCode.OK) { Content = new StringContent("""{"status":"running"}""") },
            _ => new(HttpStatusCode.OK) { Content = new StringContent("""{"status":"succeeded","analyzeResult":{"pages":[{"pageNumber":1,"lines":[{"content":"Category: flight"}]}]}}""") }
        };
    }

    private static void Expect(string environment, TravelOptions options, string? fragment, IConfiguration? configuration = null)
    {
        var validator = new TravelOptionsValidator(new HostingEnvironment { EnvironmentName = environment }, configuration ?? new ConfigurationBuilder().Build());
        var result = validator.Validate(null, options);
        if (fragment is null) Assert.IsTrue(result.Succeeded, string.Join("; ", result.Failures ?? []));
        else
        {
            Assert.IsTrue(result.Failed, fragment);
            Assert.IsTrue((result.Failures ?? []).Any(item => item.Contains(fragment, StringComparison.Ordinal)), string.Join("; ", result.Failures ?? []) + " missing " + fragment);
        }
    }

    private static IConfiguration Configuration(string key, string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

    private static TravelOptions Baseline() => new()
    {
        BootstrapSecret = Secret,
        AllowedOrigins = [Origin],
        DataProvider = "cosmos",
        GatewayUrl = TravelOptions.DefaultGateway
    };

    private static TravelOptions With(TravelOptions options, Action<TravelOptions> change)
    {
        change(options);
        return options;
    }

    private static TripItOptions TripIt() => new()
    {
        Enabled = true,
        ConsumerKey = "synthetic-consumer",
        ConsumerSecret = "synthetic-consumer-secret",
        CallbackUrl = Origin + "/api/v1/integrations/tripit/callback",
        TokenProtectionKey = Convert.ToBase64String(ProtectionKey),
        RevocationUrl = "https://api.tripit.com/oauth/revoke"
    };

    private static OidcProviderOptions Provider(string key) => new()
    {
        Enabled = true,
        DisplayName = "Synthetic",
        Authority = "https://id.travel.test",
        ClientId = "synthetic-client",
        ClientSecret = "synthetic-client-secret",
        RedirectUri = Origin + (key == "oidc" ? OidcService.CallbackPath : OidcService.ProviderCallback(key))
    };

    private static TravelOptions Oidc(OidcProviderOptions provider, string key = "oidc", (string Key, OidcProviderOptions Provider)? extra = null, string[]? origins = null)
    {
        var providers = new Dictionary<string, OidcProviderOptions>(StringComparer.Ordinal) { [key] = provider };
        if (extra is { } added) providers[added.Key] = added.Provider;
        return new()
        {
            BootstrapSecret = Secret,
            AllowedOrigins = origins ?? [Origin],
            Oidc = new() { Enabled = true, UiOrigin = (origins ?? [Origin])[0], Providers = providers }
        };
    }

    private const string Issuer = "https://issuer.test";

    private static McpOAuthIssuerOptions IssuerOptions() => new() { Issuer = Issuer, JwksUri = "https://issuer.test/jwks", Algorithms = ["RS256"] };

    private static TravelOptions McpIssuers(params McpOAuthIssuerOptions[] issuers) => McpIssuers(issuers, "Production");

    private static TravelOptions McpIssuers(McpOAuthIssuerOptions[] issuers, string environment) => new()
    {
        BootstrapSecret = Secret,
        AllowedOrigins = [environment == "Development" ? "http://127.0.0.1:8080" : Origin],
        McpPublicOrigin = environment == "Development" ? "http://127.0.0.1:8080" : Origin,
        McpAuthorizationServers = [Issuer],
        McpOAuthAudience = (environment == "Development" ? "http://127.0.0.1:8080" : Origin) + "/mcp",
        McpOAuthIssuers = issuers
    };

    private static TravelOptions McpOptions() => new()
    {
        BootstrapSecret = Secret,
        AllowedOrigins = [Origin],
        McpPublicOrigin = Origin,
        McpOAuthAudience = Origin + "/mcp",
        McpAuthorizationServers = [Issuer],
        McpOAuthIssuers = [new() { Issuer = Issuer, JwksUri = "https://issuer.test/jwks" }]
    };

    private static IntegrationEvent Event(DateTimeOffset occurred) =>
        new("event-1", 1, occurred, IntegrationKind.Email, "synthetic", null, IntegrationEventStatus.Suggested, "{}");

    private static JsonElement Row(object value) => JsonSerializer.SerializeToElement(value);
    private static QueryResult Result(object value) => new([Row(value)]);
    private static QueryResult None() => new([]);
    private static JsonElement ReminderRow(string trip) => Row(new
    {
        id = Guid.NewGuid().ToString("D"), trip_id = trip, attempts = 1, idempotency_key = "synthetic-key", kind = "deadline",
        message = "Synthetic reminder", due_at = "2026-12-21T12:00:00.0000000Z", state = "submitting"
    });

    private static DefaultHttpContext Context(string user, string session, string csrf)
    {
        var context = new DefaultHttpContext();
        context.Items[typeof(Principal)] = new Principal(user, session, TokenService.Hash(csrf), true);
        context.Request.Headers.Cookie = $"{Http.SessionCookie}={TokenService.NewToken()}; {Http.CsrfCookie}={csrf}";
        context.Request.Headers[Http.CsrfHeader] = csrf;
        context.Request.Headers.Origin = Origin;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static DefaultHttpContext JsonContext(string user, string session, string csrf, string json)
    {
        var context = Context(user, session, csrf);
        var bytes = Encoding.UTF8.GetBytes(json);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        return context;
    }

    private static DefaultHttpContext RpcContext(string json, string? authorization = null)
    {
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var bytes = Encoding.UTF8.GetBytes(json);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Headers.Accept = "application/json";
        context.Request.Headers.Origin = Origin;
        context.Request.Path = "/mcp";
        if (authorization is not null) context.Request.Headers.Authorization = authorization;
        return context;
    }

    private static DefaultHttpContext Authed(DefaultHttpContext principal, string json)
    {
        var context = RpcContext(json);
        CopyAuth(principal, context);
        return context;
    }

    private static void CopyAuth(DefaultHttpContext source, DefaultHttpContext target)
    {
        target.Items[typeof(Principal)] = source.Items[typeof(Principal)];
        target.Request.Headers.Cookie = source.Request.Headers.Cookie;
        target.Request.Headers[Http.CsrfHeader] = source.Request.Headers[Http.CsrfHeader];
        target.Request.Headers.Origin = Origin;
    }

    private static readonly IServiceProvider ResultServices = new ServiceCollection().AddLogging().BuildServiceProvider();

    private static async Task<int> Status(IResult result)
    {
        if (result is IStatusCodeHttpResult coded && coded.StatusCode is { } status) return status;
        var context = new DefaultHttpContext { RequestServices = ResultServices, Response = { Body = new MemoryStream() } };
        await result.ExecuteAsync(context);
        return context.Response.StatusCode == 0 ? StatusCodes.Status200OK : context.Response.StatusCode;
    }

    private static string Token(string header, string claims) => Base64Url(Encoding.UTF8.GetBytes(header)) + "." + Base64Url(Encoding.UTF8.GetBytes(claims)) + "." + Base64Url("signature"u8.ToArray());

    private static string Signed(RSA rsa, TimeProvider clock, string kid, string scope)
    {
        var header = Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { alg = "RS256", kid })));
        var claims = Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            iss = Issuer, sub = "synthetic-subject", aud = Origin + "/mcp", exp = clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds(), scope
        })));
        var data = Encoding.ASCII.GetBytes(header + "." + claims);
        return header + "." + claims + "." + Base64Url(rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static string Jwks(RSA rsa, string kid)
    {
        var parameters = rsa.ExportParameters(false);
        return JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", kid, alg = "RS256", use = "sig", n = Base64Url(parameters.Modulus!), e = Base64Url(parameters.Exponent!) } } });
    }

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static TicketReceivedContext Ticket(HttpContext context, string? subject, AuthenticationProperties properties)
    {
        var identity = new ClaimsIdentity(subject is null ? [] : [new Claim("sub", subject)], "synthetic");
        var scheme = new AuthenticationScheme(OidcRegistration.SchemeName("oidc"), "oidc", typeof(OpenIdConnectHandler));
        return new(context, scheme, new(), new AuthenticationTicket(new ClaimsPrincipal(identity), properties, scheme.Name));
    }

    private sealed class ScriptGateway : IWorkerGateway
    {
        private JsonElement[] rows = [];
        public JsonElement[] Rows
        {
            get => rows;
            set
            {
                rows = value;
                sequence = null;
                calls = 0;
            }
        }
        private QueryResult[]? sequence;
        public QueryResult[]? Sequence { get => sequence; set { sequence = value; calls = 0; } }
        public Func<string, QueryResult>? Handler { get; set; }
        public bool HealthOk { get; set; } = true;
        private int calls;

        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Handler is not null) return Task.FromResult(Handler(sql));
            if (Sequence is { } sequence)
            {
                var result = calls < sequence.Length ? sequence[calls] : sequence[^1];
                calls++;
                return Task.FromResult(result);
            }
            return Task.FromResult(new QueryResult(Rows));
        }

        public Task<bool> Health(CancellationToken cancellationToken) => Task.FromResult(HealthOk);
        public Task<bool> DocumentExists(string key, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
        public Task PutDocument(string key, byte[] content, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ScriptCredentials : IIntegrationCredentialStore
    {
        public IntegrationCredential? Credential { get; set; } = new("credential", "synthetic", "synthetic-secret");
        public Exception? Exception { get; set; }
        public Task<IntegrationCredential?> GetAsync(string provider, string credentialId, CancellationToken token)
        {
            if (Exception is not null) throw Exception;
            return Task.FromResult(Credential);
        }
    }

    private sealed class ScriptAdapter(Func<CancellationToken, Task<IReadOnlyList<IntegrationEvent>>> fetch) : IIntegrationAdapter
    {
        public IntegrationKind Kind => IntegrationKind.Email;
        public string Provider => "synthetic";
        public Task<IReadOnlyList<IntegrationEvent>> FetchAsync(IntegrationProviderRequest request, IntegrationCredential credential, IIntegrationProviderTransport transport, CancellationToken token) => fetch(token);
    }

    private sealed class ThrowingDelivery(Exception exception) : ITravelNotificationDelivery
    {
        public Exception Exception { get; set; } = exception;
        public Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token) => throw Exception;
    }

    private sealed class ScriptClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ScriptHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public HttpResponseMessage? Response { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Response ?? responder(request));
    }

    private sealed class ThrowingStream(Exception exception) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw exception;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) => throw exception;
        public override long Seek(long offset, SeekOrigin origin) => throw exception;
        public override void SetLength(long value) => throw exception;
        public override void Write(byte[] buffer, int offset, int count) => throw exception;
    }

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("synthetic-token", DateTimeOffset.MaxValue);
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class SurfaceHost : IAsyncDisposable
    {
        private readonly WebApplication app;
        public HttpClient Client { get; }
        private SurfaceHost(WebApplication app) { this.app = app; Client = app.GetTestClient(); }

        public static async Task<SurfaceHost> Start()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            var gateway = new TestGateway();
            var clock = new TestClock();
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(clock);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new(app);
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await SessionFrom(response);
        }

        public async Task<Session> User(string name, string role, Session owner)
        {
            var invite = await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role });
            Assert.AreEqual(HttpStatusCode.Created, invite.StatusCode, await invite.Content.ReadAsStringAsync());
            var token = (await invite.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
            var accepted = await Send("POST", "/api/v1/auth/accept-invite", null, new { token, displayName = name });
            Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
            var session = await SessionFrom(accepted);
            return session with { Trip = owner.Trip };
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, bool bootstrap = false, string? contentType = null)
        {
            var request = new HttpRequestMessage(new(method), path);
            if (body is byte[] bytes)
            {
                request.Content = new ByteArrayContent(bytes);
                if (contentType is not null) request.Content.Headers.ContentType = new(contentType);
            }
            else if (body is not null) request.Content = JsonContent.Create(body);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            request.Headers.Add("Origin", Origin);
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, Secret);
            return await Client.SendAsync(request);
        }

        private static async Task<Session> SessionFrom(HttpResponseMessage response)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "", cookie.Split(';')[0].Split('=', 2)[1], body.GetProperty("csrfToken").GetString()!);
        }

        public async ValueTask DisposeAsync() { Client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    private sealed record Session(string Trip, string Token, string Csrf);
}
