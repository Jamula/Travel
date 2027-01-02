using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class ArchiveOwnerVerificationTests
{
    private const string QuerySecret = "SYNTHETIC-QUERY-SENTINEL";
    private const string ItinerarySecret = "SYNTHETIC-ITINERARY-SENTINEL";
    private const string ReservationSecret = "SYNTHETIC-RESERVATION-SENTINEL";
    private const string BookingSecret = "SYNTHETIC-BOOKING-SENTINEL";
    private const string LinkSecret = "SYNTHETIC-LINK-SENTINEL";
    private const string SourceSecret = "SYNTHETIC-SOURCE-SENTINEL";
    private const string EntrySecret = "SYNTHETIC-ENTRY-SENTINEL";
    private const string Preferences = "Synthetic preferences";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Archive_export_and_both_restore_routes_deny_viewers_and_owners_of_another_trip(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other");
        var editor = await host.User(owner, owner.Trip, "editor");
        var viewer = await host.User(owner, owner.Trip, "viewer");
        var otherOwner = await host.User(owner, other, "owner");
        var unknown = Guid.NewGuid().ToString("D");
        var operations = new (string Method, string Suffix)[]
        {
            ("POST", "/archive"), ("GET", "/archive/export"), ("POST", "/restore"), ("POST", "/archive/restore")
        };

        await Error(host, HttpStatusCode.Conflict, "conflict", "GET", $"/api/v1/trips/{owner.Trip}/archive/export", owner);
        await Error(host, HttpStatusCode.Conflict, "conflict", "POST", $"/api/v1/trips/{owner.Trip}/archive/restore", owner);
        await Error(host, HttpStatusCode.BadRequest, "invalid_request", "POST", $"/api/v1/trips/{owner.Trip}/archive", owner, new { revision = 0 });
        foreach (var (method, suffix) in operations)
        {
            var path = $"/api/v1/trips/{owner.Trip}{suffix}";
            await Error(host, HttpStatusCode.Unauthorized, "unauthorized", method, path);
            await Error(host, HttpStatusCode.Forbidden, "forbidden", method, path, editor);
            await Error(host, HttpStatusCode.Forbidden, "forbidden", method, path, viewer);
            await Error(host, HttpStatusCode.NotFound, "not_found", method, $"/api/v1/trips/{owner.Trip}{suffix}", otherOwner);
            await Error(host, HttpStatusCode.NotFound, "not_found", method, $"/api/v1/trips/{other}{suffix}", viewer);
            await Error(host, HttpStatusCode.NotFound, "not_found", method, $"/api/v1/trips/{unknown}{suffix}", owner);
        }
        await Error(host, HttpStatusCode.NotFound, "not_found", "GET", $"/api/v1/trips/{owner.Trip}/archive", otherOwner);

        var archived = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive", owner, new { revision = 1 }));
        Assert.AreEqual("archived", archived.GetProperty("state").GetString());
        Assert.AreEqual(2L, archived.GetProperty("revision").GetInt64());
        await Error(host, HttpStatusCode.Conflict, "conflict", "POST", $"/api/v1/trips/{owner.Trip}/archive", owner);
        await Error(host, HttpStatusCode.Conflict, "conflict", "POST", $"/api/v1/trips/{owner.Trip}/archive/restore", owner, new { revision = 1 });
        var export = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/export", owner));
        Assert.AreEqual(owner.Trip, export.GetProperty("tripId").GetString());
        Assert.IsFalse(export.GetRawText().Contains(other, StringComparison.Ordinal));
        foreach (var suffix in new[] { "/restore", "/archive/restore" })
        {
            await Error(host, HttpStatusCode.Forbidden, "forbidden", "POST", $"/api/v1/trips/{owner.Trip}{suffix}", viewer);
            await Error(host, HttpStatusCode.Forbidden, "forbidden", "POST", $"/api/v1/trips/{owner.Trip}{suffix}", editor);
            await Error(host, HttpStatusCode.NotFound, "not_found", "POST", $"/api/v1/trips/{owner.Trip}{suffix}", otherOwner);
        }
        await Error(host, HttpStatusCode.Forbidden, "forbidden", "GET", $"/api/v1/trips/{owner.Trip}/archive/export", viewer);
        await Error(host, HttpStatusCode.NotFound, "not_found", "GET", $"/api/v1/trips/{owner.Trip}/archive/export", otherOwner);
        await Error(host, HttpStatusCode.Conflict, "conflict", "GET", $"/api/v1/trips/{other}/archive/export", otherOwner);
        var restored = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive/restore", owner, new { revision = 2 }));
        Assert.AreEqual("unscheduled", restored.GetProperty("state").GetString());
        Assert.AreEqual(3L, restored.GetProperty("revision").GetInt64());
        await Error(host, HttpStatusCode.Conflict, "conflict", "POST", $"/api/v1/trips/{owner.Trip}/restore", owner);
        var rearchived = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive", owner);
        Assert.AreEqual(HttpStatusCode.OK, rearchived.StatusCode, await rearchived.Content.ReadAsStringAsync());
        restored = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/restore", owner, new { revision = 4 }));
        Assert.AreEqual("unscheduled", restored.GetProperty("state").GetString());
        Assert.AreEqual(5L, restored.GetProperty("revision").GetInt64());
        var untouched = await host.Body(await host.Send("GET", $"/api/v1/trips/{other}", otherOwner));
        Assert.AreEqual(1L, untouched.GetProperty("revision").GetInt64());
        Assert.AreEqual("unscheduled", untouched.GetProperty("state").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Export_allowlist_and_restore_preserve_only_selected_trip_records(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other");
        await host.Import(owner.Trip, owner);
        await host.Import(other, owner);
        await host.Entry(owner.Trip, "memories", owner, "Synthetic memory", "Synthetic safe memory");
        await host.Entry(owner.Trip, "lessons", owner, "Synthetic lesson", "Synthetic safe lesson");
        await host.Entry(other, "memories", owner, "Synthetic other memory", "Synthetic other trip only");
        await host.Entry(other, "lessons", owner, "Synthetic other lesson", "Synthetic other trip only");
        var documentKey = "sg-test-itinerary";
        byte[] bytes = [1, 2, 3, 4];
        await host.Gateway.PutDocument($"{owner.Trip}.{documentKey}", bytes, default);
        var updated = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { revision = 1, budget = 12.50m, currency = "USD", timeZone = "UTC", preferences = new { notes = Preferences } });
        Assert.AreEqual(HttpStatusCode.OK, updated.StatusCode, await updated.Content.ReadAsStringAsync());
        await host.SeedLegacySecrets(owner.Trip);

        var before = await host.Records(owner.Trip, owner);
        var otherBefore = await host.Records(other, owner);
        var archived = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive", owner, new { revision = 2 }));
        Assert.AreEqual("archived", archived.GetProperty("state").GetString());
        var snapshot = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive", owner));
        var export = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/export", owner));
        CollectionAssert.AreEquivalent(new[] { "format", "version", "tripId", "slug", "title", "startDate", "endDate", "archivedAt", "memories", "lessons", "itinerary", "reservations", "sources" },
            export.EnumerateObject().Select(item => item.Name).ToArray());
        Assert.AreEqual("travel-trip-archive", export.GetProperty("format").GetString());
        Assert.AreEqual(1, export.GetProperty("version").GetInt32());
        Assert.AreEqual(owner.Trip, export.GetProperty("tripId").GetString());
        Assert.AreEqual("owner", export.GetProperty("slug").GetString());
        Assert.AreEqual("Owner trip", export.GetProperty("title").GetString());
        Assert.AreEqual(JsonValueKind.Null, export.GetProperty("startDate").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, export.GetProperty("endDate").ValueKind);
        Assert.IsNotNull(export.GetProperty("archivedAt").GetString());
        Assert.AreEqual(archived.GetProperty("archivedAt").GetString(), export.GetProperty("archivedAt").GetString());
        foreach (var field in new[] { "memories", "lessons", "itinerary", "reservations", "sources" })
            Assert.AreEqual(snapshot.GetProperty(field).GetRawText(), export.GetProperty(field).GetRawText());

        var itinerary = export.GetProperty("itinerary").EnumerateArray().ToArray();
        var reservations = export.GetProperty("reservations").EnumerateArray().ToArray();
        var sources = export.GetProperty("sources").EnumerateArray().ToArray();
        Assert.HasCount(3, itinerary);
        Assert.HasCount(2, reservations);
        Assert.HasCount(7, sources);
        Assert.AreEqual("[redacted]", itinerary.Single(item => item.GetProperty("key").GetString() == "arrival").GetProperty("title").GetString());
        Assert.AreEqual("[redacted]", reservations.Single(item => item.GetProperty("key").GetString() == "hotel").GetProperty("title").GetString());
        Assert.AreEqual("[redacted]", export.GetProperty("memories")[1].GetProperty("title").GetString());
        Assert.AreEqual("[redacted]", export.GetProperty("memories")[1].GetProperty("body").GetString());
        Assert.AreEqual("Synthetic safe memory", export.GetProperty("memories")[0].GetProperty("body").GetString());
        Assert.AreEqual("Synthetic safe lesson", export.GetProperty("lessons")[0].GetProperty("body").GetString());
        Assert.AreEqual("SG-TEST:hotel", sources.Single(item => item.GetProperty("key").GetString() == "hotel").GetProperty("reference").GetString());
        Assert.AreEqual("confirmed", sources.Single(item => item.GetProperty("key").GetString() == "hotel").GetProperty("freshness").GetString());
        Assert.AreEqual(JsonValueKind.Null, sources.Single(item => item.GetProperty("key").GetString() == "flight").GetProperty("reference").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, reservations.Single(item => item.GetProperty("key").GetString() == "flight").GetProperty("sourceReference").ValueKind);
        CollectionAssert.AreEqual(new[] { "id", "key", "title", "kind", "status", "sourceReference", "localDate", "startsAtUtc", "endsAtUtc", "timeZone", "dateOnly", "position" },
            itinerary[0].EnumerateObject().Select(item => item.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "id", "key", "title", "category", "status", "sourceReference", "startsAtUtc", "endsAtUtc", "timeZone" },
            reservations[0].EnumerateObject().Select(item => item.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "id", "key", "reference", "type", "status", "freshness", "confirmed", "stale", "lastVerifiedAt", "checkedAt", "maxAgeSeconds" },
            sources[0].EnumerateObject().Select(item => item.Name).ToArray());
        var raw = export.GetRawText();
        foreach (var value in new[] { other, "Synthetic other", ItinerarySecret, ReservationSecret, BookingSecret, LinkSecret, SourceSecret, EntrySecret, Preferences, owner.UserId, owner.Token, owner.Csrf, "SG-TEST-R1", "SG-TEST-R2", "sg-test-itinerary" })
            Assert.IsFalse(raw.Contains(value, StringComparison.Ordinal), value);
        Assert.IsFalse(raw.Contains("https://", StringComparison.Ordinal));
        foreach (var forbidden in new[] { "reference", "url", "objectKey", "document", "token", "session", "invite", "recovery", "credential", "preferences", "budget" })
            Assert.IsFalse(export.EnumerateObject().Any(item => item.Name.Equals(forbidden, StringComparison.OrdinalIgnoreCase)), forbidden);

        var restored = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive/restore", owner, new { revision = 3 }));
        Assert.AreEqual("unscheduled", restored.GetProperty("state").GetString());
        Assert.AreEqual(4L, restored.GetProperty("revision").GetInt64());
        Assert.AreEqual(12.50m, restored.GetProperty("budget").GetDecimal());
        Assert.AreEqual(Preferences, restored.GetProperty("preferences").GetProperty("notes").GetString());
        var after = await host.Records(owner.Trip, owner);
        foreach (var field in new[] { "memories", "lessons", "itinerary", "reservations", "sources", "documents" })
            Assert.AreEqual(before.GetProperty(field).GetRawText(), after.GetProperty(field).GetRawText(), field);
        var otherAfter = await host.Records(other, owner);
        foreach (var field in new[] { "memories", "lessons", "itinerary", "reservations", "sources", "documents" })
            Assert.AreEqual(otherBefore.GetProperty(field).GetRawText(), otherAfter.GetProperty(field).GetRawText(), field);
        CollectionAssert.AreEqual(bytes, await host.Gateway.GetDocument($"{owner.Trip}.{documentKey}", default));
        var archivedOther = await host.Send("POST", $"/api/v1/trips/{other}/archive", owner);
        Assert.AreEqual(HttpStatusCode.OK, archivedOther.StatusCode, await archivedOther.Content.ReadAsStringAsync());
        var otherExport = await host.Body(await host.Send("GET", $"/api/v1/trips/{other}/archive/export", owner));
        Assert.AreEqual(other, otherExport.GetProperty("tripId").GetString());
        Assert.IsFalse(otherExport.GetRawText().Contains(owner.Trip, StringComparison.Ordinal));
        Assert.IsFalse(otherExport.GetRawText().Contains("Synthetic safe memory", StringComparison.Ordinal));
        Assert.AreEqual("Synthetic other trip only", otherExport.GetProperty("memories")[0].GetProperty("body").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Failures_links_logs_and_telemetry_never_echo_private_request_or_record_data(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var viewer = await host.User(owner, owner.Trip, "viewer");
        var unknown = Guid.NewGuid().ToString("D");
        var activities = new ConcurrentQueue<(string Name, string[] Tags)>();
        var measurements = new ConcurrentQueue<(string Name, string[] Tags)>();
        using var activity = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = item => activities.Enqueue((item.OperationName, item.TagObjects.Select(tag => $"{tag.Key}={tag.Value}").ToArray()))
        };
        ActivitySource.AddActivityListener(activity);
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == Observability.Source) listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measurements.Enqueue((instrument.Name, tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}").ToArray())));
        meter.Start();

        var suffix = $"?token={QuerySecret}&bookingReference={BookingSecret}&next=https%3A%2F%2Fexample.test%2F{LinkSecret}";
        await Error(host, HttpStatusCode.Forbidden, "forbidden", "POST", $"/api/v1/trips/{owner.Trip}/archive{suffix}", viewer);
        await Error(host, HttpStatusCode.Forbidden, "forbidden", "GET", $"/api/v1/trips/{owner.Trip}/archive/export{suffix}", viewer);
        await Error(host, HttpStatusCode.NotFound, "not_found", "GET", $"/api/v1/trips/{unknown}/archive/export{suffix}", owner);
        await Error(host, HttpStatusCode.Conflict, "conflict", "GET", $"/api/v1/trips/{owner.Trip}/archive/export{suffix}", owner);
        var archived = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive", owner);
        Assert.AreEqual(HttpStatusCode.OK, archived.StatusCode, await archived.Content.ReadAsStringAsync());
        await Error(host, HttpStatusCode.Forbidden, "forbidden", "POST", $"/api/v1/trips/{owner.Trip}/archive/restore{suffix}", viewer);
        await Error(host, HttpStatusCode.Conflict, "conflict", "POST", $"/api/v1/trips/{owner.Trip}/archive/restore{suffix}", owner, new { revision = 1 });
        await Error(host, HttpStatusCode.BadRequest, "invalid_request", "POST", $"/api/v1/trips/{owner.Trip}/archive/restore{suffix}", owner, new { revision = 0 });
        var export = await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/export{suffix}", owner);
        Assert.AreEqual(HttpStatusCode.OK, export.StatusCode, await export.Content.ReadAsStringAsync());
        var restored = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive/restore", owner);
        Assert.AreEqual(HttpStatusCode.OK, restored.StatusCode, await restored.Content.ReadAsStringAsync());
        host.Unavailable();
        await Error(host, HttpStatusCode.ServiceUnavailable, "unavailable", "GET", $"/api/v1/trips/{owner.Trip}/archive/export{suffix}", owner);

        var observed = string.Join("\n", host.Logs.Concat(activities.SelectMany(item => item.Tags))
            .Concat(measurements.SelectMany(item => item.Tags)));
        foreach (var value in new[] { QuerySecret, BookingSecret, LinkSecret, owner.Token, owner.Csrf, viewer.Token, viewer.Csrf, owner.Trip, unknown })
            Assert.IsFalse(observed.Contains(value, StringComparison.Ordinal), value);
        Assert.IsTrue(host.Logs.Any(log => log.Contains("archive.export", StringComparison.Ordinal) && log.Contains("forbidden", StringComparison.Ordinal)));
        Assert.IsTrue(host.Logs.Any(log => log.Contains("archive.restore", StringComparison.Ordinal) && log.Contains("conflict", StringComparison.Ordinal)));
        Assert.IsTrue(measurements.Any(item => item.Name == "travel.archive.count" && item.Tags.Contains("operation=export") && item.Tags.Contains("outcome=ok")));
        Assert.IsTrue(measurements.Any(item => item.Name == "travel.archive.count" && item.Tags.Contains("operation=restore") && item.Tags.Contains("outcome=conflict")));
        Assert.IsTrue(measurements.Any(item => item.Name == "travel.archive.count" && item.Tags.Contains("operation=restore") && item.Tags.Contains("outcome=invalid")));
        Assert.IsTrue(measurements.Any(item => item.Name == "travel.request.count" && item.Tags.Contains("operation=archive.export") && item.Tags.Contains("outcome=not_found")));
        Assert.IsTrue(activities.Any(item => item.Name == "reliability.operation" && item.Tags.Contains("operation=restore") && item.Tags.Contains("outcome=conflict")));
        Assert.IsTrue(measurements.Where(item => item.Name is "travel.archive.count" or "travel.request.count" or "travel.auth.denied")
            .All(item => item.Tags.All(tag => tag.StartsWith("operation=", StringComparison.Ordinal) || tag.StartsWith("outcome=", StringComparison.Ordinal))));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Lifecycle_requests_reject_untrusted_fields_and_malformed_json_without_changing_either_trip(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other");
        var viewer = await host.User(owner, owner.Trip, "viewer");
        var otherOwner = await host.User(owner, other, "owner");
        var path = $"/api/v1/trips/{owner.Trip}";
        var malformed = "{\"revision\":1,\"private\":\"" + QuerySecret + "\"";
        var untrusted = new Dictionary<string, object>
        {
            ["revision"] = 1, ["tripId"] = other, ["memories"] = new[] { new { title = QuerySecret } }
        };

        foreach (var suffix in new[] { "/archive", "/restore", "/archive/restore" })
        {
            await Error(host, HttpStatusCode.Forbidden, "forbidden", "POST", path + suffix, viewer, malformed);
            await Error(host, HttpStatusCode.NotFound, "not_found", "POST", path + suffix, otherOwner, malformed);
            await Error(host, HttpStatusCode.BadRequest, "invalid_request", "POST", path + suffix, owner, malformed);
            await Error(host, HttpStatusCode.BadRequest, "invalid_request", "POST", path + suffix, owner, "null");
            await Error(host, HttpStatusCode.BadRequest, "invalid_request", "POST", path + suffix, owner, new StringContent(malformed));
            await Error(host, HttpStatusCode.BadRequest, "invalid_request", "POST", path + suffix, owner, new ByteArrayContent(Encoding.UTF8.GetBytes(malformed)));
            await Error(host, HttpStatusCode.Forbidden, "forbidden", "POST", path + suffix, viewer, untrusted);
            await Error(host, HttpStatusCode.NotFound, "not_found", "POST", path + suffix, otherOwner, untrusted);
            await Error(host, HttpStatusCode.BadRequest, "invalid_request", "POST", path + suffix, owner, untrusted);
        }
        var initial = await host.Body(await host.Send("GET", path, owner));
        Assert.AreEqual("unscheduled", initial.GetProperty("state").GetString());
        Assert.AreEqual(1L, initial.GetProperty("revision").GetInt64());
        var unchanged = await host.Body(await host.Send("GET", $"/api/v1/trips/{other}", otherOwner));
        Assert.AreEqual("unscheduled", unchanged.GetProperty("state").GetString());
        Assert.AreEqual(1L, unchanged.GetProperty("revision").GetInt64());

        var archived = await host.Body(await host.Send("POST", path + "/archive", owner, new { revision = 1 }));
        Assert.AreEqual("archived", archived.GetProperty("state").GetString());
        foreach (var suffix in new[] { "/restore", "/archive/restore" })
        {
            untrusted["revision"] = 2;
            await Error(host, HttpStatusCode.BadRequest, "invalid_request", "POST", path + suffix, owner, untrusted);
            await Error(host, HttpStatusCode.BadRequest, "invalid_request", "POST", path + suffix, owner, malformed);
            await Error(host, HttpStatusCode.Forbidden, "forbidden", "POST", path + suffix, viewer, malformed);
            await Error(host, HttpStatusCode.NotFound, "not_found", "POST", path + suffix, otherOwner, malformed);
            var stillArchived = await host.Body(await host.Send("GET", path, owner));
            Assert.AreEqual("archived", stillArchived.GetProperty("state").GetString());
            Assert.AreEqual(2L, stillArchived.GetProperty("revision").GetInt64());
        }
        var restored = await host.Body(await host.Send("POST", path + "/archive/restore", owner, new { revision = 2 }));
        Assert.AreEqual("unscheduled", restored.GetProperty("state").GetString());
        Assert.AreEqual(3L, restored.GetProperty("revision").GetInt64());
        var rearchived = await host.Body(await host.Send("POST", path + "/archive", owner, new { }));
        Assert.AreEqual("archived", rearchived.GetProperty("state").GetString());
        restored = await host.Body(await host.Send("POST", path + "/restore", owner, new { }));
        Assert.AreEqual("unscheduled", restored.GetProperty("state").GetString());
        Assert.AreEqual(5L, restored.GetProperty("revision").GetInt64());
        var otherAfter = await host.Body(await host.Send("GET", $"/api/v1/trips/{other}", otherOwner));
        Assert.AreEqual("unscheduled", otherAfter.GetProperty("state").GetString());
        Assert.AreEqual(1L, otherAfter.GetProperty("revision").GetInt64());
        Assert.IsFalse(host.Logs.Any(log => log.Contains(QuerySecret, StringComparison.Ordinal) || log.Contains(other, StringComparison.Ordinal)));
    }

    private static async Task Error(Host host, HttpStatusCode status, string code, string method, string path, Session? session = null, object? body = null)
    {
        var response = await host.Send(method, path, session, body);
        Assert.AreEqual(status, response.StatusCode, await response.Content.ReadAsStringAsync());
        var payload = await host.Body(response);
        CollectionAssert.AreEqual(new[] { "error" }, payload.EnumerateObject().Select(item => item.Name).ToArray());
        var error = payload.GetProperty("error");
        CollectionAssert.AreEqual(new[] { "code", "message" }, error.EnumerateObject().Select(item => item.Name).ToArray());
        Assert.AreEqual(code, error.GetProperty("code").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        var raw = payload.GetRawText();
        foreach (var value in new[] { QuerySecret, BookingSecret, LinkSecret, "example.test", "https://", "tripId", "revision" })
            Assert.IsFalse(raw.Contains(value, StringComparison.OrdinalIgnoreCase), value);
        Assert.IsNull(response.Headers.Location);
        Assert.IsNull(response.Content.Headers.ContentLocation);
        Assert.IsFalse(response.Headers.Contains("Set-Cookie"));
        Assert.AreEqual("no-store", response.Headers.CacheControl?.ToString());
        Assert.AreEqual("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        private readonly TestGateway? sqlite;
        private readonly CosmosGatewayTests.FakeCosmosStore? cosmos;
        public IWorkerGateway Gateway { get; }
        public ConcurrentQueue<string> Logs { get; }
        private Host(WebApplication app, TestGateway? sqlite, CosmosGatewayTests.FakeCosmosStore? cosmos, ConcurrentQueue<string> logs)
        {
            this.app = app; client = app.GetTestClient(); this.sqlite = sqlite; this.cosmos = cosmos;
            Gateway = sqlite is not null ? sqlite : new CosmosGateway(cosmos!); Logs = logs;
        }

        public static async Task<Host> Start(bool cosmos)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
                ["Travel:AllowedOrigins:0"] = "https://travel.test", ["Travel:ReminderSchedulingSeconds"] = "0"
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            var sqlite = cosmos ? null : new TestGateway();
            var store = cosmos ? new CosmosGatewayTests.FakeCosmosStore() : null;
            var logs = new ConcurrentQueue<string>();
            builder.Services.AddSingleton<ILoggerProvider>(new HostBuilder(logs));
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(sqlite is not null ? sqlite : new CosmosGateway(store!));
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(new TestClock());
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, sqlite, store, logs);
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }

        public async Task<string> Create(Session owner, string slug)
        {
            var response = await Send("POST", "/api/v1/trips", owner, new { title = slug, slug });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await Body(response)).GetProperty("id").GetString()!;
        }

        public async Task<Session> User(Session owner, string trip, string role)
        {
            var invite = await Body(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = trip, role }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", null, new { token = invite.GetProperty("token").GetString(), displayName = "Synthetic " + role });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }

        public async Task Import(string trip, Session owner)
        {
            var response = await Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        public async Task Entry(string trip, string kind, Session owner, string title, string body)
        {
            var response = await Send("POST", $"/api/v1/trips/{trip}/{kind}", owner, new { title, body });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, bool bootstrap = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is HttpContent content) request.Content = content;
            else if (body is string json) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            else if (body is not null) request.Content = JsonContent.Create(body);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            request.Headers.Add("Origin", "https://travel.test");
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-bootstrap-secret-for-test-only-0001");
            return await client.SendAsync(request);
        }

        public async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

        public async Task<JsonElement> Records(string trip, Session owner)
        {
            var result = new Dictionary<string, JsonElement>();
            foreach (var (key, field) in new[] { ("memories", "memories"), ("lessons", "lessons"), ("itinerary", "itinerary"), ("reservations", "reservations"), ("sources", "sources"), ("documents", "documents") })
            {
                var response = await Send("GET", $"/api/v1/trips/{trip}/{key}", owner);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
                result[key] = (await Body(response)).GetProperty(field);
            }
            return JsonSerializer.SerializeToElement(result);
        }

        public async Task SeedLegacySecrets(string trip)
        {
            if (sqlite is not null)
            {
                await sqlite.Query("UPDATE itinerary_entries SET title=? WHERE trip_id=? AND key='arrival'", ["private token: " + ItinerarySecret, trip], default);
                await sqlite.Query("UPDATE reservations SET title=?,reference=? WHERE trip_id=? AND key='hotel'", ["booking reference: " + ReservationSecret, BookingSecret, trip], default);
                await sqlite.Query("UPDATE sources SET url=? WHERE trip_id=? AND key='hotel'", ["https://user:" + LinkSecret + "@example.test", trip], default);
                await sqlite.Query("UPDATE sources SET reference=? WHERE trip_id=? AND key='flight'", ["access token: " + SourceSecret, trip], default);
                await sqlite.Query("UPDATE reservations SET source_reference=? WHERE trip_id=? AND key='flight'", ["access token: " + SourceSecret, trip], default);
                await sqlite.Query("INSERT INTO m07_archive_entries(id,trip_id,kind,title,body,created_at,updated_at) VALUES(?,?,?,?,?,?,?)",
                    [Guid.NewGuid().ToString(), trip, "memory", "password: " + EntrySecret, "access token: " + EntrySecret, "2026-12-21T12:00:01Z", "2026-12-21T12:00:01Z"], default);
                return;
            }
            var import = cosmos!.Snapshot().Single(item => item.Type == "import" && item.TripId == trip);
            var data = JsonNode.Parse(import.Data.GetRawText())!.AsObject();
            data["itinerary"]!.AsArray().Single(item => item!["key"]!.GetValue<string>() == "arrival")!["title"] = "private token: " + ItinerarySecret;
            var hotel = data["reservations"]!.AsArray().Single(item => item!["key"]!.GetValue<string>() == "hotel")!;
            hotel["title"] = "booking reference: " + ReservationSecret;
            hotel["reference"] = BookingSecret;
            data["sources"]!.AsArray().Single(item => item!["key"]!.GetValue<string>() == "hotel")!["url"] = "https://user:" + LinkSecret + "@example.test";
            data["sources"]!.AsArray().Single(item => item!["key"]!.GetValue<string>() == "flight")!["reference"] = "access token: " + SourceSecret;
            data["reservations"]!.AsArray().Single(item => item!["key"]!.GetValue<string>() == "flight")!["source_reference"] = "access token: " + SourceSecret;
            Assert.IsTrue(await cosmos.Commit([new(import with { Data = JsonSerializer.SerializeToElement(data) })], default));
            var entry = JsonSerializer.SerializeToElement(new { id = Guid.NewGuid().ToString(), trip_id = trip, kind = "memory", title = "password: " + EntrySecret,
                body = "access token: " + EntrySecret, created_at = "2026-12-21T12:00:01Z", updated_at = "2026-12-21T12:00:01Z" });
            var item = new CosmosItem("archive-" + entry.GetProperty("id").GetString(), "archive", trip, entry);
            Assert.IsTrue(await cosmos.Commit([new(item)], default));
        }

        public void Unavailable()
        {
            if (sqlite is not null) sqlite.Available = false;
            else cosmos!.Available = false;
        }

        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("userId").GetString()!, body.GetProperty("csrfToken").GetString()!,
                cookie.Split(';')[0].Split('=', 2)[1], body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); sqlite?.Dispose();
        }
    }

    private sealed class HostBuilder(ConcurrentQueue<string> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(logs, categoryName);
        public void Dispose() { }
    }

    private sealed class CaptureLogger(ConcurrentQueue<string> logs, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (category == "Travel.Api.Observability") logs.Enqueue(formatter(state, exception));
        }
    }

    private sealed record Session(string UserId, string Csrf, string Token, string Trip);
}
