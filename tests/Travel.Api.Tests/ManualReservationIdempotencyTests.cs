using System.Collections.Concurrent;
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
public sealed class ManualReservationIdempotencyTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-reservation-idempotency-test-only";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Committed_create_replays_original_key_revision_and_output_without_duplicate(bool cosmos)
    {
        await using var factory = await Factory.Start(cosmos);
        var owner = await factory.Bootstrap();
        var editor = await factory.Member(owner, "editor");
        var path = $"/api/v1/trips/{owner.Trip}/reservations";
        var payload = new { title = "Synthetic hotel", category = "hotel", startsAtUtc = "2027-04-02T09:30+08:00",
            endsAtUtc = "2027-04-02T10:30+08:00", timeZone = "Asia/Singapore", idempotencyKey = "retry-create" };
        var created = await factory.Send("POST", path, editor, payload);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var original = await Body(created);
        var key = original.Get("key");
        StringAssert.StartsWith(key, "manual-");
        Assert.AreEqual(1, original.GetProperty("revision").GetInt64());
        var repeated = await factory.Send("POST", path, editor, new { title = " Synthetic hotel ", category = "hotel ",
            status = "unverified", revision = 1, startsAtUtc = "2027-04-02T01:30:00Z", endsAtUtc = "2027-04-02T02:30:00Z",
            timeZone = "Asia/Singapore", idempotencyKey = "retry-create" });
        Assert.AreEqual(HttpStatusCode.Created, repeated.StatusCode);
        Assert.AreEqual(original.GetRawText(), (await Body(repeated)).GetRawText());
        var edit = await factory.Send("PATCH", path + "/" + key, editor, new { title = "Synthetic changed", category = "activity", revision = 1 });
        Assert.AreEqual(HttpStatusCode.OK, edit.StatusCode, await edit.Content.ReadAsStringAsync());
        Assert.AreEqual(2, (await Body(edit)).GetProperty("revision").GetInt64());
        var freshness = await factory.Send("PATCH", $"/api/v1/trips/{owner.Trip}/sources/manual-reservation", owner,
            new { checkedAt = "2026-12-21T11:00:00Z" });
        Assert.AreEqual(HttpStatusCode.OK, freshness.StatusCode, await freshness.Content.ReadAsStringAsync());
        var afterEdit = await factory.Send("POST", path, editor, payload);
        Assert.AreEqual(HttpStatusCode.Created, afterEdit.StatusCode);
        Assert.AreEqual(original.GetRawText(), (await Body(afterEdit)).GetRawText());
        var live = await Body(await factory.Send("GET", path + "/" + key, owner));
        Assert.AreEqual("Synthetic changed", live.Get("title"));
        Assert.AreEqual(2, live.GetProperty("revision").GetInt64());
        Assert.AreEqual("2026-12-21T11:00:00Z", live.Get("sourceCheckedAt"));
        var list = await Body(await factory.Send("GET", $"/api/v1/trips/{owner.Trip}/reservation-editor", owner));
        Assert.AreEqual(1, list.GetProperty("reservations").GetArrayLength());
        var history = await Body(await factory.Send("GET", $"/api/v1/trips/{owner.Trip}/history", owner));
        Assert.AreEqual(1, history.GetProperty("history").EnumerateArray().Count(item => item.Get("action") == "reservation.create"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Create_token_rejects_conflicting_payloads_and_is_scoped_to_trip_and_actor(bool cosmos)
    {
        await using var factory = await Factory.Start(cosmos);
        var owner = await factory.Bootstrap();
        var editor = await factory.Member(owner, "editor");
        var viewer = await factory.Member(owner, "viewer");
        var path = $"/api/v1/trips/{owner.Trip}/reservations";
        var first = await factory.Send("POST", path, owner, new { title = "Synthetic", category = "hotel", idempotencyKey = "shared-token" });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var key = (await Body(first)).Get("key");
        foreach (var payload in new[]
        {
            new { title = "Different", category = "hotel", idempotencyKey = "shared-token" },
            new { title = "Synthetic", category = "activity", idempotencyKey = "shared-token" }
        })
        {
            var conflict = await factory.Send("POST", path, owner, payload);
            Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.AreEqual("conflict", (await Body(conflict)).GetProperty("error").Get("code"));
        }
        var differentActor = await factory.Send("POST", path, editor, new { title = "Different", category = "activity", idempotencyKey = "shared-token" });
        Assert.AreEqual(HttpStatusCode.Created, differentActor.StatusCode, await differentActor.Content.ReadAsStringAsync());
        Assert.AreNotEqual(key, (await Body(differentActor)).Get("key"));
        var viewerDenied = await factory.Send("POST", path, viewer, new { title = "Synthetic", category = "hotel", idempotencyKey = "shared-token" });
        Assert.AreEqual(HttpStatusCode.Forbidden, viewerDenied.StatusCode);
        var missing = await factory.Send("POST", $"/api/v1/trips/{Guid.NewGuid()}/reservations", owner,
            new { title = "Synthetic", category = "hotel", idempotencyKey = "shared-token" });
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        var newTrip = await factory.Send("POST", "/api/v1/trips", owner, new { title = "Synthetic second", slug = "synthetic-second" });
        Assert.AreEqual(HttpStatusCode.Created, newTrip.StatusCode, await newTrip.Content.ReadAsStringAsync());
        var trip = (await Body(newTrip)).Get("id");
        var otherTrip = await factory.Send("POST", $"/api/v1/trips/{trip}/reservations", owner,
            new { title = "Different", category = "activity", idempotencyKey = "shared-token" });
        Assert.AreEqual(HttpStatusCode.Created, otherTrip.StatusCode, await otherTrip.Content.ReadAsStringAsync());
        var list = await Body(await factory.Send("GET", $"/api/v1/trips/{owner.Trip}/reservation-editor", owner));
        Assert.AreEqual(2, list.GetProperty("reservations").GetArrayLength());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Concurrent_create_retries_commit_once_and_headers_are_equivalent(bool cosmos)
    {
        await using var factory = await Factory.Start(cosmos);
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/reservations";
        var payload = new { title = "Synthetic race", category = "hotel", idempotencyKey = "race-token" };
        var requests = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => factory.Send("POST", path, owner, payload)));
        foreach (var response in requests) Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var results = await Task.WhenAll(requests.Select(Body));
        Assert.AreEqual(1, results.Select(value => value.Get("key")).Distinct().Count());
        Assert.AreEqual(1, results.Select(value => value.GetRawText()).Distinct().Count());
        var list = await Body(await factory.Send("GET", $"/api/v1/trips/{owner.Trip}/reservation-editor", owner));
        Assert.AreEqual(1, list.GetProperty("reservations").GetArrayLength());
        var header = await factory.Send("POST", path, owner, new { title = "Synthetic race", category = "hotel" }, "Idempotency-Key", "race-token");
        Assert.AreEqual(HttpStatusCode.Created, header.StatusCode);
        Assert.AreEqual(results[0].GetRawText(), (await Body(header)).GetRawText());
        var alias = await factory.Send("POST", path, owner, payload, "X-Idempotency-Key", "race-token");
        Assert.AreEqual(HttpStatusCode.Created, alias.StatusCode);
        var mismatch = await factory.Send("POST", path, owner, payload, "Idempotency-Key", "different");
        Assert.AreEqual(HttpStatusCode.BadRequest, mismatch.StatusCode);
        var invalid = await factory.Send("POST", path, owner, new { title = "Synthetic", category = "hotel", idempotencyKey = "bad token" });
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        var key = await factory.Send("POST", path, owner, new { title = "Synthetic", category = "hotel", key = "client-key", idempotencyKey = "fresh-token" });
        Assert.AreEqual(HttpStatusCode.BadRequest, key.StatusCode);
        var next = await factory.Send("POST", path, owner, new { title = "Synthetic", category = "hotel", idempotencyKey = "fresh-token" });
        Assert.AreEqual(HttpStatusCode.Created, next.StatusCode);
        Assert.AreNotEqual(results[0].Get("key"), (await Body(next)).Get("key"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Create_retry_tokens_reject_reference_shapes_in_body_and_headers(bool cosmos)
    {
        await using var factory = await Factory.Start(cosmos);
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/reservations";
        var payload = new { title = "Synthetic", category = "hotel" };
        foreach (var token in new[] { "PNR_ABC123", "PNR-ABC123", "record_locator_ABC123", "booking-ABC123",
            "reservation_code_ABC123", "confirmation_ABC123", "ticket-ABC123" })
        {
            var fromBody = await factory.Send("POST", path, owner, new { title = "Synthetic", category = "hotel", idempotencyKey = token });
            Assert.AreEqual(HttpStatusCode.BadRequest, fromBody.StatusCode, token);
            Assert.IsFalse((await fromBody.Content.ReadAsStringAsync()).Contains(token, StringComparison.Ordinal), token);
            foreach (var header in new[] { "Idempotency-Key", "X-Idempotency-Key" })
            {
                var fromHeader = await factory.Send("POST", path, owner, payload, header, token);
                Assert.AreEqual(HttpStatusCode.BadRequest, fromHeader.StatusCode, $"{header}: {token}");
                Assert.IsFalse((await fromHeader.Content.ReadAsStringAsync()).Contains(token, StringComparison.Ordinal), token);
            }
        }
        var list = await Body(await factory.Send("GET", $"/api/v1/trips/{owner.Trip}/reservation-editor", owner));
        Assert.AreEqual(0, list.GetProperty("reservations").GetArrayLength());

        foreach (var token in new[] { "retry-token", "booking-notes", "PNR", "ticket-number" })
        {
            var safe = await factory.Send("POST", path, owner, new { title = "Synthetic", category = "hotel", idempotencyKey = token });
            Assert.AreEqual(HttpStatusCode.Created, safe.StatusCode, await safe.Content.ReadAsStringAsync());
            var replay = await factory.Send("POST", path, owner, payload, "Idempotency-Key", token);
            Assert.AreEqual(HttpStatusCode.Created, replay.StatusCode, await replay.Content.ReadAsStringAsync());
            Assert.AreEqual((await Body(safe)).Get("key"), (await Body(replay)).Get("key"));
        }
        list = await Body(await factory.Send("GET", $"/api/v1/trips/{owner.Trip}/reservation-editor", owner));
        Assert.AreEqual(4, list.GetProperty("reservations").GetArrayLength());
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed record Session(string Trip, string Token, string Csrf);
    private sealed class Factory(WebApplication app, IWorkerGateway gateway, HttpClient client) : IAsyncDisposable
    {
        public IWorkerGateway Gateway => gateway;
        public static async Task<Factory> Start(bool cosmos)
        {
            IWorkerGateway gateway = cosmos ? new CosmosGateway(new Store()) : new TestGateway();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton(gateway);
            builder.Services.RemoveAll<TimeProvider>(); builder.Services.AddSingleton<TimeProvider>(new TestClock());
            var app = builder.Build(); app.UseTravelApi(); await app.StartAsync();
            return new(app, gateway, app.GetTestClient());
        }
        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic", tripTitle = "Synthetic", tripSlug = "synthetic" }, secret: Secret);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Auth(response);
        }
        public async Task<Session> Member(Session owner, string role)
        {
            var invite = await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role });
            return await Auth(await Send("POST", "/api/v1/auth/accept-invite", body: new { token = (await Body(invite)).Get("token"), displayName = "Synthetic " + role }));
        }
        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, string? header = null, string? value = null, string? secret = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            request.Headers.Add("Origin", Origin);
            if (session is not null) { request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}"); request.Headers.Add(Http.CsrfHeader, session.Csrf); }
            if (header is not null) request.Headers.Add(header, value);
            if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
            return await client.SendAsync(request);
        }
        private static async Task<Session> Auth(HttpResponseMessage response)
        {
            var body = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.Get("tripId"), cookie.Split(';')[0].Split('=', 2)[1], body.Get("csrfToken"));
        }
        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); if (gateway is IDisposable disposable) disposable.Dispose(); }
    }

    private sealed class Store : ICosmosStore
    {
        private readonly ConcurrentDictionary<string, CosmosItem> items = new();
        private readonly object gate = new();
        private long version;
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> Get(string id, CancellationToken token) => Task.FromResult(items.GetValueOrDefault(id));
        public Task<bool> Exists(string id, CancellationToken token) => Task.FromResult(items.ContainsKey(id));
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == type && (tripId is null || item.TripId == tripId)).ToArray());
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == "member" &&
                item.Data.GetProperty("user_id").GetString() == user).ToArray());
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token)
        {
            lock (gate)
            {
                foreach (var write in writes)
                {
                    items.TryGetValue(write.Item.Id, out var current);
                    if (current?.ETag != write.Item.ETag) return Task.FromResult(false);
                }
                foreach (var write in writes)
                {
                    if (write.Delete) items.TryRemove(write.Item.Id, out _);
                    else items[write.Item.Id] = write.Item with { ETag = (++version).ToString() };
                }
            }
            return Task.FromResult(true);
        }
    }
}
