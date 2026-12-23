using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class FreshnessVerificationTests
{
    private const string OfficialUrl = "https://www.ica.gov.sg/enter-transit-depart/entering-singapore";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Official_link_and_linked_reminder_share_readiness_freshness_at_the_exact_age(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        var source = await host.Get(trip, "freshness/official", owner);
        Assert.AreEqual("suggested", source.GetProperty("status").GetString());
        AssertLink(source, "unverified", "official-domain", OfficialUrl);
        var readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("suggested", readiness.GetProperty("sourceStatus").GetString());
        Assert.AreEqual("unverified", readiness.GetProperty("entryStatus").GetString());
        AssertLink(readiness, "unverified", "official-domain", OfficialUrl);

        var linked = await host.Schedule(owner, "linked", "official");
        var reminderId = linked.GetProperty("id").GetString()!;
        Assert.AreEqual("official", linked.GetProperty("sourceKey").GetString());
        Assert.AreEqual("suggested", linked.GetProperty("sourceStatus").GetString());
        Assert.AreEqual("unverified", linked.GetProperty("officialLink").GetProperty("status").GetString());
        Assert.AreEqual("official", linked.GetProperty("sourceFreshness").GetProperty("key").GetString());
        var replay = await host.Schedule(owner, "linked", "official");
        Assert.AreEqual(reminderId, replay.GetProperty("id").GetString());
        Assert.AreEqual(linked.GetProperty("idempotencyKey").GetString(), replay.GetProperty("idempotencyKey").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{trip}/reminders", owner,
            new { key = "linked", kind = "deadline", message = "Synthetic reminder", dueAt = "2026-12-21T12:00:00Z", sourceKey = "hotel" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{trip}/reminders", owner,
            new { key = "missing", kind = "deadline", message = "Synthetic reminder", dueAt = "2026-12-21T12:00:00Z", sourceKey = "missing" })).StatusCode);
        var legacy = await host.Schedule(owner, "legacy", null);
        Assert.AreEqual(JsonValueKind.Null, legacy.GetProperty("sourceKey").ValueKind);
        Assert.AreEqual("unverified", legacy.GetProperty("sourceStatus").GetString());
        AssertLink(legacy, "unverified", "unverified", null);

        await host.SetOfficial(trip, "confirmed", OfficialUrl, "2026-12-21T00:00:00Z");
        readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("confirmed", readiness.GetProperty("entryEligibility").GetString());
        var verified = await host.Patch(owner, new { checkedAt = "2026-12-21T11:59:01Z", maxAgeSeconds = 60 });
        Assert.AreEqual("confirmed", verified.GetProperty("status").GetString());
        AssertLink(verified, "confirmed", "official-domain", OfficialUrl);
        Assert.AreEqual("2026-12-21T11:59:01.0000000Z", (await host.Get(trip, "readiness", owner)).GetProperty("checkedAt").GetString());
        var listed = (await host.Get(trip, "freshness", owner)).GetProperty("sources").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "official");
        AssertLink(listed, "confirmed", "official-domain", OfficialUrl);
        var detail = await host.Get(trip, $"reminders/{reminderId}", owner);
        Assert.AreEqual("confirmed", detail.GetProperty("sourceStatus").GetString());
        Assert.AreEqual("confirmed", detail.GetProperty("sourceFreshness").GetProperty("status").GetString());
        AssertLink(detail, "confirmed", "official-domain", OfficialUrl);
        var reminders = (await host.Get(trip, "reminders", owner)).GetProperty("reminders").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "linked");
        AssertLink(reminders, "confirmed", "official-domain", OfficialUrl);
        var dispatched = (await host.Send("POST", $"/api/v1/trips/{trip}/reminders/dispatch", owner));
        Assert.AreEqual(HttpStatusCode.OK, dispatched.StatusCode);
        var delivered = (await Host.Body(dispatched)).GetProperty("reminders").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "linked");
        Assert.AreEqual("accepted", delivered.GetProperty("state").GetString());
        AssertLink(delivered, "confirmed", "official-domain", OfficialUrl);

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        source = await host.Get(trip, "sources/official", owner);
        Assert.AreEqual("stale", source.GetProperty("status").GetString());
        Assert.IsFalse(source.GetProperty("confirmed").GetBoolean());
        Assert.AreEqual("2026-12-21T11:59:01.0000000Z", source.GetProperty("lastVerifiedAt").GetString());
        AssertLink(source, "stale", "official-domain", OfficialUrl);
        readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("stale", readiness.GetProperty("sourceStatus").GetString());
        Assert.AreEqual("unverified", readiness.GetProperty("entryEligibility").GetString());
        Assert.AreEqual("unverified", readiness.GetProperty("entryStatus").GetString());
        AssertLink(readiness, "stale", "official-domain", OfficialUrl);
        detail = await host.Get(trip, $"reminders/{reminderId}", owner);
        Assert.AreEqual("stale", detail.GetProperty("sourceStatus").GetString());
        Assert.IsFalse(detail.GetProperty("sourceFreshness").GetProperty("confirmed").GetBoolean());
        AssertLink(detail, "stale", "official-domain", OfficialUrl);
        var restored = await host.Patch(owner, new { checkedAt = "2026-12-21T12:00:01Z" });
        Assert.AreEqual("confirmed", restored.GetProperty("status").GetString());
        AssertLink(restored, "confirmed", "official-domain", OfficialUrl);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Missing_future_and_unrecognized_link_evidence_never_confirms(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var trip = owner.Trip;
        await host.Import(owner);
        await host.Schedule(owner, "official", "official");
        await host.SetOfficial(trip, "confirmed", OfficialUrl, null);
        var source = await host.Get(trip, "freshness/official", owner);
        Assert.AreEqual("unverified", source.GetProperty("status").GetString());
        AssertLink(source, "unverified", "official-domain", OfficialUrl);
        var readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("unverified", readiness.GetProperty("entryEligibility").GetString());
        AssertLink(readiness, "unverified", "official-domain", OfficialUrl);
        var linked = (await host.Get(trip, "reminders", owner)).GetProperty("reminders")[0];
        AssertLink(linked, "unverified", "official-domain", OfficialUrl);

        await host.SetOfficial(trip, "confirmed", OfficialUrl, "2026-12-21T12:00:01Z");
        source = await host.Get(trip, "sources/official", owner);
        Assert.AreEqual("unverified", source.GetProperty("status").GetString());
        AssertLink(source, "unverified", "official-domain", OfficialUrl);
        var bad = await host.Send("PATCH", $"/api/v1/trips/{trip}/freshness/official", owner, new { checkedAt = "2026-12-21T12:00:02Z" });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        await host.SetOfficial(trip, "confirmed", "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore", "2026-12-21T12:00:00Z");
        source = await host.Get(trip, "freshness/official", owner);
        Assert.AreEqual("confirmed", source.GetProperty("status").GetString());
        AssertLink(source, "unverified", "unverified", "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore");
        readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual("confirmed", readiness.GetProperty("sourceStatus").GetString());
        AssertLink(readiness, "unverified", "unverified", "https://www.ica.gov.sg.example.test/enter-transit-depart/entering-singapore");
        await host.SetOfficial(trip, "confirmed", "https://user:synthetic@example.test/path?token=synthetic#private", "2026-12-21T12:00:00Z");
        source = await host.Get(trip, "sources/official", owner);
        Assert.AreEqual(JsonValueKind.Null, source.GetProperty("url").ValueKind);
        AssertLink(source, "unverified", "unverified", null);
        readiness = await host.Get(trip, "readiness", owner);
        Assert.AreEqual(JsonValueKind.Null, readiness.GetProperty("sourceUrl").ValueKind);
        AssertLink(readiness, "unverified", "unverified", null);
        linked = (await host.Get(trip, "reminders", owner)).GetProperty("reminders")[0];
        AssertLink(linked, "unverified", "unverified", null);
        Assert.IsFalse(linked.GetRawText().Contains("synthetic@example", StringComparison.Ordinal));
    }

    private static void AssertLink(JsonElement row, string status, string provenance, string? url)
    {
        var link = row.GetProperty("officialLink");
        Assert.AreEqual(status, link.GetProperty("status").GetString());
        Assert.AreEqual(status == "confirmed", link.GetProperty("confirmed").GetBoolean());
        Assert.AreEqual(provenance, link.GetProperty("provenance").GetString());
        Assert.AreEqual(url, link.GetProperty("url").GetString());
    }

    private sealed record Session(string Trip, string Token, string Csrf);

    private sealed class Host(WebApplication app, HttpClient client, IWorkerGateway gateway, CosmosGatewayTests.FakeCosmosStore? store, TestClock clock) : IAsyncDisposable
    {
        public TestClock Clock { get; } = clock;

        public static async Task<Host> Start(bool cosmos)
        {
            var store = cosmos ? new CosmosGatewayTests.FakeCosmosStore() : null;
            IWorkerGateway gateway = store is null ? new TestGateway() : new CosmosGateway(store);
            var clock = new TestClock();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-freshness-bootstrap-for-test-only",
                ["Travel:AllowedOrigins:0"] = "https://travel.test", ["Travel:ReminderSchedulingSeconds"] = "0"
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton(gateway);
            builder.Services.RemoveAll<TimeProvider>(); builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton<ITravelNotificationDelivery>(new AcceptedDelivery());
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, app.GetTestClient(), gateway, store, clock);
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Synthetic owner", tripSlug = "freshness", tripTitle = "Synthetic freshness" }, true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            var body = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("tripId").GetString()!, cookie.Split(';')[0].Split('=', 2)[1], body.GetProperty("csrfToken").GetString()!);
        }

        public async Task Import(Session owner) => Assert.AreEqual(HttpStatusCode.Created,
            (await Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);

        public async Task<JsonElement> Get(string trip, string path, Session owner)
        {
            var response = await Send("GET", $"/api/v1/trips/{trip}/{path}", owner);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Body(response);
        }

        public async Task<JsonElement> Schedule(Session owner, string key, string? source)
        {
            var response = await Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
                new { key, kind = "deadline", message = "Synthetic reminder", dueAt = "2026-12-21T12:00:00Z", sourceKey = source });
            Assert.IsTrue(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            return await Body(response);
        }

        public async Task<JsonElement> Patch(Session owner, object body)
        {
            var response = await Send("PATCH", $"/api/v1/trips/{owner.Trip}/freshness/official", owner, body);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Body(response);
        }

        public async Task SetOfficial(string trip, string status, string? url, string? checkedAt)
        {
            if (store is null)
            {
                await gateway.Query("UPDATE sources SET status=?,url=?,checked_at=? WHERE trip_id=? AND key='official'", [status, url, checkedAt, trip], default);
                await gateway.Query("UPDATE travel_readiness SET entry_status='confirmed' WHERE trip_id=?", [trip], default);
                return;
            }
            var item = store.Snapshot().Single(value => value.Type == "import" && value.TripId == trip);
            var data = JsonNode.Parse(item.Data.GetRawText())!.AsObject();
            var source = data["sources"]!.AsArray().Single(value => value!["key"]!.GetValue<string>() == "official")!;
            source["status"] = status; source["url"] = url; source["checked_at"] = checkedAt;
            data["readiness"]!["entry_status"] = "confirmed";
            Assert.IsTrue(await store.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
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
            request.Headers.Add("Origin", "https://travel.test");
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-freshness-bootstrap-for-test-only");
            return await client.SendAsync(request);
        }

        public static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
            if (gateway is IDisposable disposable) disposable.Dispose();
        }
    }

    private sealed class AcceptedDelivery : ITravelNotificationDelivery
    {
        public Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token) =>
            Task.FromResult(new TravelNotificationResult(TravelNotificationStatus.Accepted));
    }
}
