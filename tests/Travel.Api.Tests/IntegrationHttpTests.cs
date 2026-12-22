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
        app.UseRouting();
        app.Use(async (context, next) => await Http.Middleware(context, () => next(context),
            context.RequestServices.GetRequiredService<IWorkerGateway>(), context.RequestServices.GetRequiredService<TimeProvider>(),
            context.RequestServices.GetRequiredService<IOptions<TravelOptions>>(), context.RequestServices.GetRequiredService<ILoggerFactory>()));
        app.MapGroup("/api/v1").MapIntegrations();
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
