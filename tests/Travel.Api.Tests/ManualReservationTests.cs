using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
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
public sealed class ManualReservationTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-reservation-bootstrap-test-only";

    [TestMethod]
    public async Task Manual_metadata_preserves_roles_source_and_revision_without_booking()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var editor = await factory.Member(owner, "editor");
        var viewer = await factory.Member(owner, "viewer");
        var path = $"/api/v1/trips/{owner.Trip}/reservations";
        var editorPath = $"/api/v1/trips/{owner.Trip}/reservation-editor";
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", editorPath, viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", path, viewer, new { title = "Synthetic", category = "hotel" })).StatusCode);
        var denied = await factory.Send("POST", path, editor, new { title = "Synthetic", category = "hotel", bookingReference = "private sentinel" });
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.IsFalse((await denied.Content.ReadAsStringAsync()).Contains("private sentinel", StringComparison.Ordinal));
        var invalid = await factory.Send("POST", path, editor, new { title = "Synthetic passport", category = "hotel" });
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        foreach (var sensitive in new[] { "password=synthetic-value", "Bearer synthetic-token", "confirmation: TEST12",
            "confirmation_code=TEST12", "confirmation-code: TEST12", "record_locator: TEST12", "record-locator: TEST12",
            "Passenger name: Synthetic Person", "passenger_name=Synthetic Person", "Traveler data: synthetic" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("POST", path, editor, new { title = sensitive, category = "hotel" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("POST", path, editor, new { key = "flight", title = "Synthetic", category = "hotel" })).StatusCode);
        var created = await factory.Send("POST", path, editor, new { title = "Synthetic hotel", category = "hotel",
            startsAtUtc = "2027-04-02T09:30+08:00", endsAtUtc = "2027-04-02T10:30+08:00", timeZone = "Asia/Singapore" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var row = await Body(created);
        var key = row.Get("key");
        StringAssert.StartsWith(key, "manual-");
        Assert.AreEqual("unverified", row.Get("status"));
        Assert.AreEqual("unverified", row.Get("sourceStatus"));
        Assert.AreEqual("manual:reservation", row.Get("sourceReference"));
        Assert.AreEqual("2027-04-02T01:30:00.0000000Z", row.Get("startsAtUtc"));
        Assert.AreEqual(1, row.GetProperty("revision").GetInt32());
        Assert.IsFalse(row.GetProperty("confirmed").GetBoolean());
        Assert.IsTrue(row.GetProperty("editableStatus").GetBoolean());
        Assert.IsFalse(row.TryGetProperty("reference", out _));
        var legacyResponse = await factory.Send("GET", path, viewer);
        Assert.AreEqual(HttpStatusCode.OK, legacyResponse.StatusCode);
        var legacy = (await Body(legacyResponse)).GetProperty("reservations")[0];
        Assert.AreEqual("Synthetic hotel", legacy.Get("title"));
        Assert.AreEqual("unverified", legacy.Get("status"));
        Assert.AreEqual("2027-04-02T01:30:00.0000000Z", legacy.Get("startsAtUtc"));
        Assert.AreEqual("2027-04-02T02:30:00.0000000Z", legacy.Get("endsAtUtc"));
        Assert.AreEqual("Asia/Singapore", legacy.Get("timeZone"));
        Assert.AreEqual("", legacy.Get("reference"));
        Assert.IsFalse(legacy.TryGetProperty("revision", out _));
        Assert.AreEqual(HttpStatusCode.Conflict, (await factory.Send("PATCH", path + "/" + key, owner, new { title = "Wrong revision", category = "hotel", revision = 2 })).StatusCode);
        foreach (var sensitive in new[] { "confirmation_code=TEST12", "record-locator: TEST12", "Passenger name: Synthetic Person" })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("PATCH", path + "/" + key, owner,
                new { title = sensitive, category = "hotel", revision = 1 })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("PATCH", path + "/" + key, owner,
                new { title = "Synthetic", category = sensitive, revision = 1 })).StatusCode);
        }
        var edited = await factory.Send("PATCH", path + "/" + key, owner, new { title = "Synthetic changed", category = "activity", status = "optional", revision = 1 });
        Assert.AreEqual(HttpStatusCode.OK, edited.StatusCode, await edited.Content.ReadAsStringAsync());
        var updated = await Body(edited);
        Assert.AreEqual("Synthetic changed", updated.Get("title"));
        Assert.AreEqual("activity", updated.Get("category"));
        Assert.AreEqual("optional", updated.Get("status"));
        Assert.AreEqual("unverified", updated.Get("sourceStatus"));
        Assert.AreEqual(2, updated.GetProperty("revision").GetInt32());
        Assert.IsFalse(updated.GetProperty("confirmed").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, updated.GetProperty("startsAtUtc").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, updated.GetProperty("endsAtUtc").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, updated.GetProperty("timeZone").ValueKind);
        legacy = (await Body(await factory.Send("GET", path, viewer))).GetProperty("reservations")[0];
        Assert.AreEqual("Synthetic changed", legacy.Get("title"));
        Assert.AreEqual("activity", legacy.Get("category"));
        Assert.AreEqual("optional", legacy.Get("status"));
        Assert.AreEqual(JsonValueKind.Null, legacy.GetProperty("startsAtUtc").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, legacy.GetProperty("endsAtUtc").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, legacy.GetProperty("timeZone").ValueKind);
        Assert.AreEqual("", legacy.Get("reference"));
        Assert.AreEqual("unverified", legacy.Get("sourceStatus"));
        Assert.IsFalse(legacy.TryGetProperty("revision", out _));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("PATCH", path + "/" + key, viewer, new { title = "No", category = "hotel", revision = 2 })).StatusCode);
        var list = (await Body(await factory.Send("GET", editorPath, viewer))).GetProperty("reservations");
        Assert.AreEqual(1, list.GetArrayLength());
        Assert.AreEqual("Synthetic changed", list[0].Get("title"));
        var retimed = await factory.Send("PATCH", path + "/" + key, owner, new { title = "Synthetic retimed", category = "hotel", revision = 2,
            startsAtUtc = "2027-04-03T08:00+08:00", endsAtUtc = "2027-04-03T09:00+08:00", timeZone = "UTC" });
        Assert.AreEqual(HttpStatusCode.OK, retimed.StatusCode, await retimed.Content.ReadAsStringAsync());
        legacy = (await Body(await factory.Send("GET", path, viewer))).GetProperty("reservations")[0];
        Assert.AreEqual("Synthetic retimed", legacy.Get("title"));
        Assert.AreEqual("hotel", legacy.Get("category"));
        Assert.AreEqual("optional", legacy.Get("status"));
        Assert.AreEqual("2027-04-03T00:00:00.0000000Z", legacy.Get("startsAtUtc"));
        Assert.AreEqual("2027-04-03T01:00:00.0000000Z", legacy.Get("endsAtUtc"));
        Assert.AreEqual("UTC", legacy.Get("timeZone"));
        var sources = (await Body(await factory.Send("GET", $"/api/v1/trips/{owner.Trip}/sources", viewer))).GetProperty("sources");
        Assert.AreEqual("manual:reservation", sources[0].Get("reference"));
        Assert.AreEqual("unverified", sources[0].Get("status"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("GET", $"/api/v1/trips/{Guid.NewGuid()}/reservations/manual", owner)).StatusCode);
        var interval = await factory.Send("POST", path, editor, new { title = "Synthetic interval", category = "hotel",
            startsAtUtc = "2027-04-02T01:30:00Z", endsAtUtc = "2027-04-02T01:30:00.5000000Z", timeZone = "Asia/Singapore" });
        Assert.AreEqual(HttpStatusCode.Created, interval.StatusCode, await interval.Content.ReadAsStringAsync());
        var timed = await Body(interval);
        Assert.AreEqual("2027-04-02T01:30:00.0000000Z", timed.Get("startsAtUtc"));
        Assert.AreEqual("2027-04-02T01:30:00.5000000Z", timed.Get("endsAtUtc"));
    }

    [TestMethod]
    public async Task Imported_reservations_keep_provenance_and_never_gain_confirmation_from_edits()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var editor = await factory.Member(owner, "editor");
        var path = $"/api/v1/trips/{owner.Trip}/reservations";
        var editorPath = $"/api/v1/trips/{owner.Trip}/reservation-editor";
        Assert.AreEqual(HttpStatusCode.Created, (await factory.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);
        var legacy = (await Body(await factory.Send("GET", path, editor))).GetProperty("reservations");
        Assert.AreEqual("SG-TEST-R1", legacy[1].Get("reference"));
        Assert.AreEqual("SG-TEST-R2", legacy[0].Get("reference"));
        Assert.IsFalse(legacy[1].TryGetProperty("revision", out _));
        Assert.AreEqual("2027-04-02T14:00:00Z", legacy[1].Get("startsAtUtc"));
        Assert.AreEqual("2027-04-04T04:00:00Z", legacy[1].Get("endsAtUtc"));
        Assert.AreEqual("Asia/Singapore", legacy[1].Get("timeZone"));
        var before = (await Body(await factory.Send("GET", editorPath, editor))).GetProperty("reservations");
        Assert.AreEqual("confirmed", before[1].Get("status"));
        Assert.IsFalse(before[1].TryGetProperty("reference", out _));
        await factory.Gateway.Query("UPDATE sources SET url=? WHERE trip_id=? AND key='hotel'", ["https://user:secret@example.test/path?token=private", owner.Trip], default);
        var unsafeUrl = (await Body(await factory.Send("GET", editorPath, editor))).GetProperty("reservations")[1];
        Assert.AreEqual(JsonValueKind.Null, unsafeUrl.GetProperty("sourceUrl").ValueKind);
        await factory.Gateway.Query("UPDATE sources SET url=? WHERE trip_id=? AND key='hotel'", ["https://example.test/source", owner.Trip], default);
        var safeUrl = (await Body(await factory.Send("GET", editorPath, editor))).GetProperty("reservations")[1];
        Assert.AreEqual("https://example.test/source", safeUrl.Get("sourceUrl"));
        var changed = await factory.Send("PATCH", path + "/hotel", editor, new { title = "Synthetic hotel edit", category = "lodging", revision = 1 });
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode, await changed.Content.ReadAsStringAsync());
        var hotel = await Body(changed);
        Assert.AreEqual("SG-TEST:hotel", hotel.Get("sourceReference"));
        Assert.AreEqual("confirmed", hotel.Get("sourceStatus"));
        Assert.AreEqual("unverified", hotel.Get("status"));
        Assert.IsFalse(hotel.GetProperty("confirmed").GetBoolean());
        Assert.IsFalse(hotel.GetProperty("editableStatus").GetBoolean());
        Assert.AreEqual("Synthetic hotel", hotel.GetProperty("original").GetProperty("title").GetString());
        Assert.AreEqual("confirmed", hotel.GetProperty("original").GetProperty("status").GetString());
        Assert.AreEqual("2027-04-02T14:00:00Z", hotel.GetProperty("original").GetProperty("startsAtUtc").GetString());
        Assert.AreEqual(JsonValueKind.Null, hotel.GetProperty("startsAtUtc").ValueKind);
        Assert.IsFalse(hotel.TryGetProperty("reference", out _));
        var baseline = (await factory.Gateway.Query("SELECT title,status FROM reservations WHERE key='hotel'", [], default)).First!.Value;
        Assert.AreEqual("Synthetic hotel", baseline.Text("title"));
        Assert.AreEqual("confirmed", baseline.Text("status"));
        legacy = (await Body(await factory.Send("GET", path, editor))).GetProperty("reservations");
        Assert.AreEqual("SG-TEST-R1", legacy[1].Get("reference"));
        Assert.AreEqual("Synthetic hotel", legacy[1].Get("title"));
        Assert.AreEqual("hotel", legacy[1].Get("category"));
        Assert.AreEqual("confirmed", legacy[1].Get("status"));
        Assert.AreEqual("2027-04-02T14:00:00Z", legacy[1].Get("startsAtUtc"));
        Assert.AreEqual("2027-04-04T04:00:00Z", legacy[1].Get("endsAtUtc"));
        Assert.AreEqual("Asia/Singapore", legacy[1].Get("timeZone"));
        var edits = (await factory.Gateway.Query("SELECT revision,status FROM m02_reservation_edits WHERE reservation_id=?", [hotel.Get("id")], default)).Rows;
        Assert.AreEqual(1, edits.Count);
        Assert.AreEqual("unverified", edits[0].Text("status"));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("PATCH", path + "/flight", editor, new { title = "Synthetic", category = "flight", revision = 1, status = "confirmed" })).StatusCode);
        var flight = await factory.Send("PATCH", path + "/flight", editor, new { title = "Synthetic flight edit", category = "flight", revision = 1 });
        Assert.AreEqual(HttpStatusCode.OK, flight.StatusCode);
        var conflicted = await Body(flight);
        Assert.AreEqual("conflicted", conflicted.Get("status"));
        Assert.AreEqual("unverified", conflicted.Get("sourceStatus"));
        Assert.IsFalse(conflicted.GetProperty("confirmed").GetBoolean());
    }

    [TestMethod]
    public async Task Cosmos_manual_and_imported_reservations_share_revisions_and_source_semantics()
    {
        var store = new Store();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId(); var trip = TokenService.NewId(); var now = "2026-12-21T00:00:00Z";
        await gateway.Query(Sql.Bootstrap, [owner, owner, trip, TokenService.Hash("recovery"), TokenService.Hash("session"), TokenService.NewId(),
            TokenService.Hash("csrf"), "Synthetic", "2027-01-01T00:00:00Z", "2027-01-01T00:00:00Z", "Synthetic", "synthetic", TokenService.Hash("recovery"), now], default);
        var editor = TokenService.NewId();
        await gateway.Query(Sql.Invite, [TokenService.NewId(), trip, owner, null, "editor", TokenService.Hash("invite"), "2027-01-01T00:00:00Z", now, trip, owner, null, null, null, "editor", trip, null, trip, null, trip, null, now], default);
        await gateway.Query(Sql.Redeem, [TokenService.NewId(), editor, TokenService.Hash("editor-session"), TokenService.NewId(), TokenService.Hash("editor-csrf"), "Synthetic editor", now, "2027-01-01T00:00:00Z", TokenService.Hash("invite"), now, null], default);
        var key = "manual-synthetic"; var id = TokenService.NewId();
        var result = await gateway.Query(SqlText("ManualReservationSql", "Command"), Arguments("create", trip, editor, key, id, 0,
            starts: "2027-04-02T01:30:00Z", ends: "2027-04-02T02:30:00Z", zone: "Asia/Singapore"), default);
        Assert.AreEqual(1, result.Rows.Count);
        var row = (await gateway.Query(SqlText("ManualReservationSql", "Read"), [trip, key], default)).First!.Value;
        Assert.AreEqual("unverified", row.Text("source_status"));
        Assert.AreEqual("manual:reservation", row.Text("source_reference"));
        Assert.AreEqual(1L, row.Number("revision"));
        var legacyManual = (await gateway.Query(SqlText("ImportSql", "Reservations"), [trip], default)).Rows.Single(item => item.Text("key") == key);
        Assert.AreEqual("Synthetic", legacyManual.Text("title"));
        Assert.AreEqual("", legacyManual.Text("reference"));
        Assert.AreEqual("2027-04-02T01:30:00Z", legacyManual.Text("starts_at_utc"));
        Assert.AreEqual("2027-04-02T02:30:00Z", legacyManual.Text("ends_at_utc"));
        Assert.AreEqual("Asia/Singapore", legacyManual.Text("time_zone"));
        Assert.IsFalse(legacyManual.TryGetProperty("revision", out _));
        var manualSource = (await gateway.Query(SqlText("ImportSql", "Source"), [trip, "manual-reservation"], default)).First!.Value;
        Assert.AreEqual("unverified", manualSource.Text("status"));
        var freshness = (await gateway.Query(SqlText("M07Sql", "Source"), [trip, "manual-reservation"], default)).First!.Value;
        Assert.AreEqual("unverified", freshness.Text("status"));
        await gateway.Query(SqlText("M07Sql", "Freshness"), [TokenService.NewId(), 1, 60, null, now, trip, "manual-reservation", owner], default);
        row = (await gateway.Query(SqlText("ManualReservationSql", "Read"), [trip, key], default)).First!.Value;
        Assert.AreEqual(1L, row.Number("source_stale"));
        legacyManual = (await gateway.Query(SqlText("ImportSql", "Reservations"), [trip], default)).Rows.Single(item => item.Text("key") == key);
        Assert.AreEqual(1L, legacyManual.Number("source_stale"));
        Assert.AreEqual(60L, legacyManual.Number("source_max_age_seconds"));
        var verified = "2026-12-21T01:00:00Z";
        await gateway.Query(SqlText("ImportSql", "UpdateSource"), [verified, verified, trip, "manual-reservation", trip, owner], default);
        row = (await gateway.Query(SqlText("ManualReservationSql", "Read"), [trip, key], default)).First!.Value;
        Assert.AreEqual(0L, row.Number("source_stale"));
        Assert.AreEqual(verified, row.Text("source_checked_at"));
        Assert.AreEqual("unverified", row.Text("source_status"));
        legacyManual = (await gateway.Query(SqlText("ImportSql", "Reservations"), [trip], default)).Rows.Single(item => item.Text("key") == key);
        Assert.AreEqual(0L, legacyManual.Number("source_stale"));
        Assert.AreEqual(verified, legacyManual.Text("source_checked_at"));
        Assert.AreEqual(0, (await gateway.Query(SqlText("ManualReservationSql", "Command"), Arguments("edit", trip, editor, key, id, 2), default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(SqlText("ManualReservationSql", "Command"), Arguments("edit", trip, editor, key, id, 1,
            title: "Synthetic changed", category: "activity", status: "optional"), default)).Rows.Count);
        Assert.AreEqual(2L, (await gateway.Query(SqlText("ManualReservationSql", "Read"), [trip, key], default)).First!.Value.Number("revision"));
        legacyManual = (await gateway.Query(SqlText("ImportSql", "Reservations"), [trip], default)).Rows.Single(item => item.Text("key") == key);
        Assert.AreEqual("Synthetic changed", legacyManual.Text("title"));
        Assert.AreEqual("activity", legacyManual.Text("category"));
        Assert.AreEqual("optional", legacyManual.Text("status"));
        Assert.IsNull(legacyManual.OptionalText("starts_at_utc"));
        Assert.IsNull(legacyManual.OptionalText("ends_at_utc"));
        Assert.IsNull(legacyManual.OptionalText("time_zone"));
        Assert.AreEqual("", legacyManual.Text("reference"));
        Assert.IsFalse(legacyManual.TryGetProperty("revision", out _));
        var source = TokenService.NewId(); var hotel = TokenService.NewId();
        var fixture = JsonSerializer.Serialize(new
        {
            sources = new[] { new { id = source, key = "hotel", reference = "synthetic:hotel", type = "synthetic", status = "confirmed", checkedAt = now } },
            reservations = new[] { new { id = hotel, key = "hotel", title = "Synthetic hotel", category = "hotel", reference = "synthetic",
                status = "confirmed", sourceId = source, sourceReference = "synthetic:hotel",
                startsAtUtc = "2027-04-02T14:00:00Z", endsAtUtc = "2027-04-04T04:00:00Z", timeZone = "Asia/Singapore" } },
            itinerary = Array.Empty<object>(), documents = Array.Empty<object>(), conflicts = Array.Empty<object>(), transportation = Array.Empty<object>(),
            readiness = new { displayTimeZone = "UTC", dietaryRequirement = "synthetic", suitableOptions = Array.Empty<string>(), entryRequirement = "synthetic", entryStatus = "unverified" }
        });
        await gateway.Query(SqlText("ImportSql", "Import"), [TokenService.NewId(), trip, "SG-TEST", owner, now, fixture], default);
        Assert.AreEqual(1, (await gateway.Query(SqlText("ManualReservationSql", "Command"), Arguments("edit", trip, owner, "hotel", hotel, 1,
            category: "lodging"), default)).Rows.Count);
        var imported = (await gateway.Query(SqlText("ManualReservationSql", "Read"), [trip, "hotel"], default)).First!.Value;
        Assert.AreEqual("unverified", imported.Text("status"));
        Assert.AreEqual("synthetic:hotel", imported.Text("source_reference"));
        Assert.AreEqual(2L, imported.Number("revision"));
        var legacyImported = (await gateway.Query(SqlText("ImportSql", "Reservations"), [trip], default)).Rows.Single(item => item.Text("key") == "hotel");
        Assert.AreEqual("synthetic", legacyImported.Text("reference"));
        Assert.AreEqual("Synthetic hotel", legacyImported.Text("title"));
        Assert.AreEqual("hotel", legacyImported.Text("category"));
        Assert.AreEqual("confirmed", legacyImported.Text("status"));
        Assert.AreEqual("2027-04-02T14:00:00Z", legacyImported.Text("starts_at_utc"));
        Assert.AreEqual("2027-04-04T04:00:00Z", legacyImported.Text("ends_at_utc"));
        Assert.AreEqual("Asia/Singapore", legacyImported.Text("time_zone"));
        var archive = (await gateway.Query(SqlText("M07Sql", "Reservations"), [trip], default)).Rows;
        Assert.IsTrue(archive.Any(item => item.Text("key") == key));
        Assert.AreEqual("unverified", archive.Single(item => item.Text("key") == "hotel").Text("status"));
    }

    private static object?[] Arguments(string kind, string trip, string actor, string key, string id, long revision, string title = "Synthetic",
        string category = "hotel", string? status = null, string? starts = null, string? ends = null, string? zone = null) =>
        [TokenService.NewId(), kind, trip, actor, id, key, title, category, kind == "create" ? status ?? "unverified" : status, starts, ends, zone,
            typeof(ManualReservations).GetMethod("SourceId", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [trip]),
            revision, "2026-12-21T00:00:00Z", trip, actor, kind, trip, key, kind, trip, key, revision];

    private static string SqlText(string type, string field) =>
        (string)typeof(ManualReservations).Assembly.GetType(type == "M07Sql" ? "Travel.Api." + type : "Travel.Api.Data." + type)!
            .GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed record Session(string Trip, string Token, string Csrf);
    private sealed class Factory(WebApplication app, TestGateway gateway, HttpClient client) : IAsyncDisposable
    {
        public TestGateway Gateway => gateway;
        public static async Task<Factory> Start()
        {
            var gateway = new TestGateway();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton<IWorkerGateway>(gateway);
            var app = builder.Build(); app.UseTravelApi(); await app.StartAsync();
            return new(app, gateway, app.GetTestClient());
        }
        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic", tripTitle = "Synthetic", tripSlug = "synthetic" }, secret: Secret);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            return await Auth(response);
        }
        public async Task<Session> Member(Session owner, string role)
        {
            var invite = await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role });
            var token = (await Body(invite)).Get("token");
            return await Auth(await Send("POST", "/api/v1/auth/accept-invite", body: new { token, displayName = "Synthetic " + role }));
        }
        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, string? secret = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            request.Headers.Add("Origin", Origin);
            if (session is not null) { request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}"); request.Headers.Add(Http.CsrfHeader, session.Csrf); }
            if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
            return await client.SendAsync(request);
        }
        private static async Task<Session> Auth(HttpResponseMessage response)
        {
            var body = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.Get("tripId"), cookie.Split(';')[0].Split('=', 2)[1], body.Get("csrfToken"));
        }
        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); gateway.Dispose(); }
    }
    private sealed class Store : ICosmosStore
    {
        private readonly ConcurrentDictionary<string, CosmosItem> items = new();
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
            foreach (var write in writes)
                if (write.Delete) items.TryRemove(write.Item.Id, out _);
                else items[write.Item.Id] = write.Item;
            return Task.FromResult(true);
        }
    }
}
