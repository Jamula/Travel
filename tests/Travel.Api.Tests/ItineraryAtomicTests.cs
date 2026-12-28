using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class ItineraryAtomicTests
{
    [TestMethod]
    public async Task Explicit_confirmation_rechecks_staleness_after_the_entry_read_on_both_providers()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var path = $"/api/v1/trips/{owner.Trip}/itinerary";
            await host.Import(owner);
            var entry = (await host.Body(await host.Send("GET", path, owner))).GetProperty("itinerary")[0];
            var id = entry.Get("id");
            var edit = new { status = "confirmed", title = "Synthetic atomic edit", revision = 1, idempotencyKey = "atomic" };
            host.Gateway.BeforeEdit = async () =>
                await host.Raw.Query(FreshnessSql, [TokenService.NewId(), 1, 60, null, Http.Stamp(host.Clock.GetUtcNow()), owner.Trip, "hotel", owner.UserId], default);
            var failed = await host.Send("PATCH", path + "/" + id, owner, edit);
            Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode, await failed.Content.ReadAsStringAsync());
            Assert.AreEqual("invalid_itinerary", (await host.Body(failed)).GetProperty("error").Get("code"));
            var current = await host.Body(await host.Send("GET", path + "/" + id, owner));
            Assert.AreEqual("Synthetic arrival", current.Get("title"));
            Assert.AreEqual(1, current.GetProperty("revision").GetInt64());
            Assert.AreEqual("stale", current.Get("sourceStatus"));
            Assert.AreEqual(0, (await host.Raw.Query(SqlText("ItineraryCommand"), [owner.Trip, owner.UserId, "atomic"], default)).Rows.Count);
            var raw = await host.Raw.Query(SqlText("ItineraryEdit"), Edit(owner, id, "raw", "confirmed"), default);
            Assert.AreEqual(0, raw.Rows.Count);
            var verified = await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/sources/hotel", owner, new { checkedAt = "2026-12-21T12:00:00Z" });
            Assert.AreEqual(HttpStatusCode.OK, verified.StatusCode, await verified.Content.ReadAsStringAsync());
            var retry = await host.Send("PATCH", path + "/" + id, owner, edit);
            Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode, await retry.Content.ReadAsStringAsync());
            Assert.AreEqual(2, (await host.Body(retry)).GetProperty("revision").GetInt64());
        }
    }

    [TestMethod]
    public async Task Confirmation_checks_the_exact_max_age_and_preserves_implicit_confirmed_edits()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var path = $"/api/v1/trips/{owner.Trip}/itinerary";
            await host.Import(owner);
            var id = (await host.Body(await host.Send("GET", path, owner))).GetProperty("itinerary")[0].Get("id");
            var freshness = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/freshness/hotel", owner,
                new { stale = false, maxAgeSeconds = 60, checkedAt = "2026-12-21T11:59:00.0000001Z" });
            Assert.AreEqual(HttpStatusCode.OK, freshness.StatusCode, await freshness.Content.ReadAsStringAsync());
            var first = await host.Send("PATCH", path + "/" + id, owner, new { status = "confirmed", revision = 1 });
            Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
            host.Clock.Advance(TimeSpan.FromTicks(1));
            var expired = await host.Send("PATCH", path + "/" + id, owner, new { status = "confirmed", revision = 2 });
            Assert.AreEqual(HttpStatusCode.BadRequest, expired.StatusCode, await expired.Content.ReadAsStringAsync());
            Assert.AreEqual("invalid_itinerary", (await host.Body(expired)).GetProperty("error").Get("code"));
            var raw = await host.Raw.Query(SqlText("ItineraryEdit"), Edit(owner, id, "raw-expired", "confirmed", 2, Http.Stamp(host.Clock.GetUtcNow())), default);
            Assert.AreEqual(0, raw.Rows.Count);
            var implicitEdit = await host.Send("PATCH", path + "/" + id, owner, new { title = "Synthetic implicit edit", revision = 2 });
            Assert.AreEqual(HttpStatusCode.OK, implicitEdit.StatusCode, await implicitEdit.Content.ReadAsStringAsync());
            var updated = await host.Body(implicitEdit);
            Assert.AreEqual("confirmed", updated.Get("status"));
            Assert.AreEqual("stale", updated.Get("sourceStatus"));
            Assert.AreEqual(3, updated.GetProperty("revision").GetInt64());
        }
    }

    [TestMethod]
    public async Task Cosmos_confirmation_retries_when_the_source_changes_after_the_provider_read()
    {
        var store = new CosmosGatewayTests.FakeCosmosStore();
        var racing = new RacingStore(store);
        await using var host = await Host.Start(true, racing);
        var owner = await host.Bootstrap();
        await host.Import(owner);
        var path = $"/api/v1/trips/{owner.Trip}/itinerary";
        var id = (await host.Body(await host.Send("GET", path, owner))).GetProperty("itinerary")[0].Get("id");
        var source = new CosmosGateway(store);
        racing.BeforeCommit = async () => await source.Query(FreshnessSql,
            [TokenService.NewId(), 1, 60, null, Http.Stamp(host.Clock.GetUtcNow()), owner.Trip, "hotel", owner.UserId], default);
        var failed = await host.Send("PATCH", path + "/" + id, owner, new { status = "confirmed", revision = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode, await failed.Content.ReadAsStringAsync());
        Assert.AreEqual("invalid_itinerary", (await host.Body(failed)).GetProperty("error").Get("code"));
        Assert.AreEqual(1, racing.Races);
        var current = await host.Body(await host.Send("GET", path + "/" + id, owner));
        Assert.AreEqual(1, current.GetProperty("revision").GetInt64());
        Assert.AreEqual("stale", current.Get("sourceStatus"));
    }

    [TestMethod]
    public async Task Exact_fixture_pairs_are_rejected_without_duplicate_rows_but_true_retries_succeed()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{owner.Trip}:SG-TEST:itinerary:arrival")).AsSpan(0, 16)).ToString("D");
            var source = TokenService.NewId();
            var now = Http.Stamp(host.Clock.GetUtcNow());
            var payload = JsonSerializer.Serialize(new { title = "Synthetic manual collision", kind = "activity", status = "unverified", dateOnly = true,
                localDate = "2027-04-02", position = 1 });
            var manual = await host.Raw.Query(SqlText("ItineraryCreate"), [TokenService.NewId(), owner.Trip, owner.UserId, "manual", "fingerprint", id, "arrival",
                source, payload, now, owner.Trip, owner.UserId, owner.Trip, id, "arrival", "arrival", id, owner.Trip, owner.UserId, "manual"], default);
            Assert.AreEqual(1, manual.Rows.Count);
            var failed = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" });
            Assert.AreEqual(HttpStatusCode.Conflict, failed.StatusCode, await failed.Content.ReadAsStringAsync());
            Assert.AreEqual("itinerary_collision", (await host.Body(failed)).GetProperty("error").Get("code"));
            var entries = (await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/itinerary", owner))).GetProperty("itinerary");
            Assert.AreEqual(1, entries.GetArrayLength());
            Assert.AreEqual(id, entries[0].Get("id"));
            Assert.AreEqual("Synthetic manual collision", entries[0].Get("title"));
            if (cosmos) Assert.IsFalse(host.Store!.Snapshot().Any(item => item.Type == "import"));
            else Assert.AreEqual(0, (await host.Raw.Query("SELECT id FROM trip_imports WHERE trip_id=?", [owner.Trip], default)).Rows.Count);

            await using var retryHost = await Host.Start(cosmos);
            var retryOwner = await retryHost.Bootstrap();
            await retryHost.Import(retryOwner);
            var retry = await retryHost.Send("POST", $"/api/v1/trips/{retryOwner.Trip}/import", retryOwner, new { fixture = "SG-TEST" });
            Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode, await retry.Content.ReadAsStringAsync());
            var retryEntries = (await retryHost.Body(await retryHost.Send("GET", $"/api/v1/trips/{retryOwner.Trip}/itinerary", retryOwner))).GetProperty("itinerary");
            Assert.AreEqual(3, retryEntries.GetArrayLength());
        }
    }

    private static object?[] Edit(Host.Session owner, string entry, string key, string status, int revision = 1, string now = "2026-12-21T12:00:00.0000000Z") =>
        [TokenService.NewId(), owner.Trip, owner.UserId, key, "fingerprint", entry, "arrival", revision,
            JsonSerializer.Serialize(new { title = "Synthetic raw edit", kind = "arrival", status, dateOnly = false, startsAtUtc = "2027-04-02T01:30:00Z",
                timeZone = "Asia/Singapore", position = 1 }), now, owner.Trip, owner.UserId, owner.Trip, entry, revision, owner.Trip, owner.UserId, key];

    private static string SqlText(string field) => (string)typeof(TripImport).Assembly.GetType("Travel.Api.Data.ImportSql")!
        .GetField(field, BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;
    private static readonly string FreshnessSql = (string)typeof(Reliability).Assembly.GetType("Travel.Api.M07Sql")!
        .GetField("Freshness", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;

    private sealed class HookGateway(IWorkerGateway raw) : IWorkerGateway
    {
        public Func<Task>? BeforeEdit { get; set; }
        public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token)
        {
            if (sql == SqlText("ItineraryEdit") && BeforeEdit is { } hook) { BeforeEdit = null; await hook(); }
            return await raw.Query(sql, parameters, token);
        }
        public Task<bool> Health(CancellationToken token) => raw.Health(token);
        public Task<bool> DocumentExists(string key, CancellationToken token) => raw.DocumentExists(key, token);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => raw.GetDocument(key, token);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => raw.PutDocument(key, content, token);
    }

    private sealed class RacingStore(ICosmosStore raw) : ICosmosStore
    {
        public Func<Task>? BeforeCommit { get; set; }
        public int Races { get; private set; }
        public Task<bool> Health(CancellationToken token) => raw.Health(token);
        public Task<CosmosItem?> Get(string id, CancellationToken token) => raw.Get(id, token);
        public Task<bool> Exists(string id, CancellationToken token) => raw.Exists(id, token);
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? trip, CancellationToken token) => raw.List(type, trip, token);
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) => raw.Memberships(user, token);
        public async Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token)
        {
            if (BeforeCommit is { } hook && writes.Any(write => write.Item.Type == "itinerary-command"))
            {
                BeforeCommit = null; Races++; await hook();
            }
            return await raw.Commit(writes, token);
        }
    }

    private sealed class Host(WebApplication app, HttpClient client, TestGateway sqlite, IWorkerGateway raw, HookGateway gateway,
        TestClock clock, CosmosGatewayTests.FakeCosmosStore? store) : IAsyncDisposable
    {
        public IWorkerGateway Raw { get; } = raw;
        public HookGateway Gateway { get; } = gateway;
        public TestClock Clock { get; } = clock;
        public CosmosGatewayTests.FakeCosmosStore? Store { get; } = store;
        public static async Task<Host> Start(bool cosmos, ICosmosStore? supplied = null)
        {
            var sqlite = new TestGateway();
            var store = cosmos ? supplied as CosmosGatewayTests.FakeCosmosStore ?? new CosmosGatewayTests.FakeCosmosStore() : null;
            IWorkerGateway raw = cosmos ? new CosmosGateway(supplied ?? store!) : sqlite;
            var gateway = new HookGateway(raw);
            var clock = new TestClock();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-atomic-bootstrap-test-only", ["Travel:AllowedOrigins:0"] = "https://travel.test"
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(clock);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, app.GetTestClient(), sqlite, raw, gateway, clock, store);
        }

        public async Task<Session> Bootstrap()
        {
            var result = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic atomic owner", tripTitle = "Synthetic trip", tripSlug = "synthetic" });
            Assert.AreEqual(HttpStatusCode.Created, result.StatusCode, await result.Content.ReadAsStringAsync());
            var body = await Body(result);
            var cookie = result.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.Get("tripId"), body.Get("userId"), cookie.Split(';')[0].Split('=', 2)[1], body.Get("csrfToken"));
        }

        public async Task Import(Session session)
        {
            var response = await Send("POST", $"/api/v1/trips/{session.Trip}/import", session, new { fixture = "SG-TEST" });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            request.Headers.Add("Origin", "https://travel.test");
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            else request.Headers.Add(Http.BootstrapHeader, "synthetic-atomic-bootstrap-test-only");
            return await client.SendAsync(request);
        }

        public async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); sqlite.Dispose(); }
        public sealed record Session(string Trip, string UserId, string Token, string Csrf);
    }
}
