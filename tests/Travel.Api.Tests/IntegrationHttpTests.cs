using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class IntegrationHttpTests
{
    private const string Trip = "11111111-1111-4111-8111-111111111111";
    private const string Owner = "33333333-3333-4333-8333-333333333333";
    private const string CredentialId = "credential";
    private const string Secret = "SYNTHETIC-HTTP-PROVIDER-TOKEN";
    private const string Payload = "SYNTHETIC-HTTP-PROVIDER-PAYLOAD";

    [TestMethod]
    public async Task Authenticated_integration_fetch_route_uses_DI_and_redacts_client_output()
    {
        using var gateway = await IntegrationMigrationFixture.Start();
        var store = new Store();
        var transport = new Transport();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-http-bootstrap-secret-for-test-only",
            ["Travel:AllowedOrigins:0"] = "https://travel.test"
        });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        builder.Services.RemoveAll<IWorkerGateway>();
        builder.Services.AddSingleton<IWorkerGateway>(gateway);
        builder.Services.AddSingleton<IIntegrationCredentialStore>(store);
        builder.Services.AddSingleton<IIntegrationProviderTransport>(transport);
        builder.Services.AddIntegrations("travel");
        await using var app = builder.Build();
        app.UseTravelApi();
        await app.StartAsync();
        var token = TokenService.NewToken();
        var csrf = TokenService.NewToken();
        var now = DateTimeOffset.UtcNow;
        await gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,1,?)", [Owner, "Owner", Http.Stamp(now)], default);
        await gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)", [Trip, "integration-http", "HTTP trip", Http.Stamp(now), Http.Stamp(now)], default);
        await gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?, 'owner',?)", [Trip, Owner, Http.Stamp(now)], default);
        await gateway.Query("INSERT INTO sessions(id,user_id,token_hash,csrf_hash,expires_at,created_at) VALUES(?,?,?,?,?,?)",
            [TokenService.NewId(), Owner, TokenService.Hash(token), TokenService.Hash(csrf), Http.Stamp(now.AddHours(1)), Http.Stamp(now)], default);
        using var client = app.GetTestClient();
        var request = new IntegrationFetchRequest(CredentialId, "booking-A");
        var path = $"/api/v1/trips/{Trip}/integrations/travel/travel/fetch";
        var anonymous = await Send(client, path, request);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.AreEqual(0, transport.Calls);
        var wrongOrigin = await Send(client, path, request, token, csrf, "https://wrong.test");
        Assert.AreEqual(HttpStatusCode.Forbidden, wrongOrigin.StatusCode);
        Assert.AreEqual(0, transport.Calls);
        var response = await Send(client, path, request, token, csrf);
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
        using var json = JsonDocument.Parse(text);
        Assert.AreEqual("http-event", json.RootElement.GetProperty("value").GetProperty("events")[0].GetProperty("eventId").GetString());
        Assert.AreEqual("Confirmed", json.RootElement.GetProperty("value").GetProperty("events")[0].GetProperty("status").GetString());
        Assert.IsFalse(json.RootElement.GetProperty("bookingConfirmed").GetBoolean());
        Assert.IsTrue(json.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.IsFalse(text.Contains(Secret, StringComparison.Ordinal));
        Assert.IsFalse(text.Contains(Payload, StringComparison.Ordinal));
        Assert.AreEqual(1, transport.Calls);
        Assert.AreEqual("travel", transport.Request!.Provider);
        Assert.AreEqual("booking-A", transport.Request.SubjectId);
        Assert.AreEqual("credential", transport.Credential!.Id);
        var unknown = await Send(client, $"/api/v1/trips/{Trip}/integrations/travel/unknown/fetch", request, token, csrf);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, unknown.StatusCode);
        var unknownBody = await unknown.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("provider_unavailable", unknownBody.GetProperty("error").GetProperty("code").GetString());
        Assert.AreEqual(1, transport.Calls);
        var revoke = await Send(client, $"/api/v1/trips/{Trip}/integrations/travel/travel/credentials/{CredentialId}/revoke", new { }, token, csrf);
        Assert.AreEqual(HttpStatusCode.OK, revoke.StatusCode);
        var revoked = await Send(client, path, request, token, csrf);
        Assert.AreEqual(HttpStatusCode.Forbidden, revoked.StatusCode);
        var revokedBody = await revoked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("revoked", revokedBody.GetProperty("error").GetProperty("code").GetString());
        Assert.AreEqual(1, transport.Calls);
        await app.StopAsync();
    }

    [TestMethod]
    public async Task Loyalty_planning_route_is_owner_only_and_serializes_unverified_estimates_without_live_access()
    {
        using var gateway = await IntegrationMigrationFixture.Start();
        var transport = new Transport();
        var clock = new TestClock();
        clock.Advance(TimeSpan.FromHours(12) - TimeSpan.FromSeconds(1));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-http-bootstrap-secret-for-test-only",
            ["Travel:AllowedOrigins:0"] = "https://travel.test"
        });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        builder.Services.RemoveAll<IWorkerGateway>();
        builder.Services.AddSingleton<IWorkerGateway>(gateway);
        builder.Services.AddSingleton<IIntegrationProviderTransport>(transport);
        builder.Services.RemoveAll<TimeProvider>();
        builder.Services.AddSingleton<TimeProvider>(clock);
        await using var app = builder.Build();
        app.UseTravelApi();
        await app.StartAsync();
        var token = TokenService.NewToken();
        var csrf = TokenService.NewToken();
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime).ToString("yyyy-MM-dd");
        await gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,1,?)", [Owner, "Owner", Http.Stamp(now)], default);
        await gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)", [Trip, "integration-http", "HTTP trip", Http.Stamp(now), Http.Stamp(now)], default);
        await gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?, 'owner',?)", [Trip, Owner, Http.Stamp(now)], default);
        await gateway.Query("INSERT INTO sessions(id,user_id,token_hash,csrf_hash,expires_at,created_at) VALUES(?,?,?,?,?,?)",
            [TokenService.NewId(), Owner, TokenService.Hash(token), TokenService.Hash(csrf), Http.Stamp(now.AddHours(1)), Http.Stamp(now)], default);
        using var client = app.GetTestClient();
        var imported = await Send(client, $"/api/v1/trips/{Trip}/import", new { fixture = "SG-TEST" }, token, csrf);
        Assert.AreEqual(HttpStatusCode.Created, imported.StatusCode, await imported.Content.ReadAsStringAsync());
        var path = $"/api/v1/trips/{Trip}/integrations/loyalty/planning";
        var request = new
        {
            accounts = new[] { new { provider = "loyalty", program = "Fixture Points", unit = "Points", balance = 0, status = "Silver",
                statusExpiresOn = today, source = new { reference = "fixture:account", checkedAt = now.AddMinutes(-1) } } },
            rewards = new[] { new { itineraryKey = "arrival", provider = "loyalty", program = "Fixture Points", unit = "Points", amount = 75,
                source = new { reference = "fixture:reward", checkedAt = now.AddMinutes(-1), maxAgeSeconds = 60 } } }
        };
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(client, path, request)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(client, path, request, token, csrf, "https://wrong.test")).StatusCode);
        var response = await Send(client, path, request, token, csrf);
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
        using var json = JsonDocument.Parse(text);
        var plan = json.RootElement.GetProperty("value");
        Assert.IsFalse(json.RootElement.GetProperty("bookingConfirmed").GetBoolean());
        Assert.IsFalse(plan.GetProperty("persisted").GetBoolean());
        Assert.IsFalse(plan.GetProperty("spendingExecuted").GetBoolean());
        Assert.IsFalse(plan.GetProperty("redemptionExecuted").GetBoolean());
        Assert.IsFalse(plan.GetProperty("transferExecuted").GetBoolean());
        Assert.IsFalse(plan.GetProperty("providerVerified").GetBoolean());
        var account = plan.GetProperty("accounts")[0];
        Assert.AreEqual("Points", account.GetProperty("unit").GetString());
        Assert.AreEqual("Sourced", account.GetProperty("verification").GetString());
        Assert.AreEqual("Unknown", account.GetProperty("source").GetProperty("freshness").GetString());
        Assert.AreEqual(today, account.GetProperty("statusExpiry").GetProperty("date").GetString());
        Assert.AreEqual("ExpiresToday", account.GetProperty("statusExpiry").GetProperty("state").GetString());
        Assert.AreEqual("Unknown", account.GetProperty("balanceExpiry").GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.Null, account.GetProperty("balanceExpiry").GetProperty("date").ValueKind);
        clock.Advance(TimeSpan.FromSeconds(1));
        var nextDay = await Send(client, path, request, token, csrf);
        Assert.AreEqual(HttpStatusCode.OK, nextDay.StatusCode);
        var nextPlan = await nextDay.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("Expired", nextPlan.GetProperty("value").GetProperty("accounts")[0].GetProperty("statusExpiry").GetProperty("state").GetString());
        var entry = plan.GetProperty("itinerary").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "arrival");
        Assert.AreEqual("2027-04-02", entry.GetProperty("localDate").GetString());
        Assert.AreEqual("2027-04-02T01:30:00Z", entry.GetProperty("startsAtUtc").GetString());
        Assert.AreEqual("Asia/Singapore", entry.GetProperty("timeZone").GetString());
        Assert.AreEqual("confirmed", entry.GetProperty("sourceStatus").GetString());
        var reward = entry.GetProperty("rewards")[0];
        Assert.AreEqual("Unverified", reward.GetProperty("verification").GetString());
        Assert.IsTrue(reward.GetProperty("estimated").GetBoolean());
        Assert.IsFalse(reward.GetProperty("guaranteed").GetBoolean());
        Assert.AreEqual(75, reward.GetProperty("amount").GetInt32());
        Assert.AreEqual("Stale", reward.GetProperty("source").GetProperty("freshness").GetString());
        var bad = await Send(client, path, new { rewards = new[] { new { itineraryKey = "missing", provider = "loyalty",
            program = "Fixture Points", unit = "Points", amount = 75 } } }, token, csrf);
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.AreEqual("invalid_request", (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());
        var missingOffset = await Send(client, path, new { accounts = new[] { new { provider = "loyalty", program = "Fixture Points",
            unit = "Points", balance = 1, source = new { reference = "fixture:account", checkedAt = "2026-12-21T12:00:00" } } } }, token, csrf);
        Assert.AreEqual(HttpStatusCode.BadRequest, missingOffset.StatusCode);
        var unsupported = new object[]
        {
            new { redemption = true },
            new { accounts = new[] { new { provider = "loyalty", program = "Fixture Points", unit = "Points", credential = Secret } } },
            new { rewards = new[] { new { itineraryKey = "arrival", provider = "loyalty", program = "Fixture Points", unit = "Points", amount = 75, transfer = true } } },
            new { accounts = new[] { new { provider = "loyalty", program = "Fixture Points", unit = "Points", balance = 1,
                source = new { reference = "fixture:account", checkedAt = now, token = Secret } } } }
        };
        foreach (var extra in unsupported)
        {
            var denied = await Send(client, path, extra, token, csrf);
            var deniedBody = await denied.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
            Assert.AreEqual("invalid_request", JsonDocument.Parse(deniedBody).RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.IsFalse(deniedBody.Contains(Secret, StringComparison.Ordinal));
        }
        var editor = TokenService.NewId();
        var editorToken = TokenService.NewToken();
        var editorCsrf = TokenService.NewToken();
        await gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,0,?)", [editor, "Editor", Http.Stamp(now)], default);
        await gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?, 'editor',?)", [Trip, editor, Http.Stamp(now)], default);
        await gateway.Query("INSERT INTO sessions(id,user_id,token_hash,csrf_hash,expires_at,created_at) VALUES(?,?,?,?,?,?)",
            [TokenService.NewId(), editor, TokenService.Hash(editorToken), TokenService.Hash(editorCsrf), Http.Stamp(now.AddHours(1)), Http.Stamp(now)], default);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(client, path, request, editorToken, editorCsrf)).StatusCode);
        var fallbackPath = $"/api/v1/trips/{Trip}/integrations/loyalty/fallback";
        var fallback = new { provider = "loyalty", source = "fixture:owner-import", checkedAt = now.AddMinutes(-2) };
        var saved = await Send(client, fallbackPath, fallback, token, csrf);
        Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode, await saved.Content.ReadAsStringAsync());
        var read = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/api/v1/trips/{Trip}/integrations/loyalty/loyalty/fallback")
        {
            Headers = { { "Cookie", $"{Http.SessionCookie}={token}" } }
        });
        Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
        var readBody = await read.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("fixture:owner-import", readBody.GetProperty("value").GetProperty("source").GetString());
        Assert.IsFalse(readBody.GetProperty("value").GetProperty("automaticSync").GetBoolean());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Send(client, fallbackPath, new { provider = "loyalty", source = "fixture:owner-import",
            checkedAt = now.AddMinutes(-2), automaticSync = true }, token, csrf)).StatusCode);
        var suggestionPath = $"/api/v1/trips/{Trip}/integrations/loyalty/suggestions";
        var suggestion = await Send(client, suggestionPath, new { kind = "Loyalty", provider = "loyalty", type = "Benefit" }, token, csrf);
        Assert.AreEqual(HttpStatusCode.OK, suggestion.StatusCode);
        var suggestionBody = await suggestion.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("Unverified", suggestionBody.GetProperty("value").GetProperty("status").GetString());
        Assert.IsFalse(suggestionBody.GetProperty("value").GetProperty("guaranteed").GetBoolean());
        Assert.IsFalse(suggestionBody.GetProperty("value").GetProperty("spendingExecuted").GetBoolean());
        Assert.AreEqual(0, transport.Calls);
        await app.StopAsync();
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, string path, object body, string? token = null,
        string? csrf = null, string origin = "https://travel.test")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Origin", origin);
        if (token is not null) request.Headers.Add("Cookie", $"{Http.SessionCookie}={token}");
        if (csrf is not null) request.Headers.Add(Http.CsrfHeader, csrf);
        return client.SendAsync(request);
    }

    private sealed class Store : IIntegrationCredentialStore
    {
        public Task<IntegrationCredential?> GetAsync(string provider, string credentialId, CancellationToken token) =>
            Task.FromResult(provider == "travel" && credentialId == CredentialId ? new IntegrationCredential(CredentialId, provider, Secret) : null);
    }

    private sealed class Transport : IIntegrationProviderTransport
    {
        public int Calls { get; private set; }
        public IntegrationProviderRequest? Request { get; private set; }
        public IntegrationCredential? Credential { get; private set; }
        public Task<IReadOnlyList<IntegrationEvent>> FetchAsync(IntegrationProviderRequest request, IntegrationCredential credential, CancellationToken token)
        {
            Calls++;
            Request = request;
            Credential = credential;
            return Task.FromResult<IReadOnlyList<IntegrationEvent>>([new("http-event", 1, DateTimeOffset.UtcNow, IntegrationKind.Travel,
                "travel", request.SubjectId, IntegrationEventStatus.Confirmed, Payload)]);
        }
    }
}
