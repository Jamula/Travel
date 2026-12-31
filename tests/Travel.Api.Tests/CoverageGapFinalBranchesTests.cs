using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapFinalBranchesTests
{
    [TestMethod]
    public void Observability_allows_each_remaining_operation_outcome_and_tag()
    {
        foreach (var operation in new[]
        {
            "travel.get_trip", "travel.update_trip", "travel.suggest_itinerary", "travel.approve_action", "travel.external_action", "travel.send_feedback",
            "integration.email.ingest", "integration.calendar.fetch", "integration.travel.revoke", "integration.loyalty.fallback",
            "integration.credit-card.suggest", "integration.email.plan", "integration.email.unknown", "integration.not-a-kind.fetch", "not-an-operation"
        })
        {
            Observability.DataResult(null, operation, "ok");
            Observability.DataResult(null, operation, "unknown");
        }
        Observability.DataResult(null, null!, null!);
        Assert.IsTrue(Observability.AllowedTag("http.request.method", "HEAD"));
        Assert.IsTrue(Observability.AllowedTag("http.request.method", "OPTIONS"));
        Assert.IsTrue(Observability.AllowedTag("http.request.method", "DELETE"));
        Assert.IsFalse(Observability.AllowedTag("http.request.method", "TRACE"));
        Assert.IsTrue(Observability.AllowedTag("http.response.status_code", 100));
        Assert.IsTrue(Observability.AllowedTag("http.response.status_code", 599));
        Assert.IsFalse(Observability.AllowedTag("http.response.status_code", 99));
        Assert.IsTrue(Observability.AllowedTag("data.system", "cosmos"));
        Assert.IsTrue(Observability.AllowedTag("data.system", "cloudflare"));
        Assert.IsFalse(Observability.AllowedTag("data.system", "other"));
        Assert.IsTrue(Observability.AllowedTag("operation", "integration.loyalty.plan"));
        Assert.IsFalse(Observability.AllowedTag("operation", 1));
        Assert.IsFalse(Observability.AllowedTag("outcome", null!));
        Assert.IsFalse(Observability.AllowedTag("private", "synthetic"));
    }

    [TestMethod]
    public void Safe_mutation_covers_null_path_and_exact_oidc_callback()
    {
        var options = new TravelOptions { AllowedOrigins = ["https://travel.test"] };
        var callback = new DefaultHttpContext();
        callback.Request.Path = "/api/v1/auth/oidc/callback/google";
        Assert.IsTrue(Http.SafeMutation(callback, options));
        var empty = new DefaultHttpContext();
        empty.Request.Path = default;
        Assert.IsTrue(Http.SafeMutation(empty, options));
        var noOrigin = new DefaultHttpContext();
        noOrigin.Request.Path = "/api/v1/trips";
        noOrigin.Request.Headers.Cookie = $"{Http.SessionCookie}=synthetic";
        Assert.IsFalse(Http.SafeMutation(noOrigin, options));
    }

    [TestMethod]
    public async Task Integration_routes_reject_each_unparsed_kind_before_calling_the_service()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-final-branch-secret-for-tests",
            ["Travel:AllowedOrigins:0"] = "https://travel.test"
        });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        builder.Services.AddIntegrations();
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[typeof(Principal)] = new Principal("33333333-3333-4333-8333-333333333333", "session", "hash", false);
            await next(context);
        });
        app.MapGroup("/api/v1").MapIntegrations();
        await app.StartAsync();
        using var client = app.GetTestClient();
        const string trip = "11111111-1111-4111-8111-111111111111";
        foreach (var (method, path) in new (HttpMethod Method, string Path)[]
        {
            (HttpMethod.Post, $"/api/v1/trips/{trip}/integrations/nope/fallback"),
            (HttpMethod.Get, $"/api/v1/trips/{trip}/integrations/nope/synthetic/fallback"),
            (HttpMethod.Post, $"/api/v1/trips/{trip}/integrations/nope/synthetic/credentials/credential/revoke"),
            (HttpMethod.Get, $"/api/v1/trips/{trip}/integrations/nope/synthetic/state"),
            (HttpMethod.Post, $"/api/v1/trips/{trip}/integrations/nope/synthetic/fetch"),
            (HttpMethod.Post, $"/api/v1/trips/{trip}/integrations/nope/suggestions")
        })
        {
            using var message = new HttpRequestMessage(method, path)
            {
                Content = JsonContent.Create(new { provider = "synthetic", kind = "email", source = "synthetic", checkedAt = "2027-04-02T00:00:00Z", credentialId = "credential" })
            };
            using var response = await client.SendAsync(message);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, path);
        }
        using var mismatch = await client.PostAsJsonAsync($"/api/v1/trips/{trip}/integrations/email/suggestions",
            new { kind = "calendar", provider = "synthetic", type = "benefit" });
        Assert.AreEqual(HttpStatusCode.BadRequest, mismatch.StatusCode);
        using var invalid = await client.GetAsync($"/api/v1/trips/{trip}/integrations/email/bad.id/state");
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
    }
}
