using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
public sealed class ManualReservationRollbackTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-reservation-rollback-test-only";

    [TestMethod]
    public async Task Rollback_rejects_an_imported_reservation_with_manual_edits_without_deleting_any_import_data()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var draft = await host.Commit(owner);
            var path = $"/api/v1/trips/{owner.Trip}";
            var before = await host.Json("GET", path + "/reservations/hotel", owner);
            Assert.AreEqual(1, before.GetProperty("revision").GetInt32());
            var edit = await host.Send("PATCH", path + "/reservations/hotel", owner, new { title = "Synthetic hotel edit", category = "lodging", revision = 1 });
            Assert.AreEqual(HttpStatusCode.OK, edit.StatusCode, await edit.Content.ReadAsStringAsync());
            Assert.AreEqual(2, (await Body(edit)).GetProperty("revision").GetInt32());
            var original = (await host.Json("GET", path + "/reservations", owner)).GetProperty("reservations").EnumerateArray().Single(item => item.Get("key") == "hotel");
            Assert.AreEqual("Synthetic hotel", original.Get("title"));
            Assert.AreEqual("confirmed", original.Get("status"));
            Assert.AreEqual("SG-TEST-R1", original.Get("reference"));
            var firstRollback = await host.Rollback(owner, draft);
            Assert.AreEqual(HttpStatusCode.Conflict, firstRollback.StatusCode, $"{cosmos}: {await firstRollback.Content.ReadAsStringAsync()}");
            Assert.AreEqual("committed", (await host.Json("GET", path + "/imports/" + draft, owner)).Get("state"));
            var second = await host.Send("PATCH", path + "/reservations/hotel", owner, new { title = "Synthetic hotel second edit", category = "lodging", revision = 2 });
            Assert.AreEqual(HttpStatusCode.OK, second.StatusCode, await second.Content.ReadAsStringAsync());
            Assert.AreEqual(3, (await Body(second)).GetProperty("revision").GetInt32());

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var rollback = await host.Rollback(owner, draft);
                Assert.AreEqual(HttpStatusCode.Conflict, rollback.StatusCode, $"{cosmos}: {await rollback.Content.ReadAsStringAsync()}");
                Assert.AreEqual("import_revision", (await Body(rollback)).GetProperty("error").Get("code"));
                Assert.AreEqual("committed", (await host.Json("GET", path + "/imports/" + draft, owner)).Get("state"));
                var hotel = await host.Json("GET", path + "/reservations/hotel", owner);
                Assert.AreEqual("Synthetic hotel second edit", hotel.Get("title"));
                Assert.AreEqual(3, hotel.GetProperty("revision").GetInt32());
                Assert.AreEqual("Synthetic hotel", hotel.GetProperty("original").Get("title"));
                Assert.AreEqual("SG-TEST:hotel", hotel.Get("sourceReference"));
                var reservations = (await host.Json("GET", path + "/reservations", owner)).GetProperty("reservations");
                Assert.AreEqual(2, reservations.GetArrayLength());
                Assert.AreEqual("Synthetic flight - reconcile", reservations.EnumerateArray().Single(item => item.Get("key") == "flight").Get("title"));
                Assert.AreEqual(3, (await host.Json("GET", path + "/itinerary", owner)).GetProperty("itinerary").GetArrayLength());
                Assert.AreEqual(1, (await host.Json("GET", path + "/documents", owner)).GetProperty("documents").GetArrayLength());
                Assert.AreEqual("confirmed", (await host.Json("GET", path + "/sources/hotel", owner)).Get("status"));
                Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", path + "/readiness", owner)).StatusCode);
            }
            if (cosmos)
                Assert.AreEqual(2, host.Store!.Snapshot().Count(item => item.Type == "manual-reservation-history" && item.TripId == owner.Trip));
            else
            {
                Assert.AreEqual(2, await host.Count("m02_reservation_edits", owner.Trip));
                Assert.AreEqual(0, await host.Count("m08_import_commands", owner.Trip, " AND kind='rollback'"));
            }
        }
    }

    [TestMethod]
    public async Task Rollback_allows_unedited_imported_reservations_and_preserves_unrelated_manual_edits()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var draft = await host.Commit(owner);
            var path = $"/api/v1/trips/{owner.Trip}";
            var created = await host.Send("POST", path + "/reservations", owner, new { title = "Synthetic unrelated", category = "hotel" });
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
            var key = (await Body(created)).Get("key");
            var edit = await host.Send("PATCH", path + "/reservations/" + key, owner, new { title = "Synthetic unrelated edit", category = "hotel", revision = 1 });
            Assert.AreEqual(HttpStatusCode.OK, edit.StatusCode, await edit.Content.ReadAsStringAsync());
            var rollback = await host.Rollback(owner, draft);
            Assert.AreEqual(HttpStatusCode.OK, rollback.StatusCode, $"{cosmos}: {await rollback.Content.ReadAsStringAsync()}");
            Assert.AreEqual("rolled_back", (await Body(rollback)).Get("state"));
            var remaining = (await host.Json("GET", path + "/reservation-editor", owner)).GetProperty("reservations");
            Assert.AreEqual(1, remaining.GetArrayLength());
            Assert.AreEqual(key, remaining[0].Get("key"));
            Assert.AreEqual("Synthetic unrelated edit", remaining[0].Get("title"));
            Assert.AreEqual(2, remaining[0].GetProperty("revision").GetInt32());
            Assert.AreEqual(0, (await host.Json("GET", path + "/itinerary", owner)).GetProperty("itinerary").GetArrayLength());
            Assert.AreEqual(0, (await host.Json("GET", path + "/documents", owner)).GetProperty("documents").GetArrayLength());
            Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", path + "/sources/hotel", owner)).StatusCode);
        }
    }

    private static Task<JsonElement> Body(HttpResponseMessage response) => response.Content.ReadFromJsonAsync<JsonElement>();
    private sealed record Session(string Trip, string Token, string Csrf);
    private sealed class Host(WebApplication app, IWorkerGateway gateway, CosmosGatewayTests.FakeCosmosStore? store, HttpClient client) : IAsyncDisposable
    {
        public CosmosGatewayTests.FakeCosmosStore? Store => store;
        public static async Task<Host> Start(bool cosmos)
        {
            CosmosGatewayTests.FakeCosmosStore? store = cosmos ? new() : null;
            IWorkerGateway gateway = store is null ? new TestGateway() : new CosmosGateway(store);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton(gateway);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new(app, gateway, store, app.GetTestClient());
        }
        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic owner", tripTitle = "Synthetic trip" }, secret: Secret);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            var value = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(item => item.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(value.Get("tripId"), cookie.Split(';')[0].Split('=', 2)[1], value.Get("csrfToken"));
        }
        public async Task<string> Commit(Session owner)
        {
            var path = $"/api/v1/trips/{owner.Trip}/imports";
            var preview = await Send("POST", path + "/preview", owner, new { fixture = "SG-TEST" });
            Assert.AreEqual(HttpStatusCode.Created, preview.StatusCode, await preview.Content.ReadAsStringAsync());
            var value = await Body(preview);
            var draft = value.Get("draftId");
            var conflict = value.GetProperty("conflicts")[0].Get("id");
            var confirm = await Send("POST", path + "/" + draft + "/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = conflict, choice = "keep-existing" } } });
            Assert.AreEqual(HttpStatusCode.OK, confirm.StatusCode, await confirm.Content.ReadAsStringAsync());
            var commit = await Send("POST", path + "/" + draft + "/commit", owner, new { revision = 2 });
            Assert.AreEqual(HttpStatusCode.OK, commit.StatusCode, await commit.Content.ReadAsStringAsync());
            return draft;
        }
        public Task<HttpResponseMessage> Rollback(Session owner, string draft) =>
            Send("POST", $"/api/v1/trips/{owner.Trip}/imports/{draft}/rollback", owner, new { revision = 3 });
        public async Task<JsonElement> Json(string method, string path, Session owner)
        {
            var response = await Send(method, path, owner);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Body(response);
        }
        public async Task<HttpResponseMessage> Send(string method, string path, Session? owner = null, object? body = null, string? secret = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            request.Headers.Add("Origin", Origin);
            if (owner is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={owner.Token}; {Http.CsrfCookie}={owner.Csrf}");
                request.Headers.Add(Http.CsrfHeader, owner.Csrf);
            }
            if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
            return await client.SendAsync(request);
        }
        public async Task<int> Count(string table, string trip, string? filter = null) =>
            (int)(await gateway.Query($"SELECT COUNT(*) AS n FROM {table} WHERE trip_id=?{filter}", [trip], default)).First!.Value.Number("n");
        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); if (gateway is IDisposable disposable) disposable.Dispose(); }
    }
}
