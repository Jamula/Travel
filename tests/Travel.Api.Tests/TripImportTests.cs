using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripImportTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-import-bootstrap-test-only";
    private static readonly string UpdateSourceSql = (string)typeof(TripImport).Assembly.GetType("Travel.Api.Data.ImportSql")!
        .GetField("UpdateSource", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;
    private static readonly (string Table, string Key, int Count)[] ImportTables =
    [
        ("trip_imports", "id", 1), ("sources", "id", 7), ("reservations", "id", 2), ("itinerary_entries", "id", 3),
        ("travel_documents", "id", 1), ("documents", "key", 1), ("conflicts", "id", 1),
        ("transportation_legs", "id", 1), ("travel_readiness", "trip_id", 1)
    ];
    private static readonly string ImportSql = (string)typeof(TripImport).Assembly.GetType("Travel.Api.Data.ImportSql")!
        .GetField("Import", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;

    [TestMethod]
    public async Task Import_capability_gates_missing_staged_routes_without_writing()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        var capability = await factory.Send("GET", $"/api/v1/trips/{trip}/imports/capability", owner);
        Assert.AreEqual(HttpStatusCode.OK, capability.StatusCode, await capability.Content.ReadAsStringAsync());
        Assert.IsFalse((await Body(capability)).GetProperty("available").GetBoolean());
        var preview = await factory.Send("POST", $"/api/v1/trips/{trip}/imports/preview", owner, new { fixture = "SG-TEST" });
        var confirm = await factory.Send("POST", $"/api/v1/trips/{trip}/imports/{Guid.NewGuid()}/confirm", owner, new { revision = 1, selections = Array.Empty<object>() });
        var commit = await factory.Send("POST", $"/api/v1/trips/{trip}/imports/{Guid.NewGuid()}/commit", owner, new { revision = 2 });
        foreach (var response in new[] { preview, confirm, commit })
        {
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.AreEqual("not_found", (await Body(response)).GetProperty("error").Get("code"));
        }
        Assert.AreEqual(0, await factory.Count("trip_imports"));
        Assert.AreEqual(0, await factory.Count("sources"));
        Assert.AreEqual(0, await factory.Count("reservations"));
        Assert.AreEqual(0, await factory.Count("itinerary_entries"));
        Assert.AreEqual(0, await factory.Count("travel_documents"));
        Assert.AreEqual(0, await factory.Count("documents"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await factory.Send("GET", $"/api/v1/trips/{trip}/imports/capability")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("GET", $"/api/v1/trips/{Guid.NewGuid()}/imports/capability", owner)).StatusCode);
        foreach (var role in new[] { "editor", "viewer" })
        {
            var member = await factory.Member(owner, role);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("GET", $"/api/v1/trips/{trip}/imports/capability", member)).StatusCode);
        }
    }

    [TestMethod]
    public async Task Import_capability_advertises_only_all_three_registered_staged_routes()
    {
        for (var count = 0; count <= 3; count++)
        {
            await using var factory = await Factory.Start(stagedRoutes: count);
            var testOwner = await factory.Bootstrap();
            var capability = await factory.Send("GET", $"/api/v1/trips/{testOwner.Trip}/imports/capability", testOwner);
            Assert.AreEqual(HttpStatusCode.OK, capability.StatusCode, await capability.Content.ReadAsStringAsync());
            Assert.AreEqual(count == 3, (await Body(capability)).GetProperty("available").GetBoolean(), $"registered routes: {count}");
        }
        await using var differentlyNamed = await Factory.Start(stagedRoutes: 3, stagedOperationNames: false);
        var owner = await differentlyNamed.Bootstrap();
        var available = await differentlyNamed.Send("GET", $"/api/v1/trips/{owner.Trip}/imports/capability", owner);
        Assert.IsTrue((await Body(available)).GetProperty("available").GetBoolean());
    }

    [TestMethod]
    public async Task Synthetic_fixture_reconciles_exact_counts_relationships_and_stable_retries()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        await factory.Migrate();
        var first = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var result = await Body(first);
        Assert.AreEqual("SG-TEST", result.Get("fixture"));
        Assert.IsTrue(result.GetProperty("imported").GetBoolean());
        Assert.AreEqual(1, result.GetProperty("trips").GetInt32());
        Assert.AreEqual(2, result.GetProperty("reservations").GetInt32());
        Assert.AreEqual(3, result.GetProperty("itineraryEntries").GetInt32());
        Assert.AreEqual(1, result.GetProperty("documents").GetInt32());
        Assert.AreEqual(1, result.GetProperty("conflicts").GetInt32());
        Assert.AreEqual(0, result.GetProperty("duplicates").GetInt32());
        var itinerary = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/itinerary", owner));
        var reservations = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/reservations", owner));
        var sources = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/sources", owner));
        var docs = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/documents", owner));
        Assert.AreEqual(3, itinerary.GetProperty("itinerary").GetArrayLength());
        Assert.AreEqual(2, reservations.GetProperty("reservations").GetArrayLength());
        Assert.AreEqual(7, sources.GetProperty("sources").GetArrayLength());
        Assert.AreEqual(1, docs.GetProperty("documents").GetArrayLength());
        var arrival = itinerary.GetProperty("itinerary")[0];
        var hotel = reservations.GetProperty("reservations")[1];
        Assert.AreEqual(hotel.Get("id"), arrival.Get("reservationId"));
        Assert.AreEqual(hotel.Get("sourceId"), arrival.Get("sourceId"));
        Assert.AreEqual(hotel.Get("sourceReference"), arrival.Get("sourceReference"));
        var conflict = reservations.GetProperty("conflicts")[0];
        Assert.AreEqual(reservations.GetProperty("reservations")[0].Get("id"), conflict.Get("targetId"));
        Assert.AreNotEqual(conflict.Get("sourceId"), conflict.Get("otherSourceId"));
        var readiness = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner));
        var transfer = readiness.GetProperty("transferBuffers")[0];
        Assert.AreEqual(reservations.GetProperty("reservations")[0].Get("id"), transfer.Get("reservationId"));
        var ids = await ImportIds(factory, trip);
        Assert.AreEqual(result.Get("importId"), ids["trip_imports"].Single());
        CollectionAssert.Contains(ids["itinerary_entries"], arrival.Get("id"));
        Assert.AreEqual(docs.GetProperty("documents")[0].Get("id"), ids["travel_documents"].Single());
        Assert.AreEqual("sg-test-itinerary", ids["documents"].Single());
        Assert.AreEqual(conflict.Get("id"), ids["conflicts"].Single());
        Assert.AreEqual(transfer.Get("id"), ids["transportation_legs"].Single());
        foreach (var route in new[] { "import", "imports" })
        {
            var response = await factory.Send("POST", $"/api/v1/trips/{trip}/{route}", owner, new { fixtureId = "SG-TEST" });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var repeat = await Body(response);
            Assert.AreEqual(result.Get("importId"), repeat.Get("importId"));
            Assert.IsFalse(repeat.GetProperty("imported").GetBoolean());
            Assert.AreEqual(1, repeat.GetProperty("duplicates").GetInt32());
            foreach (var name in new[] { "trips", "reservations", "itineraryEntries", "documents", "conflicts" })
                Assert.AreEqual(result.GetProperty(name).GetInt32(), repeat.GetProperty(name).GetInt32(), name);
            var repeatedIds = await ImportIds(factory, trip);
            foreach (var table in ImportTables)
                CollectionAssert.AreEqual(ids[table.Table], repeatedIds[table.Table], table.Table);
        }
        var again = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/itinerary", owner));
        Assert.AreEqual(arrival.Get("id"), again.GetProperty("itinerary")[0].Get("id"));
        var docsAgain = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/documents", owner));
        Assert.AreEqual(docs.GetProperty("documents")[0].Get("id"), docsAgain.GetProperty("documents")[0].Get("id"));
        foreach (var table in new[] { "sources", "reservations", "itinerary_entries", "travel_documents", "documents", "conflicts", "trip_imports" })
        {
            var count = await factory.Count(table);
            Assert.AreEqual(table switch { "sources" => 7, "reservations" => 2, "itinerary_entries" => 3, _ => 1 }, count, table);
        }
        var commands = (await factory.Gateway.Query("SELECT payload,runs FROM trip_imports WHERE trip_id=?", [trip], default)).First!.Value;
        Assert.AreEqual("{}", commands.Get("payload"));
        Assert.AreEqual(3L, commands.Number("runs"));
        Assert.AreEqual(1L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM audit_events WHERE trip_id=? AND action='import.synthetic'", [trip], default)).First!.Value.Number("count"));
    }

    [TestMethod]
    public async Task Malformed_and_missing_references_are_redacted_and_rollback_is_atomic()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        var malformed = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST", scenario = "malformed" });
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        var malformedBody = await malformed.Content.ReadAsStringAsync();
        StringAssert.Contains(malformedBody, "malformed_record");
        StringAssert.Contains(malformedBody, "title is required");
        var missing = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST", scenario = "missing-reference" });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        StringAssert.Contains(await missing.Content.ReadAsStringAsync(), "missing_reference");
        var missingTrip = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST", scenario = "missing-trip" });
        Assert.AreEqual(HttpStatusCode.BadRequest, missingTrip.StatusCode);
        StringAssert.Contains(await missingTrip.Content.ReadAsStringAsync(), "trip reference");
        var arbitrary = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "private-data-sentinel" });
        Assert.AreEqual(HttpStatusCode.BadRequest, arbitrary.StatusCode);
        Assert.IsFalse((await arbitrary.Content.ReadAsStringAsync()).Contains("private-data-sentinel", StringComparison.Ordinal));
        var arbitraryRows = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST", records = new[] { new { title = "private-data-sentinel" } } });
        Assert.AreEqual(HttpStatusCode.BadRequest, arbitraryRows.StatusCode);
        Assert.IsFalse((await arbitraryRows.Content.ReadAsStringAsync()).Contains("private-data-sentinel", StringComparison.Ordinal));
        Assert.AreEqual(0, await factory.Count("trip_imports"));
        Assert.AreEqual(0, await factory.Count("sources"));
        var source = Guid.NewGuid().ToString();
        var reservation = Guid.NewGuid().ToString();
        var actor = owner.UserId;
        var payload = JsonSerializer.Serialize(new
        {
            sources = new[] { new { id = source, key = "test", reference = "synthetic", type = "synthetic", status = "confirmed" } },
            reservations = new[] { new { id = reservation, key = "bad", title = "synthetic", category = "hotel", reference = "synthetic",
                status = "confirmed", sourceId = Guid.NewGuid().ToString(), sourceReference = "missing" } },
            itinerary = Array.Empty<object>(), documents = Array.Empty<object>(), conflicts = Array.Empty<object>(),
            transportation = Array.Empty<object>(), readiness = new { }
        });
        await Assert.ThrowsExactlyAsync<SqliteException>(async () => await factory.Gateway.Query(
            "INSERT INTO trip_imports(id,trip_id,fixture,actor_id,created_at,runs,payload) VALUES(?,?,?,?,?,1,?)",
            [Guid.NewGuid().ToString(), trip, "SG-TEST", actor, "2026-12-21T00:00:00Z", payload], default));
        Assert.AreEqual(0, await factory.Count("trip_imports"));
        Assert.AreEqual(0, await factory.Count("sources"));
        Assert.AreEqual(0, await factory.Count("reservations"));
        var retry = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode, await retry.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Late_synthetic_failure_rolls_back_every_import_write_and_allows_a_clean_retry()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        await factory.Gateway.Query("""
            CREATE TRIGGER test_late_import_failure BEFORE INSERT ON audit_events
            WHEN NEW.action='import.synthetic'
              AND (SELECT COUNT(*) FROM sources WHERE trip_id=NEW.trip_id)=7
              AND (SELECT COUNT(*) FROM reservations WHERE trip_id=NEW.trip_id)=2
              AND (SELECT COUNT(*) FROM itinerary_entries WHERE trip_id=NEW.trip_id)=3
              AND (SELECT COUNT(*) FROM travel_documents WHERE trip_id=NEW.trip_id)=1
              AND (SELECT COUNT(*) FROM documents WHERE trip_id=NEW.trip_id)=1
              AND (SELECT COUNT(*) FROM conflicts WHERE trip_id=NEW.trip_id)=1
              AND (SELECT COUNT(*) FROM transportation_legs WHERE trip_id=NEW.trip_id)=1
              AND (SELECT COUNT(*) FROM travel_readiness WHERE trip_id=NEW.trip_id)=1
              AND (SELECT COUNT(*) FROM audit_events WHERE trip_id=NEW.trip_id AND action='document.write')=1
            BEGIN SELECT RAISE(ABORT,'synthetic late failure'); END
            """, [], default);

        var failed = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.InternalServerError, failed.StatusCode);
        var error = await Body(failed);
        Assert.AreEqual("internal_error", error.GetProperty("error").Get("code"));
        Assert.IsFalse(error.GetRawText().Contains("synthetic late failure", StringComparison.Ordinal));
        foreach (var table in ImportTables)
        {
            var row = (await factory.Gateway.Query($"SELECT COUNT(*) AS count FROM {table.Table} WHERE trip_id=?", [trip], default)).First!.Value;
            Assert.AreEqual(0L, row.Number("count"), table.Table);
        }
        Assert.AreEqual(0L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM audit_events WHERE trip_id=? AND action IN ('document.write','import.synthetic')", [trip], default)).First!.Value.Number("count"));
        Assert.AreEqual(1L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM audit_events WHERE trip_id=? AND action='owner.bootstrap'", [trip], default)).First!.Value.Number("count"));
        Assert.AreEqual(0, (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/itinerary", owner))).GetProperty("itinerary").GetArrayLength());
        await AssertEmptyReadiness(factory, owner);

        await factory.Gateway.Query("DROP TRIGGER test_late_import_failure", [], default);
        var retry = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode, await retry.Content.ReadAsStringAsync());
        var result = await Body(retry);
        Assert.AreEqual(0, result.GetProperty("duplicates").GetInt32());
        var ids = await ImportIds(factory, trip);
        Assert.AreEqual(result.Get("importId"), ids["trip_imports"].Single());
        Assert.AreEqual(1L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM audit_events WHERE trip_id=? AND action='import.synthetic'", [trip], default)).First!.Value.Number("count"));
        Assert.AreEqual(1L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM audit_events WHERE trip_id=? AND action='document.write'", [trip], default)).First!.Value.Number("count"));
    }

    [TestMethod]
    public async Task Cosmos_import_commit_failure_is_atomic_and_retries_with_stable_ids()
    {
        var store = new CosmosGatewayTests.FakeCosmosStore();
        await using var factory = await Factory.Start(store);
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        var baseline = store.Snapshot().Select(item => item.Id).Order(StringComparer.Ordinal).ToArray();
        store.Conflicts = 10;

        var failed = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.AreEqual("unavailable", (await Body(failed)).GetProperty("error").Get("code"));
        CollectionAssert.AreEqual(baseline, store.Snapshot().Select(item => item.Id).Order(StringComparer.Ordinal).ToArray());
        Assert.AreEqual(0, (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/itinerary", owner))).GetProperty("itinerary").GetArrayLength());
        await AssertEmptyReadiness(factory, owner);

        var retry = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode, await retry.Content.ReadAsStringAsync());
        var result = await Body(retry);
        Assert.AreEqual(0, result.GetProperty("duplicates").GetInt32());
        var import = store.Snapshot().Single(item => item.Type == "import" && item.TripId == trip);
        var documents = store.Snapshot().Where(item => item.Type == "document" && item.TripId == trip).Select(item => item.Id).ToArray();
        Assert.AreEqual(1, documents.Length);
        var ids = ImportIds(import);
        foreach (var section in new[] { ("sources", 7), ("reservations", 2), ("itinerary", 3), ("documents", 1), ("conflicts", 1), ("transportation", 1) })
            Assert.AreEqual(section.Item2, ids[section.Item1].Length, section.Item1);
        var readiness = import.Data.GetProperty("readiness");
        CollectionAssert.Contains(ids["sources"], readiness.Get("source_id"));
        var repeat = await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode, await repeat.Content.ReadAsStringAsync());
        var repeated = await Body(repeat);
        Assert.AreEqual(result.Get("importId"), repeated.Get("importId"));
        Assert.AreEqual(1, repeated.GetProperty("duplicates").GetInt32());
        Assert.AreEqual(2L, store.Snapshot().Single(item => item.Type == "import" && item.TripId == trip).Data.Number("runs"));
        var after = store.Snapshot().Single(item => item.Type == "import" && item.TripId == trip);
        var replayedIds = ImportIds(after);
        foreach (var pair in ids)
        {
            Assert.IsTrue(replayedIds.TryGetValue(pair.Key, out var replayed), pair.Key);
            CollectionAssert.AreEqual(pair.Value, replayed, pair.Key);
        }
        Assert.IsTrue(after.Data.TryGetProperty("readiness", out var replayedReadiness));
        Assert.AreEqual(readiness.GetRawText(), replayedReadiness.GetRawText());
        CollectionAssert.AreEqual(documents, store.Snapshot().Where(item => item.Type == "document" && item.TripId == trip).Select(item => item.Id).ToArray());
        Assert.AreEqual(1, store.Snapshot().Count(item => item.Type == "import-id" && item.Data.Get("trip_id") == trip));
        Assert.AreEqual(1, store.Snapshot().Count(item => item.Type == "audit" && item.TripId == trip && item.Data.Get("action") == "import.synthetic"));
        Assert.AreEqual(1, store.Snapshot().Count(item => item.Type == "audit" && item.TripId == trip && item.Data.Get("action") == "document.write"));
    }

    [TestMethod]
    public async Task Statuses_provenance_timezone_readiness_and_transfer_buffers_are_explicit()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        Assert.AreEqual(HttpStatusCode.Created, (await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST", scenario = "conflict" })).StatusCode);
        var itinerary = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/itinerary", owner))).GetProperty("itinerary");
        CollectionAssert.AreEquivalent(new[] { "confirmed", "optional", "unverified" }, itinerary.EnumerateArray().Select(row => row.Get("status")).ToArray());
        var arrival = itinerary[0];
        Assert.AreEqual("2027-04-02T01:30:00Z", arrival.Get("startsAtUtc"));
        Assert.AreEqual("2027-04-02T01:30:00Z", TripImport.UtcText(TripImport.ToUtc("2027-04-02T09:30+08:00")));
        Assert.AreEqual("Asia/Singapore", arrival.Get("timeZone"));
        Assert.IsFalse(arrival.GetProperty("dateOnly").GetBoolean());
        var optional = itinerary[1];
        Assert.IsTrue(optional.GetProperty("dateOnly").GetBoolean());
        Assert.AreEqual("2027-04-03", optional.Get("day"));
        Assert.AreEqual("2027-04-03", optional.Get("localDate"));
        Assert.AreEqual(JsonValueKind.Null, optional.GetProperty("startsAtUtc").ValueKind);
        var research = itinerary[2];
        Assert.AreEqual("2027-04-02", research.Get("day"));
        Assert.AreEqual("America/New_York", research.Get("timeZone"));
        Assert.AreEqual("2027-04-03", TripImport.LocalDate(TripImport.ToUtc("2027-04-03T03:45:00Z"), "Asia/Singapore"));
        Assert.AreEqual("2027-03-14T06:30:00Z", TripImport.UtcText(TripImport.ToUtc("2027-03-14T01:30-05:00")));
        Assert.AreEqual("2027-03-14T07:30:00Z", TripImport.UtcText(TripImport.ToUtc("2027-03-14T03:30-04:00")));
        Assert.ThrowsExactly<FormatException>(() => TripImport.ToUtc("2027-04-02"));
        var reservations = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/reservations", owner));
        CollectionAssert.AreEquivalent(new[] { "confirmed", "conflicted" }, reservations.GetProperty("reservations").EnumerateArray().Select(row => row.Get("status")).ToArray());
        Assert.AreEqual("conflicted", reservations.GetProperty("reservations")[0].Get("status"));
        Assert.AreEqual("unverified", reservations.GetProperty("reservations")[0].Get("sourceStatus"));
        var readiness = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner));
        Assert.AreEqual("vegetarian", readiness.Get("dietaryRequirement"));
        Assert.AreEqual(2, readiness.GetProperty("suitableOptions").GetArrayLength());
        Assert.AreEqual("suggested", readiness.Get("dietaryStatus"));
        Assert.AreEqual("suggested", readiness.Get("dietaryEvidenceStatus"));
        Assert.AreEqual("unverified", readiness.Get("dietaryEligibility"));
        Assert.AreEqual("SG-TEST:dietary", readiness.Get("dietarySourceReference"));
        Assert.AreEqual("2026-12-21T00:00:00Z", readiness.Get("dietaryCheckedAt"));
        Assert.AreEqual("unverified", readiness.Get("entryEligibility"));
        Assert.AreEqual("https://www.ica.gov.sg/enter-transit-depart/entering-singapore", readiness.Get("sourceUrl"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(readiness.Get("checkedAt")));
        Assert.AreEqual("suggested", readiness.Get("sourceStatus"));
        Assert.AreEqual("synthetic-official-link", readiness.Get("sourceType"));
        var transfer = readiness.GetProperty("transferBuffers")[0];
        Assert.AreEqual("unverified", readiness.Get("transferStatus"));
        Assert.AreEqual("unverified", transfer.Get("bufferStatus"));
        Assert.AreEqual("unverified", transfer.Get("verificationStatus"));
        Assert.AreEqual("conflicted", transfer.Get("evidenceStatus"));
        Assert.IsFalse(transfer.GetProperty("bookingConfirmed").GetBoolean());
        Assert.AreEqual("SG-TEST:hotel", transfer.Get("sourceReference"));
        Assert.AreEqual("2026-12-21T00:00:00Z", transfer.Get("checkedAt"));
        Assert.AreEqual(30, transfer.GetProperty("bufferMinutes").GetInt32());
        Assert.AreEqual(90, transfer.GetProperty("requiredBufferMinutes").GetInt32());
    }

    [TestMethod]
    public async Task Dietary_and_transfer_evidence_is_unverified_when_missing_or_conflicting_for_every_role()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        var editor = await factory.Member(owner, "editor");
        var viewer = await factory.Member(owner, "viewer");
        foreach (var member in new[] { owner, editor, viewer })
        {
            var empty = await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", member);
            Assert.AreEqual(HttpStatusCode.OK, empty.StatusCode);
            var readiness = await Body(empty);
            Assert.AreEqual("unverified", readiness.Get("dietaryStatus"));
            Assert.AreEqual("unverified", readiness.Get("dietaryEligibility"));
            Assert.AreEqual("unverified", readiness.Get("transferStatus"));
            Assert.AreEqual(0, readiness.GetProperty("suitableOptions").GetArrayLength());
            Assert.AreEqual(0, readiness.GetProperty("transferBuffers").GetArrayLength());
        }
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await factory.Send("GET", $"/api/v1/trips/{trip}/readiness")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("GET", $"/api/v1/trips/{Guid.NewGuid()}/readiness", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);
        foreach (var member in new[] { owner, editor, viewer })
        {
            var data = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", member));
            Assert.AreEqual("suggested", data.Get("dietaryStatus"));
            Assert.AreEqual("unverified", data.Get("dietaryEligibility"));
            Assert.AreEqual("unverified", data.Get("transferStatus"));
        }
        await factory.Gateway.Query("UPDATE sources SET status='conflicted' WHERE trip_id=? AND key='dietary'", [trip], default);
        var conflict = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", viewer));
        Assert.AreEqual("conflicted", conflict.Get("dietaryEvidenceStatus"));
        Assert.IsFalse(conflict.GetProperty("dietaryStale").GetBoolean());
        Assert.AreEqual("unverified", conflict.Get("dietaryStatus"));
        Assert.AreEqual(0, conflict.GetProperty("suitableOptions").GetArrayLength());
        Assert.AreEqual("unverified", conflict.Get("dietaryEligibility"));
        await factory.Send("PATCH", $"/api/v1/trips/{trip}/freshness/dietary", owner, new { stale = true });
        conflict = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", viewer));
        Assert.AreEqual("conflicted", conflict.Get("dietaryEvidenceStatus"));
        Assert.IsTrue(conflict.GetProperty("dietaryStale").GetBoolean());
        await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/dietary", owner, new { checkedAt = "2026-12-21T00:00:00Z" });
        await factory.Gateway.Query("UPDATE sources SET status='suggested',checked_at=NULL WHERE trip_id=? AND key='dietary'", [trip], default);
        var missing = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", editor));
        Assert.AreEqual("unverified", missing.Get("dietaryStatus"));
        Assert.AreEqual(0, missing.GetProperty("suitableOptions").GetArrayLength());
        await factory.Gateway.Query("UPDATE sources SET checked_at='2026-12-21T00:00:00Z',url='javascript:invalid' WHERE trip_id=? AND key='dietary'", [trip], default);
        var unsafeUrl = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", viewer));
        Assert.IsNull(unsafeUrl.Get("dietarySourceUrl"));
        Assert.AreEqual(2, unsafeUrl.GetProperty("suitableOptions").GetArrayLength());
        await factory.Gateway.Query("UPDATE travel_readiness SET suitable_options='[]' WHERE trip_id=?", [trip], default);
        var absent = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", viewer));
        Assert.AreEqual("unverified", absent.Get("dietaryStatus"));
        Assert.AreEqual(0, absent.GetProperty("suitableOptions").GetArrayLength());
        await factory.Gateway.Query("DELETE FROM transportation_legs WHERE trip_id=?", [trip], default);
        var noTransfers = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", viewer));
        Assert.AreEqual("unverified", noTransfers.Get("transferStatus"));
        Assert.AreEqual(0, noTransfers.GetProperty("transferBuffers").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("PATCH", $"/api/v1/trips/{trip}/freshness/dietary", viewer,
            new { stale = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("DELETE", $"/api/v1/trips/{trip}/members/{viewer.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", viewer)).StatusCode);
    }

    [TestMethod]
    public async Task Dietary_options_require_nonblank_provenance_and_a_verified_timestamp()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        var viewer = await factory.Member(owner, "viewer");
        var path = $"/api/v1/trips/{trip}/readiness";
        Assert.AreEqual(HttpStatusCode.Created, (await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);
        await factory.Gateway.Query("UPDATE sources SET reference='   ' WHERE trip_id=? AND key='dietary'", [trip], default);
        var missing = await Body(await factory.Send("GET", path, viewer));
        Assert.AreEqual("suggested", missing.Get("dietaryEvidenceStatus"));
        Assert.AreEqual("unverified", missing.Get("dietaryStatus"));
        Assert.AreEqual("unverified", missing.Get("dietaryEligibility"));
        Assert.AreEqual(0, missing.GetProperty("suitableOptions").GetArrayLength());
        Assert.IsNull(missing.Get("dietarySourceReference"));

        await factory.Gateway.Query("UPDATE sources SET reference='SG-TEST:dietary',type='template',checked_at=NULL WHERE trip_id=? AND key='dietary'", [trip], default);
        var uncheckedSource = await Body(await factory.Send("GET", path, viewer));
        Assert.AreEqual("unverified", uncheckedSource.Get("dietaryEvidenceStatus"));
        Assert.AreEqual("unverified", uncheckedSource.Get("dietaryStatus"));
        Assert.AreEqual("unverified", uncheckedSource.Get("dietaryEligibility"));
        Assert.AreEqual(0, uncheckedSource.GetProperty("suitableOptions").GetArrayLength());

        await factory.Gateway.Query("UPDATE sources SET checked_at='2026-12-21T12:00:01Z' WHERE trip_id=? AND key='dietary'", [trip], default);
        var future = await Body(await factory.Send("GET", path, viewer));
        Assert.AreEqual("unverified", future.Get("dietaryEvidenceStatus"));
        Assert.AreEqual("unverified", future.Get("dietaryStatus"));
        Assert.AreEqual(0, future.GetProperty("suitableOptions").GetArrayLength());

        await factory.Gateway.Query("UPDATE sources SET type='synthetic',checked_at='2026-12-21T00:00:00Z' WHERE trip_id=? AND key='dietary'", [trip], default);
        var restored = await Body(await factory.Send("GET", path, viewer));
        Assert.AreEqual("suggested", restored.Get("dietaryStatus"));
        Assert.AreEqual("unverified", restored.Get("dietaryEligibility"));
        Assert.AreEqual("SG-TEST:dietary", restored.Get("dietarySourceReference"));
        Assert.AreEqual(2, restored.GetProperty("suitableOptions").GetArrayLength());
    }

    [TestMethod]
    public async Task Readiness_server_time_preserves_subsecond_precision_for_expiry()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        factory.Clock.Advance(TimeSpan.FromMilliseconds(125));
        var readiness = await Body(await factory.Send("GET", $"/api/v1/trips/{owner.Trip}/readiness", owner));
        Assert.AreEqual("2026-12-21T12:00:00.1250000Z", readiness.Get("serverTime"));
    }

    [TestMethod]
    public async Task Transfer_buffers_require_nonblank_matching_provenance_before_confirmation()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        var viewer = await factory.Member(owner, "viewer");
        var path = $"/api/v1/trips/{trip}/readiness";
        Assert.AreEqual(HttpStatusCode.Created, (await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);
        await factory.Gateway.Query("UPDATE transportation_legs SET reservation_id=NULL,status='confirmed',source_reference='   ' WHERE trip_id=?", [trip], default);
        await factory.Gateway.Query("UPDATE sources SET reference='   ' WHERE trip_id=? AND key='hotel'", [trip], default);
        var missing = await Body(await factory.Send("GET", path, viewer));
        var transfer = missing.GetProperty("transferBuffers")[0];
        Assert.AreEqual("confirmed", transfer.Get("evidenceStatus"));
        Assert.AreEqual("unverified", transfer.Get("verificationStatus"));
        Assert.AreEqual("unverified", transfer.Get("bufferStatus"));
        Assert.AreEqual("unverified", missing.Get("transferStatus"));
        Assert.IsNull(transfer.Get("sourceReference"));
        Assert.IsFalse(transfer.GetProperty("bookingConfirmed").GetBoolean());
        Assert.AreEqual(30, transfer.GetProperty("bufferMinutes").GetInt32());
        Assert.AreEqual(90, transfer.GetProperty("requiredBufferMinutes").GetInt32());

        await factory.Gateway.Query("UPDATE sources SET reference='SG-TEST:hotel' WHERE trip_id=? AND key='hotel'", [trip], default);
        transfer = (await Body(await factory.Send("GET", path, viewer))).GetProperty("transferBuffers")[0];
        Assert.AreEqual("unverified", transfer.Get("verificationStatus"));
        Assert.IsFalse(transfer.GetProperty("bookingConfirmed").GetBoolean());
        await factory.Gateway.Query("UPDATE transportation_legs SET source_reference='SG-TEST:hotel' WHERE trip_id=?", [trip], default);
        var restored = await Body(await factory.Send("GET", path, viewer));
        transfer = restored.GetProperty("transferBuffers")[0];
        Assert.AreEqual("confirmed", transfer.Get("verificationStatus"));
        Assert.AreEqual("insufficient", transfer.Get("bufferStatus"));
        Assert.AreEqual("confirmed", restored.Get("transferStatus"));
        Assert.AreEqual("SG-TEST:hotel", transfer.Get("sourceReference"));
        Assert.IsTrue(transfer.GetProperty("bookingConfirmed").GetBoolean());
    }

    [TestMethod]
    public async Task Dietary_and_transfer_freshness_and_booking_never_follow_a_suggestion()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        await factory.Send("PATCH", $"/api/v1/trips/{trip}/freshness/dietary", owner, new { stale = true, checkedAt = "2026-12-21T11:59:00Z", maxAgeSeconds = 60 });
        var stale = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner));
        Assert.AreEqual("stale", stale.Get("dietaryEvidenceStatus"));
        Assert.AreEqual("unverified", stale.Get("dietaryStatus"));
        Assert.AreEqual("unverified", stale.Get("dietaryEligibility"));
        Assert.AreEqual(0, stale.GetProperty("suitableOptions").GetArrayLength());
        Assert.AreEqual(TripImport.ToUtc("2026-12-21T11:59:00Z"), TripImport.ToUtc(stale.Get("dietaryCheckedAt")));
        await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/dietary", owner, new { checkedAt = "2026-12-21T11:59:01Z" });
        var verified = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner));
        Assert.AreEqual("suggested", verified.Get("dietaryStatus"));
        Assert.AreEqual(2, verified.GetProperty("suitableOptions").GetArrayLength());
        factory.Clock.Advance(TimeSpan.FromSeconds(1));
        var expired = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner));
        Assert.AreEqual("stale", expired.Get("dietaryEvidenceStatus"));
        Assert.AreEqual("unverified", expired.Get("dietaryStatus"));
        await factory.Gateway.Query("UPDATE transportation_legs SET reservation_id=NULL,status='confirmed' WHERE trip_id=?", [trip], default);
        var transfer = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        Assert.AreEqual("confirmed", transfer.Get("verificationStatus"));
        Assert.AreEqual("insufficient", transfer.Get("bufferStatus"));
        Assert.IsTrue(transfer.GetProperty("bookingConfirmed").GetBoolean());
        var flight = (await factory.Gateway.Query("SELECT id FROM reservations WHERE trip_id=? AND key='flight'", [trip], default)).First!.Value.Text("id");
        await factory.Gateway.Query("DELETE FROM conflicts WHERE trip_id=?", [trip], default);
        await factory.Gateway.Query("UPDATE reservations SET status='unverified' WHERE trip_id=? AND key='flight'", [trip], default);
        await factory.Gateway.Query("UPDATE transportation_legs SET reservation_id=? WHERE trip_id=?", [flight, trip], default);
        transfer = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        Assert.AreEqual("unverified", transfer.Get("verificationStatus"));
        Assert.AreEqual("unverified", transfer.Get("bufferStatus"));
        Assert.IsFalse(transfer.GetProperty("bookingConfirmed").GetBoolean());
        await factory.Gateway.Query("UPDATE transportation_legs SET reservation_id=NULL WHERE trip_id=?", [trip], default);
        await factory.Gateway.Query("UPDATE sources SET status='suggested' WHERE trip_id=? AND key='hotel'", [trip], default);
        transfer = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        Assert.AreEqual("suggested", transfer.Get("verificationStatus"));
        Assert.AreEqual("unverified", transfer.Get("status"));
        Assert.IsFalse(transfer.GetProperty("bookingConfirmed").GetBoolean());
        await factory.Gateway.Query("UPDATE sources SET status='conflicted' WHERE trip_id=? AND key='hotel'", [trip], default);
        transfer = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        Assert.AreEqual("conflicted", transfer.Get("evidenceStatus"));
        Assert.AreEqual("unverified", transfer.Get("verificationStatus"));
        Assert.AreEqual("unverified", transfer.Get("bufferStatus"));
        Assert.IsFalse(transfer.GetProperty("bookingConfirmed").GetBoolean());
        await factory.Gateway.Query("UPDATE sources SET status='confirmed',checked_at=NULL WHERE trip_id=? AND key='hotel'", [trip], default);
        transfer = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        Assert.AreEqual("unverified", transfer.Get("verificationStatus"));
        Assert.AreEqual("unverified", transfer.Get("bufferStatus"));
        Assert.IsFalse(transfer.GetProperty("bookingConfirmed").GetBoolean());
    }

    [TestMethod]
    public async Task Transfer_source_staleness_survives_a_linked_conflict_and_reverification()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        var initial = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        Assert.AreEqual("conflicted", initial.Get("evidenceStatus"));
        Assert.IsFalse(initial.GetProperty("stale").GetBoolean());
        await factory.Send("PATCH", $"/api/v1/trips/{trip}/freshness/hotel", owner, new { stale = true, checkedAt = "2026-12-21T11:59:00Z", maxAgeSeconds = 60 });
        var stale = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        Assert.AreEqual("conflicted", stale.Get("evidenceStatus"));
        Assert.IsTrue(stale.GetProperty("stale").GetBoolean());
        Assert.AreEqual("unverified", stale.Get("verificationStatus"));
        Assert.AreEqual("unverified", stale.Get("bufferStatus"));
        Assert.IsFalse(stale.GetProperty("bookingConfirmed").GetBoolean());
        Assert.AreEqual(30, stale.GetProperty("bufferMinutes").GetInt32());
        Assert.AreEqual(90, stale.GetProperty("requiredBufferMinutes").GetInt32());
        Assert.AreEqual(TripImport.ToUtc("2026-12-21T12:00:00Z"), TripImport.ToUtc(stale.Get("expiresAt")));
        var verified = await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/hotel", owner, new { checkedAt = "2026-12-21T11:59:01Z" });
        Assert.AreEqual(HttpStatusCode.OK, verified.StatusCode);
        stale = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        Assert.AreEqual("conflicted", stale.Get("evidenceStatus"));
        Assert.IsFalse(stale.GetProperty("stale").GetBoolean());
        Assert.IsFalse(stale.GetProperty("bookingConfirmed").GetBoolean());
        factory.Clock.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerSecond - 1));
        stale = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        Assert.IsFalse(stale.GetProperty("stale").GetBoolean());
        factory.Clock.Advance(TimeSpan.FromTicks(1));
        stale = (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        Assert.AreEqual("conflicted", stale.Get("evidenceStatus"));
        Assert.IsTrue(stale.GetProperty("stale").GetBoolean());
    }

    [TestMethod]
    public async Task Transfer_expiry_optional_status_reference_and_invalid_fields_do_not_confirm_booking()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        await factory.Gateway.Query("UPDATE transportation_legs SET reservation_id=NULL,status='confirmed' WHERE trip_id=?", [trip], default);
        await factory.Send("PATCH", $"/api/v1/trips/{trip}/freshness/hotel", owner, new { stale = false, checkedAt = "2026-12-21T11:59:01Z", maxAgeSeconds = 60 });
        async Task<JsonElement> Transfer() => (await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/readiness", owner))).GetProperty("transferBuffers")[0];
        void AssertTransfer(JsonElement item, string evidence, string verification, string buffer, bool booked)
        {
            Assert.AreEqual(evidence, item.Get("evidenceStatus"));
            Assert.AreEqual(verification, item.Get("verificationStatus"));
            Assert.AreEqual(buffer, item.Get("bufferStatus"));
            Assert.AreEqual(booked, item.GetProperty("bookingConfirmed").GetBoolean());
            Assert.AreEqual(30, item.GetProperty("bufferMinutes").GetInt32());
            Assert.AreEqual(90, item.GetProperty("requiredBufferMinutes").GetInt32());
        }
        AssertTransfer(await Transfer(), "confirmed", "confirmed", "insufficient", true);
        await factory.Gateway.Query("UPDATE transportation_legs SET status='optional' WHERE trip_id=?", [trip], default);
        var optional = await Transfer();
        AssertTransfer(optional, "confirmed", "suggested", "insufficient", false);
        Assert.AreEqual("optional", optional.Get("status"));
        await factory.Gateway.Query("UPDATE transportation_legs SET status='confirmed',source_reference='wrong-reference' WHERE trip_id=?", [trip], default);
        AssertTransfer(await Transfer(), "confirmed", "unverified", "unverified", false);
        await factory.Gateway.Query("PRAGMA ignore_check_constraints=ON", [], default);
        await factory.Gateway.Query("UPDATE transportation_legs SET source_reference='SG-TEST:hotel',ends_at_utc='2027-04-02T01:00:00Z' WHERE trip_id=?", [trip], default);
        AssertTransfer(await Transfer(), "confirmed", "unverified", "unverified", false);
        await factory.Gateway.Query("UPDATE transportation_legs SET ends_at_utc='2027-04-02T02:45:00Z',time_zone='invalid-zone' WHERE trip_id=?", [trip], default);
        AssertTransfer(await Transfer(), "confirmed", "unverified", "unverified", false);
        await factory.Gateway.Query("UPDATE transportation_legs SET time_zone='Asia/Singapore' WHERE trip_id=?", [trip], default);
        await factory.Gateway.Query("UPDATE transportation_legs SET buffer_minutes=-1 WHERE trip_id=?", [trip], default);
        var invalid = await Transfer();
        Assert.AreEqual("unverified", invalid.Get("verificationStatus"));
        Assert.AreEqual("unverified", invalid.Get("bufferStatus"));
        Assert.AreEqual(-1, invalid.GetProperty("bufferMinutes").GetInt32());
        Assert.IsFalse(invalid.GetProperty("bookingConfirmed").GetBoolean());
        await factory.Gateway.Query("UPDATE transportation_legs SET buffer_minutes=30,required_buffer_minutes=-1 WHERE trip_id=?", [trip], default);
        invalid = await Transfer();
        Assert.AreEqual("unverified", invalid.Get("verificationStatus"));
        Assert.AreEqual(-1, invalid.GetProperty("requiredBufferMinutes").GetInt32());
        Assert.IsFalse(invalid.GetProperty("bookingConfirmed").GetBoolean());
        await factory.Gateway.Query("UPDATE transportation_legs SET required_buffer_minutes=90 WHERE trip_id=?", [trip], default);
        await factory.Gateway.Query("PRAGMA ignore_check_constraints=OFF", [], default);
        factory.Clock.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerSecond - 1));
        AssertTransfer(await Transfer(), "confirmed", "confirmed", "insufficient", true);
        factory.Clock.Advance(TimeSpan.FromTicks(1));
        var expired = await Transfer();
        AssertTransfer(expired, "stale", "unverified", "unverified", false);
        Assert.IsTrue(expired.GetProperty("stale").GetBoolean());
        Assert.AreEqual(TripImport.ToUtc("2026-12-21T12:00:01Z"), TripImport.ToUtc(expired.Get("expiresAt")));
        var verified = await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/hotel", owner, new { checkedAt = "2026-12-21T12:00:01Z" });
        Assert.AreEqual(HttpStatusCode.OK, verified.StatusCode);
        var restored = await Transfer();
        AssertTransfer(restored, "confirmed", "confirmed", "insufficient", true);
        Assert.IsFalse(restored.GetProperty("stale").GetBoolean());
    }

    [TestMethod]
    public async Task Readiness_requires_verified_evidence_and_documents_remain_member_scoped()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        var editor = await factory.Member(owner, "editor");
        var viewer = await factory.Member(owner, "viewer");
        var readinessPath = $"/api/v1/trips/{trip}/readiness";
        var documentsPath = $"/api/v1/trips/{trip}/documents";
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await factory.Send("GET", readinessPath)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await factory.Send("GET", documentsPath)).StatusCode);
        var absent = await factory.Send("GET", readinessPath, viewer);
        Assert.AreEqual(HttpStatusCode.OK, absent.StatusCode);
        var empty = await Body(absent);
        Assert.AreEqual("unverified", empty.Get("entryStatus"));
        Assert.AreEqual("unverified", empty.Get("entryEligibility"));
        Assert.AreEqual("unverified", empty.Get("sourceStatus"));
        Assert.AreEqual(JsonValueKind.Null, empty.GetProperty("entryRequirement").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, empty.GetProperty("sourceUrl").ValueKind);
        Assert.AreEqual(0, empty.GetProperty("transferBuffers").GetArrayLength());
        Assert.AreEqual(0, (await Body(await factory.Send("GET", documentsPath, viewer))).GetProperty("documents").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.Created, (await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);
        var imported = await Body(await factory.Send("GET", readinessPath, viewer));
        Assert.AreEqual("suggested", imported.Get("sourceStatus"));
        Assert.AreEqual("unverified", imported.Get("entryEligibility"));
        await factory.Gateway.Query("UPDATE travel_readiness SET entry_status='confirmed' WHERE trip_id=?", [trip], default);
        var unverified = await Body(await factory.Send("GET", readinessPath, editor));
        Assert.AreEqual("unverified", unverified.Get("entryStatus"));
        Assert.AreEqual("unverified", unverified.Get("entryEligibility"));
        Assert.AreEqual("suggested", unverified.Get("sourceStatus"));
        await factory.Gateway.Query("UPDATE sources SET status='confirmed',checked_at=NULL WHERE trip_id=? AND key='official'", [trip], default);
        unverified = await Body(await factory.Send("GET", readinessPath, owner));
        Assert.AreEqual("unverified", unverified.Get("sourceStatus"));
        Assert.AreEqual("unverified", unverified.Get("entryEligibility"));
        Assert.AreEqual(JsonValueKind.Null, unverified.GetProperty("checkedAt").ValueKind);
        var verified = await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/official", owner, new { checkedAt = "2026-12-21T11:59:01Z" });
        Assert.AreEqual(HttpStatusCode.OK, verified.StatusCode);
        var confirmed = await Body(await factory.Send("GET", readinessPath, viewer));
        Assert.AreEqual("confirmed", confirmed.Get("sourceStatus"));
        Assert.AreEqual("confirmed", confirmed.Get("entryEligibility"));
        Assert.AreEqual("2026-12-21T11:59:01Z", confirmed.Get("checkedAt"));
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("PATCH", $"/api/v1/trips/{trip}/freshness/official", owner, new { stale = true, maxAgeSeconds = 60 })).StatusCode);
        var stale = await Body(await factory.Send("GET", readinessPath, viewer));
        Assert.AreEqual("stale", stale.Get("sourceStatus"));
        Assert.AreEqual("unverified", stale.Get("entryEligibility"));
        Assert.AreEqual("2026-12-21T12:00:01Z", stale.Get("sourceExpiresAt"));
        var documents = await Body(await factory.Send("GET", documentsPath, viewer));
        var document = documents.GetProperty("documents")[0];
        Assert.AreEqual("sg-test-itinerary", document.Get("key"));
        Assert.AreEqual("unverified", document.Get("status"));
        Assert.AreEqual("confirmed", document.Get("sourceStatus"));
        Assert.AreEqual("synthetic-confirmation", document.Get("sourceType"));
        Assert.AreEqual("2026-12-21T00:00:00Z", document.Get("sourceCheckedAt"));
        Assert.AreEqual(JsonValueKind.Null, document.GetProperty("sourceExpiresAt").ValueKind);
        Assert.IsFalse(document.GetProperty("contentAvailable").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, document.GetProperty("sourceUrl").ValueKind);
        Assert.IsFalse(document.TryGetProperty("objectKey", out _));
        Assert.IsFalse(document.TryGetProperty("object_key", out _));
        const string documentSource = "https://www.ica.gov.sg/enter-transit-depart/entering-singapore";
        await factory.Gateway.Query("UPDATE sources SET url=? WHERE trip_id=? AND key='hotel'", [documentSource, trip], default);
        var metadata = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/documents/sg-test-itinerary/metadata", editor));
        Assert.AreEqual(documentSource, metadata.Get("sourceUrl"));
        Assert.IsFalse(metadata.GetProperty("contentAvailable").GetBoolean());
        await factory.Gateway.PutDocument($"{trip}.sg-test-itinerary", System.Text.Encoding.UTF8.GetBytes("synthetic document"), default);
        metadata = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/documents/sg-test-itinerary/metadata", editor));
        Assert.IsTrue(metadata.GetProperty("contentAvailable").GetBoolean());
        var download = await factory.Send("GET", $"/api/v1/trips/{trip}/documents/sg-test-itinerary", viewer);
        Assert.AreEqual(HttpStatusCode.OK, download.StatusCode);
        Assert.AreEqual("synthetic document", await download.Content.ReadAsStringAsync());
        Assert.AreEqual("no-store", download.Headers.CacheControl!.ToString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("PUT", $"/api/v1/trips/{trip}/documents/sg-test-itinerary", viewer, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", documentsPath, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("PUT", documentsPath + "/editor-note", editor, new { synthetic = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", documentsPath + "/editor-note", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("PUT", documentsPath + "/viewer-note", viewer, new { synthetic = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("DELETE", $"/api/v1/trips/{trip}/members/{viewer.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("GET", readinessPath, viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("GET", documentsPath, viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("GET", $"/api/v1/trips/{trip}/documents/sg-test-itinerary", viewer)).StatusCode);
    }

    [TestMethod]
    public async Task Uploaded_documents_without_import_metadata_are_listed_as_unverified()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        var viewer = await factory.Member(owner, "viewer");
        var path = $"/api/v1/trips/{trip}/documents";
        var upload = await factory.Send("PUT", path + "/manual", owner, new { synthetic = true });
        Assert.AreEqual(HttpStatusCode.OK, upload.StatusCode);
        var list = await Body(await factory.Send("GET", path, viewer));
        var document = list.GetProperty("documents")[0];
        Assert.AreEqual("manual", document.Get("key"));
        Assert.AreEqual("manual", document.Get("title"));
        Assert.AreEqual("unverified", document.Get("status"));
        Assert.AreEqual("unverified", document.Get("sourceStatus"));
        Assert.IsTrue(document.GetProperty("contentAvailable").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, document.GetProperty("sourceId").ValueKind);
        Assert.IsFalse(document.TryGetProperty("objectKey", out _));
        var metadata = await Body(await factory.Send("GET", path + "/manual/metadata", viewer));
        Assert.AreEqual(document.Get("id"), metadata.Get("id"));
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", path + "/manual", viewer)).StatusCode);
    }

    [TestMethod]
    public async Task Document_availability_checks_are_bounded_and_preserve_list_order()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        for (var index = 0; index < 8; index++)
            await factory.Gateway.Query(Sql.SaveDocument, [trip, $"doc-{index}", $"{trip}.doc-{index}", owner.UserId, "2026-12-21T00:00:00Z"], default);
        var active = 0;
        var peak = 0;
        factory.Gateway.Availability = async (_, token) =>
        {
            var current = Interlocked.Increment(ref active);
            int prior;
            do { prior = peak; if (current <= prior) break; } while (Interlocked.CompareExchange(ref peak, current, prior) != prior);
            await Task.Delay(75, token);
            Interlocked.Decrement(ref active);
            return true;
        };
        var result = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/documents", owner));
        var documents = result.GetProperty("documents").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(Enumerable.Range(0, 8).Select(index => $"doc-{index}").ToArray(), documents.Select(row => row.Get("key")).ToArray());
        Assert.IsTrue(documents.All(row => row.GetProperty("contentAvailable").GetBoolean()));
        Assert.IsTrue(peak is >= 2 and <= 4, peak.ToString());
    }

    [TestMethod]
    public async Task Owner_only_import_and_source_management_and_revoked_document_access()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        var editor = await factory.Member(owner, "editor");
        var viewer = await factory.Member(owner, "viewer");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await factory.Send("POST", $"/api/v1/trips/{trip}/import", body: new { fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", $"/api/v1/trips/{trip}/import", editor, new { fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", $"/api/v1/trips/{trip}/import", viewer, new { fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/hotel", editor, new { checkedAt = "2026-12-21T00:00:00Z" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", $"/api/v1/trips/{trip}/sources", viewer, new { key = "hotel", checkedAt = "2026-12-21T00:00:00Z" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("DELETE", $"/api/v1/trips/{trip}/sources/hotel", editor)).StatusCode);
        var unknown = Guid.NewGuid().ToString();
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("POST", $"/api/v1/trips/{unknown}/import", owner, new { fixture = "SG-TEST" })).StatusCode);
        var otherTrip = Guid.NewGuid().ToString();
        var otherUser = Guid.NewGuid().ToString();
        const string now = "2026-12-21T00:00:00Z";
        await factory.Gateway.Query("INSERT INTO users(id,display_name,created_at) VALUES(?, 'Synthetic other',?)", [otherUser, now], default);
        await factory.Gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,'other','Synthetic other',?,?)", [otherTrip, now, now], default);
        await factory.Gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?,'owner',?)", [otherTrip, otherUser, now], default);
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("POST", $"/api/v1/trips/{otherTrip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" }, csrf: false)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", $"/api/v1/trips/{trip}/itinerary", viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", $"/api/v1/trips/{trip}/sources", viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", $"/api/v1/trips/{trip}/sources/hotel", viewer)).StatusCode);
        var metadata = await factory.Send("GET", $"/api/v1/trips/{trip}/documents/sg-test-itinerary/metadata", viewer);
        Assert.AreEqual(HttpStatusCode.OK, metadata.StatusCode);
        var raw = await metadata.Content.ReadAsStringAsync();
        Assert.IsFalse(raw.Contains("objectKey", StringComparison.Ordinal));
        Assert.IsFalse(raw.Contains("object_key", StringComparison.Ordinal));
        var update = await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/hotel", owner, new { checkedAt = "2026-12-21T01:00:00+01:00" });
        Assert.AreEqual(HttpStatusCode.OK, update.StatusCode);
        Assert.AreEqual("2026-12-21T00:00:00Z", (await Body(update)).Get("checkedAt"));
        Assert.AreEqual(HttpStatusCode.Conflict, (await factory.Send("DELETE", $"/api/v1/trips/{trip}/sources/hotel", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/hotel", viewer, new { checkedAt = "2026-12-21T00:00:00Z" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("POST", $"/api/v1/trips/{trip}/sessions/{viewer.SessionId}/revoke", owner, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await factory.Send("GET", $"/api/v1/trips/{trip}/documents/sg-test-itinerary/metadata", viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await factory.Send("GET", $"/api/v1/trips/{trip}/documents/sg-test-itinerary", viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", $"/api/v1/trips/{trip}/documents/sg-test-itinerary/metadata", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("DELETE", $"/api/v1/trips/{trip}/members/{editor.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("GET", $"/api/v1/trips/{trip}/documents/sg-test-itinerary/metadata", editor)).StatusCode);
    }

    [TestMethod]
    public async Task Source_verification_clears_staleness_atomically_and_preserves_the_age_policy()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        var stale = await Body(await factory.Send("PATCH", $"/api/v1/trips/{trip}/freshness/hotel", owner,
            new { stale = true, checkedAt = "2026-12-21T11:00:00Z", maxAgeSeconds = 60 }));
        Assert.AreEqual("stale", stale.Get("status"));
        Assert.AreEqual(60, stale.GetProperty("maxAgeSeconds").GetInt32());
        var before = (await factory.Gateway.Query("SELECT stale,max_age_seconds,updated_at FROM m07_source_freshness WHERE trip_id=?", [trip], default)).First!.Value;
        var verified = await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/hotel", owner,
            new { checkedAt = "2026-12-21T12:59:01+01:00" });
        Assert.AreEqual(HttpStatusCode.OK, verified.StatusCode, await verified.Content.ReadAsStringAsync());
        var source = await Body(verified);
        Assert.AreEqual("confirmed", source.Get("status"));
        Assert.IsTrue(source.GetProperty("confirmed").GetBoolean());
        Assert.IsFalse(source.GetProperty("stale").GetBoolean());
        Assert.AreEqual("2026-12-21T11:59:01Z", source.Get("checkedAt"));
        var after = (await factory.Gateway.Query("SELECT stale,max_age_seconds,updated_at FROM m07_source_freshness WHERE trip_id=?", [trip], default)).First!.Value;
        Assert.AreEqual(0L, after.Number("stale"));
        Assert.AreEqual(60L, after.Number("max_age_seconds"));
        Assert.AreEqual(before.Text("updated_at"), after.Text("updated_at"));
        Assert.AreEqual(1, factory.Gateway.Statements.Count(sql => sql == UpdateSourceSql));
        Assert.IsFalse(factory.Gateway.Statements.Any(sql => sql.StartsWith("UPDATE m07_source_freshness", StringComparison.Ordinal)));
        var freshness = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/freshness/hotel", owner));
        Assert.AreEqual("confirmed", freshness.Get("status"));
        var nested = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/reservations", owner));
        Assert.AreEqual("confirmed", nested.GetProperty("reservations")[1].Get("sourceStatus"));
        factory.Clock.Advance(TimeSpan.FromSeconds(1));
        freshness = await Body(await factory.Send("GET", $"/api/v1/trips/{trip}/freshness/hotel", owner));
        Assert.AreEqual("stale", freshness.Get("status"));
        Assert.AreEqual("2026-12-21T11:59:01Z", freshness.Get("lastVerifiedAt"));
        var raw = (await factory.Gateway.Query("SELECT stale,max_age_seconds FROM m07_source_freshness WHERE trip_id=?", [trip], default)).First!.Value;
        Assert.AreEqual(0L, raw.Number("stale"));
        Assert.AreEqual(60L, raw.Number("max_age_seconds"));
        var explicitStale = await Body(await factory.Send("PATCH", $"/api/v1/trips/{trip}/freshness/hotel", owner,
            new { stale = true, checkedAt = "2026-12-21T11:59:01Z" }));
        Assert.AreEqual("stale", explicitStale.Get("status"));
        var editor = await factory.Member(owner, "editor");
        var denied = await factory.Gateway.Query(UpdateSourceSql,
            ["2026-12-21T12:00:01Z", "2026-12-21T12:00:01Z", trip, "hotel", trip, editor.UserId], default);
        Assert.AreEqual(0, denied.Rows.Count);
        var stillStale = (await factory.Gateway.Query("SELECT stale FROM m07_source_freshness WHERE trip_id=?", [trip], default)).First!.Value;
        Assert.AreEqual(1L, stillStale.Number("stale"));
    }

    [TestMethod]
    public async Task Future_source_verification_rejects_before_changing_either_record()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        await factory.Send("PATCH", $"/api/v1/trips/{trip}/freshness/hotel", owner,
            new { stale = true, checkedAt = "2026-12-21T11:00:00Z", maxAgeSeconds = 90 });
        var before = (await factory.Gateway.Query("SELECT s.checked_at,f.stale,f.max_age_seconds,f.updated_at FROM sources s JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id WHERE s.trip_id=? AND s.key='hotel'", [trip], default)).First!.Value;
        factory.Clock.Advance(TimeSpan.FromTicks(1));
        var future = await factory.Send("PATCH", $"/api/v1/trips/{trip}/sources/hotel", owner, new { checkedAt = "2026-12-21T20:00:00.0000002+08:00" });
        Assert.AreEqual(HttpStatusCode.BadRequest, future.StatusCode);
        StringAssert.Contains(await future.Content.ReadAsStringAsync(), "invalid_freshness");
        var after = (await factory.Gateway.Query("SELECT s.checked_at,f.stale,f.max_age_seconds,f.updated_at FROM sources s JOIN m07_source_freshness f ON f.trip_id=s.trip_id AND f.source_id=s.id WHERE s.trip_id=? AND s.key='hotel'", [trip], default)).First!.Value;
        Assert.AreEqual(before.Text("checked_at"), after.Text("checked_at"));
        Assert.AreEqual(before.Number("stale"), after.Number("stale"));
        Assert.AreEqual(before.Number("max_age_seconds"), after.Number("max_age_seconds"));
        Assert.AreEqual(before.Text("updated_at"), after.Text("updated_at"));
        Assert.IsFalse(factory.Gateway.Statements.Contains(UpdateSourceSql));
        var latest = await factory.Send("POST", $"/api/v1/trips/{trip}/sources", owner, new { key = "hotel", checkedAt = "2026-12-21T20:00:00.0000001+08:00" });
        Assert.AreEqual(HttpStatusCode.OK, latest.StatusCode, await latest.Content.ReadAsStringAsync());
        var source = await Body(latest);
        Assert.AreEqual("2026-12-21T12:00:00.0000001Z", source.Get("checkedAt"));
        Assert.IsFalse(source.GetProperty("stale").GetBoolean());
        var malformed = await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/hotel", owner, new { checkedAt = "2026-12-21T12:00:00" });
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        var noFreshness = await factory.Send("PUT", $"/api/v1/trips/{trip}/sources/flight", owner, new { checkedAt = "2026-12-21T11:00:00Z" });
        Assert.AreEqual(HttpStatusCode.OK, noFreshness.StatusCode);
        var unverified = await Body(noFreshness);
        Assert.AreEqual("unverified", unverified.Get("status"));
        Assert.IsFalse(unverified.GetProperty("stale").GetBoolean());
    }

    [TestMethod]
    public async Task Import_metrics_are_aggregate_and_never_contain_fixture_payload()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var trip = owner.Trip;
        var measurements = new List<(string Name, long Value, string[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == Observability.Source && instrument.Name.StartsWith("travel.import.", StringComparison.Ordinal))
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var attributes = tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}").ToArray();
            measurements.Add((instrument.Name, value, attributes));
        });
        listener.Start();
        await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        await factory.Send("POST", $"/api/v1/trips/{trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.IsTrue(measurements.Any(item => item.Name == "travel.import.count" && item.Tags.Contains("outcome=imported")));
        Assert.IsTrue(measurements.Any(item => item.Name == "travel.import.count" && item.Tags.Contains("outcome=duplicate")));
        Assert.IsTrue(measurements.Any(item => item.Name == "travel.import.duplicates" && item.Value == 1));
        Assert.IsTrue(measurements.Any(item => item.Name == "travel.import.conflicts" && item.Value == 1));
        Assert.IsTrue(measurements.All(item => item.Tags.All(tag => tag.StartsWith("outcome=", StringComparison.Ordinal))));
    }

    private static async Task<Dictionary<string, string[]>> ImportIds(Factory factory, string trip)
    {
        var ids = new Dictionary<string, string[]>();
        foreach (var table in ImportTables)
        {
            var rows = await factory.Gateway.Query($"SELECT {table.Key} AS id FROM {table.Table} WHERE trip_id=? ORDER BY {table.Key}", [trip], default);
            Assert.AreEqual(table.Count, rows.Rows.Count, table.Table);
            ids[table.Table] = rows.Rows.Select(row => row.Get("id")).ToArray();
        }
        return ids;
    }

    private static Dictionary<string, string[]> ImportIds(CosmosItem import) =>
        import.Data.EnumerateObject().Where(field => field.Name is "sources" or "reservations" or "itinerary" or "documents" or "conflicts" or "transportation")
            .ToDictionary(field => field.Name, field => field.Value.EnumerateArray().Select(row => row.Get("id")).Order(StringComparer.Ordinal).ToArray());

    [TestMethod]
    public async Task Manual_itinerary_allows_owners_and_editors_but_not_viewers_and_replays_without_duplicates()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var editor = await factory.Member(owner, "editor");
        var viewer = await factory.Member(owner, "viewer");
        var path = $"/api/v1/trips/{owner.Trip}/itinerary";
        var request = new { title = "Synthetic walk", kind = "activity", localDate = "2027-04-02", timeZone = "Asia/Singapore", position = 2, idempotencyKey = "editor-create" };
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", path, viewer, request)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await factory.Send("POST", path, body: request)).StatusCode);
        var created = await factory.Send("POST", path, editor, request);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var entry = await Body(created);
        var id = entry.Get("id");
        Assert.AreEqual("unverified", entry.Get("status"));
        Assert.AreEqual("unverified", entry.Get("sourceStatus"));
        Assert.AreEqual("manual", entry.Get("sourceReference"));
        Assert.AreEqual("2027-04-02", entry.Get("day"));
        Assert.AreEqual("Asia/Singapore", entry.Get("timeZone"));
        Assert.AreEqual(1, entry.GetProperty("revision").GetInt64());
        Assert.AreEqual(id, (await Body(await factory.Send("POST", path, editor, request))).Get("id"));
        Assert.AreEqual(HttpStatusCode.Conflict, (await factory.Send("POST", path, editor, request with { title = "Different" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", path + "/" + entry.Get("key"), viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("PATCH", path + "/" + id, viewer, new { title = "Denied", revision = 1 })).StatusCode);
        var edit = new { title = "Synthetic edited walk", revision = 1, idempotencyKey = "editor-edit" };
        var edited = await factory.Send("PATCH", path + "/" + id, editor, edit);
        Assert.AreEqual(HttpStatusCode.OK, edited.StatusCode, await edited.Content.ReadAsStringAsync());
        entry = await Body(edited);
        Assert.AreEqual("Synthetic edited walk", entry.Get("title"));
        Assert.AreEqual(2, entry.GetProperty("revision").GetInt64());
        Assert.AreEqual("unverified", entry.Get("sourceStatus"));
        Assert.AreEqual(2, (await Body(await factory.Send("PUT", path + "/" + id, editor, edit))).GetProperty("revision").GetInt64());
        var conflict = await factory.Send("PATCH", path + "/" + id, owner, new { title = "Stale", revision = 1 });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        var conflictBody = await Body(conflict);
        Assert.AreEqual(2, conflictBody.GetProperty("currentRevision").GetInt64());
        Assert.AreEqual(1, conflictBody.GetProperty("expectedRevision").GetInt64());
        var ownerEdit = await factory.Send("PATCH", path + "/" + id, owner, new { title = "Synthetic owner edit", revision = 2 });
        Assert.AreEqual(HttpStatusCode.OK, ownerEdit.StatusCode, await ownerEdit.Content.ReadAsStringAsync());
        Assert.AreEqual(3, (await Body(ownerEdit)).GetProperty("revision").GetInt64());
        var list = await Body(await factory.Send("GET", path, viewer));
        Assert.AreEqual(1, list.GetProperty("itinerary").GetArrayLength());
        Assert.AreEqual("Synthetic owner edit", list.GetProperty("itinerary")[0].Get("title"));
        var commands = (await factory.Gateway.Query("SELECT payload FROM m02_itinerary_commands", [], default)).Rows;
        Assert.IsTrue(commands.All(command => command.GetProperty("payload").ValueKind == JsonValueKind.Null));
    }

    [TestMethod]
    public async Task Manual_itinerary_rejects_private_fields_and_invalid_timing_without_changes()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/itinerary";
        var valid = new { title = "Synthetic timed walk", kind = "activity", status = "optional", dateOnly = false,
            startsAtUtc = "2027-04-02T09:30:00+08:00", endsAtUtc = "2027-04-02T10:30:00+08:00", timeZone = "Asia/Singapore", position = 0 };
        foreach (var body in new object[] {
            new { title = "Private reference sentinel", bookingReference = "private-booking-sentinel", localDate = "2027-04-02" },
            new { title = "Booking reference: ABC123", localDate = "2027-04-02" },
            new { title = "Booking ref: ABC123", localDate = "2027-04-02" },
            new { title = "Confirmation #ABC123", localDate = "2027-04-02" },
            new { title = "booking_reference=ABC123", localDate = "2027-04-02" },
            new { title = "Private reference sentinel", confirmationNumber = "private-booking-sentinel", localDate = "2027-04-02" },
            new { title = "Private reference sentinel", sourceId = Guid.NewGuid().ToString(), localDate = "2027-04-02" },
            new { title = "Private reference sentinel", reservationId = Guid.NewGuid().ToString(), localDate = "2027-04-02" },
            new { title = "Synthetic", kind = "pnr-abc123", localDate = "2027-04-02" },
            new { title = "Synthetic", kind = "ticket-no-abc123", localDate = "2027-04-02" },
            new { title = "Synthetic", key = "PNR-ABC123", localDate = "2027-04-02" },
            new { title = "Synthetic", idempotencyKey = "PNR-ABC123", localDate = "2027-04-02" },
            new { title = "Synthetic", localDate = "2027-04-02", status = "confirmed" },
            new { title = "Synthetic", localDate = "2027-02-30" },
            new { title = "Synthetic", startsAtUtc = "2027-04-02T09:30:00", timeZone = "Asia/Singapore" },
            new { title = "Synthetic", startsAtUtc = "2027-04-02T09:30:00Z", timeZone = "not/a-zone" },
            new { title = "Synthetic", dateOnly = false, startsAtUtc = "2027-04-02T09:30:00Z" },
            valid with { endsAtUtc = "2027-04-02T08:30:00+08:00" },
            valid with { kind = "unsafe kind" }, valid with { position = -1 } })
        {
            var failed = await factory.Send("POST", path, owner, body);
            Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode, await failed.Content.ReadAsStringAsync());
            Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("private-booking-sentinel", StringComparison.Ordinal));
        }
        Assert.AreEqual(0, (await Body(await factory.Send("GET", path, owner))).GetProperty("itinerary").GetArrayLength());
        var created = await factory.Send("POST", path, owner, valid);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var entry = await Body(created);
        Assert.AreEqual("2027-04-02T01:30:00Z", entry.Get("startsAtUtc"));
        Assert.AreEqual("2027-04-02T02:30:00Z", entry.Get("endsAtUtc"));
        Assert.AreEqual("2027-04-02", entry.Get("day"));
        Assert.AreEqual("optional", entry.Get("status"));
        var id = entry.Get("id");
        foreach (var kind in new[] { "pnr-abc123", "ticket-no-abc123" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("PATCH", path + "/" + id, owner, new { kind, revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("PATCH", path + "/" + id, owner,
            new { title = "Synthetic", revision = 1, idempotencyKey = "PNR-ABC123" })).StatusCode);
        var changed = await factory.Send("PATCH", path + "/" + id, owner, new { revision = 1, startsAtUtc = "2027-04-03T09:30:00+08:00", endsAtUtc = (string?)null });
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode, await changed.Content.ReadAsStringAsync());
        entry = await Body(changed);
        Assert.AreEqual("2027-04-03", entry.Get("day"));
        Assert.AreEqual(JsonValueKind.Null, entry.GetProperty("endsAtUtc").ValueKind);
        Assert.AreEqual("Asia/Singapore", entry.Get("timeZone"));
        var date = await factory.Send("PATCH", path + "/" + id, owner, new { revision = 2, dateOnly = true, localDate = "2027-04-04" });
        Assert.AreEqual(HttpStatusCode.OK, date.StatusCode, await date.Content.ReadAsStringAsync());
        entry = await Body(date);
        Assert.IsTrue(entry.GetProperty("dateOnly").GetBoolean());
        Assert.AreEqual("2027-04-04", entry.Get("day"));
        Assert.AreEqual(JsonValueKind.Null, entry.GetProperty("startsAtUtc").ValueKind);
    }

    [TestMethod]
    public async Task Stale_edits_report_revision_conflict_before_validating_against_new_timing()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var editor = await factory.Member(owner, "editor");
        var path = $"/api/v1/trips/{owner.Trip}/itinerary";
        var created = await factory.Send("POST", path, owner, new { title = "Synthetic date", localDate = "2027-04-02" });
        var entry = await Body(created);
        var id = entry.Get("id");
        var timed = new { revision = 1, dateOnly = false, startsAtUtc = "2027-04-03T09:30:00+08:00",
            timeZone = "Asia/Singapore", idempotencyKey = "timing-edit" };
        var changed = await factory.Send("PATCH", path + "/" + id, editor, timed);
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode, await changed.Content.ReadAsStringAsync());
        var stale = await factory.Send("PATCH", path + "/" + id, owner, new { revision = 1, localDate = "2027-04-04" });
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode, await stale.Content.ReadAsStringAsync());
        var conflict = await Body(stale);
        Assert.AreEqual(1, conflict.GetProperty("expectedRevision").GetInt64());
        Assert.AreEqual(2, conflict.GetProperty("currentRevision").GetInt64());
        var replay = await factory.Send("PATCH", path + "/" + id, editor, timed);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode, await replay.Content.ReadAsStringAsync());
        Assert.AreEqual(2, (await Body(replay)).GetProperty("revision").GetInt64());
    }

    [TestMethod]
    public async Task Itinerary_key_collisions_cleanup_timezones_and_fractional_intervals_are_safe()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/itinerary";
        var first = await factory.Send("POST", path, owner, new { title = "Reservation notes", key = "first", localDate = "2027-04-02" });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var entry = await Body(first);
        var id = entry.Get("id");
        Assert.AreEqual(HttpStatusCode.Conflict, (await factory.Send("POST", path, owner, new { title = "Collision", key = id, localDate = "2027-04-02" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await factory.Send("POST", path, owner, new { title = "Collision", key = "first", localDate = "2027-04-02" })).StatusCode);
        foreach (var title in new[] { "Booking ref: ABC123", "Confirmation #ABC123", "booking_reference=ABC123" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("PATCH", path + "/" + id, owner, new { title, revision = 1 })).StatusCode);
        var timed = await factory.Send("POST", path, owner, new { title = "Synthetic timed", key = "timed", startsAtUtc = "2027-04-02T01:30:00Z",
            endsAtUtc = "2027-04-02T01:30:00.5000000Z", timeZone = "UTC" });
        Assert.AreEqual(HttpStatusCode.Created, timed.StatusCode, await timed.Content.ReadAsStringAsync());
        entry = await Body(timed);
        Assert.AreEqual("2027-04-02T01:30:00.0000000Z", entry.Get("startsAtUtc"));
        Assert.AreEqual("2027-04-02T01:30:00.5000000Z", entry.Get("endsAtUtc"));
        var timedId = entry.Get("id");
        var zone = await factory.Send("PATCH", path + "/" + timedId, owner, new { revision = 1, timeZone = "America/Los_Angeles" });
        Assert.AreEqual(HttpStatusCode.OK, zone.StatusCode, await zone.Content.ReadAsStringAsync());
        entry = await Body(zone);
        Assert.AreEqual("2027-04-01", entry.Get("day"));
        Assert.AreEqual("America/Los_Angeles", entry.Get("timeZone"));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("PATCH", path + "/" + timedId, owner,
            new { revision = 2, timeZone = "UTC", localDate = "2027-04-01" })).StatusCode);
        await factory.Gateway.Query("DELETE FROM itinerary_entries WHERE id=?", [id], default);
        Assert.AreEqual(0, (await factory.Gateway.Query("SELECT revision FROM m02_itinerary_revisions WHERE entry_id=?", [id], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Manual_key_collision_rejects_first_fixture_import_without_overwriting()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/itinerary";
        var manual = await factory.Send("POST", path, owner, new { title = "Synthetic manual", key = "arrival", localDate = "2027-04-02" });
        Assert.AreEqual(HttpStatusCode.Created, manual.StatusCode, await manual.Content.ReadAsStringAsync());
        var entry = await Body(manual);
        var imported = await factory.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.Conflict, imported.StatusCode, await imported.Content.ReadAsStringAsync());
        StringAssert.Contains(await imported.Content.ReadAsStringAsync(), "itinerary_collision");
        var rows = (await Body(await factory.Send("GET", path, owner))).GetProperty("itinerary");
        Assert.AreEqual(1, rows.GetArrayLength());
        Assert.AreEqual(entry.Get("id"), rows[0].Get("id"));
        Assert.AreEqual("Synthetic manual", rows[0].Get("title"));
        Assert.AreEqual(0, await factory.Count("trip_imports"));
    }

    [TestMethod]
    public async Task Legacy_cross_collisions_prefer_exact_ids_and_atomic_import_rejects_both_directions()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/itinerary";
        var manual = await Body(await factory.Send("POST", path, owner, new { title = "Synthetic key", key = "first", localDate = "2027-04-02" }));
        var source = manual.Get("sourceId");
        await factory.Gateway.Query("INSERT INTO itinerary_entries(id,trip_id,key,title,kind,status,source_id,source_reference,local_date,date_only,position) VALUES(?,?,'second','Synthetic exact','activity','unverified',?,'manual','2027-04-02',1,2)",
            ["first", owner.Trip, source], default);
        var exact = await Body(await factory.Send("GET", path + "/first", owner));
        Assert.AreEqual("first", exact.Get("id"));
        Assert.AreEqual("second", exact.Get("key"));
        Assert.AreEqual("Synthetic exact", exact.Get("title"));
        var edit = await factory.Send("PATCH", path + "/first", owner, new { title = "Synthetic exact edit", revision = 1 });
        Assert.AreEqual(HttpStatusCode.OK, edit.StatusCode, await edit.Content.ReadAsStringAsync());
        Assert.AreEqual("second", (await Body(edit)).Get("key"));
        var fixtureId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{owner.Trip}:SG-TEST:itinerary:arrival")).AsSpan(0, 16)).ToString("D");
        await factory.Send("POST", path, owner, new { title = "Synthetic cross", key = fixtureId, localDate = "2027-04-02" });
        var import = await factory.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.Conflict, import.StatusCode, await import.Content.ReadAsStringAsync());
        StringAssert.Contains(await import.Content.ReadAsStringAsync(), "itinerary_collision");
        var rawPayload = JsonSerializer.Serialize(new { itinerary = new[] { new { id = fixtureId, key = "arrival" } } });
        var raw = await factory.Gateway.Query(ImportSql, [Guid.NewGuid().ToString(), owner.Trip, "SG-TEST", owner.UserId, "2026-12-21T00:00:00Z", rawPayload], default);
        Assert.AreEqual(0, raw.Rows.Count);
        Assert.AreEqual(0, await factory.Count("trip_imports"));
        var otherPayload = JsonSerializer.Serialize(new { itinerary = new[] { new { id = "first", key = "unused" } } });
        raw = await factory.Gateway.Query(ImportSql, [Guid.NewGuid().ToString(), owner.Trip, "SG-TEST", owner.UserId, "2026-12-21T00:00:00Z", otherPayload], default);
        Assert.AreEqual(0, raw.Rows.Count);
    }

    [TestMethod]
    public async Task Editing_imported_itinerary_preserves_source_and_reservation_but_never_confirms_an_unverified_source()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var editor = await factory.Member(owner, "editor");
        var path = $"/api/v1/trips/{owner.Trip}/itinerary";
        await factory.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" });
        var entries = (await Body(await factory.Send("GET", path, owner))).GetProperty("itinerary");
        var arrival = entries[0];
        var research = entries[2];
        Assert.AreEqual(1, arrival.GetProperty("revision").GetInt64());
        var update = await factory.Send("PATCH", path + "/" + arrival.Get("id"), editor, new { title = "Synthetic edited arrival", revision = 1 });
        Assert.AreEqual(HttpStatusCode.OK, update.StatusCode, await update.Content.ReadAsStringAsync());
        var edited = await Body(update);
        Assert.AreEqual(arrival.Get("sourceId"), edited.Get("sourceId"));
        Assert.AreEqual(arrival.Get("sourceReference"), edited.Get("sourceReference"));
        Assert.AreEqual(arrival.Get("reservationId"), edited.Get("reservationId"));
        Assert.AreEqual("confirmed", edited.Get("status"));
        Assert.AreEqual("confirmed", edited.Get("sourceStatus"));
        Assert.AreEqual("Asia/Singapore", edited.Get("timeZone"));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("PATCH", path + "/" + research.Get("id"), editor, new { status = "confirmed", revision = 1 })).StatusCode);
        var manual = await factory.Send("POST", path, editor, new { title = "Synthetic independent", localDate = "2027-04-03" });
        Assert.AreEqual(HttpStatusCode.Created, manual.StatusCode, await manual.Content.ReadAsStringAsync());
        var manualEntry = await Body(manual);
        Assert.AreNotEqual(arrival.Get("sourceId"), manualEntry.Get("sourceId"));
        Assert.AreEqual("unverified", manualEntry.Get("sourceStatus"));
        await factory.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" });
        entries = (await Body(await factory.Send("GET", path, owner))).GetProperty("itinerary");
        Assert.AreEqual(4, entries.GetArrayLength());
        Assert.AreEqual("Synthetic edited arrival", entries[0].Get("title"));
        Assert.AreEqual("unverified", entries[2].Get("status"));
    }

    [TestMethod]
    public async Task Manual_itinerary_rejects_bare_booking_references_without_rejecting_ordinary_titles()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/itinerary";
        var titles = new[] {
            "booking ABC123", "confirmation ABC123", "reservation ABC123", "ticket ABC123",
            "Please use booking ABC123", "BOOKING  abc123", "booking ABC-123", "confirmation 12A3",
            "booking-ABC123", "booking_ABC123", "confirmation - ABC123", "confirmation ABCDEF",
            "booking: ABC", "confirmation #ABC", "ticket=ABC", "reservation: ABC123",
            "PNR_ABC123", "Record-locator: ABC123", "record_locator ABC123", "PNR-ABC123"
        };
        var kinds = new[] { "booking-abc123", "confirmation_abc123", "reservation-abc123", "ticket-abc123", "booking-abc-123",
            "pnr_abc123", "record-locator-abc123" };
        foreach (var title in titles)
        {
            var failed = await factory.Send("POST", path, owner, new { title, localDate = "2027-04-02" });
            Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode, title + ": " + await failed.Content.ReadAsStringAsync());
        }
        foreach (var kind in kinds)
        {
            var failed = await factory.Send("POST", path, owner, new { title = "Synthetic", kind, localDate = "2027-04-02" });
            Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode, kind + ": " + await failed.Content.ReadAsStringAsync());
        }
        Assert.AreEqual(0, (await Body(await factory.Send("GET", path, owner))).GetProperty("itinerary").GetArrayLength());

        var created = await factory.Send("POST", path, owner, new { title = "Reservation notes", kind = "booking-notes", localDate = "2027-04-02" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var entry = await Body(created);
        var id = entry.Get("id");
        Assert.AreEqual("Reservation notes", entry.Get("title"));
        Assert.AreEqual("booking-notes", entry.Get("kind"));
        foreach (var title in titles)
        {
            var failed = await factory.Send("PATCH", path + "/" + id, owner, new { title, revision = 1 });
            Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode, title + ": " + await failed.Content.ReadAsStringAsync());
        }
        foreach (var kind in kinds)
        {
            var failed = await factory.Send("PATCH", path + "/" + id, owner, new { kind, revision = 1 });
            Assert.AreEqual(HttpStatusCode.BadRequest, failed.StatusCode, kind + ": " + await failed.Content.ReadAsStringAsync());
        }
        entry = (await Body(await factory.Send("GET", path, owner))).GetProperty("itinerary")[0];
        Assert.AreEqual("Reservation notes", entry.Get("title"));
        Assert.AreEqual("booking-notes", entry.Get("kind"));
        Assert.AreEqual(1, entry.GetProperty("revision").GetInt64());

        long revision = 1;
        foreach (var title in new[] { "Booking details", "Confirmation email", "Ticket pickup", "Booking for dinner", "Reservation at hotel", "Booking FAQ" })
        {
            var changed = await factory.Send("PATCH", path + "/" + id, owner, new { title, revision });
            Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode, title + ": " + await changed.Content.ReadAsStringAsync());
            entry = await Body(changed);
            Assert.AreEqual(title, entry.Get("title"));
            Assert.AreEqual(++revision, entry.GetProperty("revision").GetInt64());
        }
    }

    private static async Task AssertEmptyReadiness(Factory factory, Session owner)
    {
        var response = await factory.Send("GET", $"/api/v1/trips/{owner.Trip}/readiness", owner);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var readiness = await Body(response);
        Assert.AreEqual(owner.Trip, readiness.Get("tripId"));
        Assert.AreEqual("unverified", readiness.Get("entryStatus"));
        Assert.AreEqual("unverified", readiness.Get("entryEligibility"));
        Assert.AreEqual("unverified", readiness.Get("sourceStatus"));
        Assert.AreEqual(JsonValueKind.Null, readiness.GetProperty("entryRequirement").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, readiness.GetProperty("sourceId").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, readiness.GetProperty("sourceUrl").ValueKind);
        Assert.AreEqual(0, readiness.GetProperty("transferBuffers").GetArrayLength());
    }

    [TestMethod]
    public async Task Calendar_preview_is_owner_only_stateless_and_detects_known_duplicate_keys()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var editor = await factory.Member(owner, "editor");
        var viewer = await factory.Member(owner, "viewer");
        var path = $"/api/v1/trips/{owner.Trip}/imports/icalendar/preview";
        const string calendar = "BEGIN:VCALENDAR\nVERSION:2.0\nBEGIN:VEVENT\nUID:synthetic-calendar\nDTSTART;TZID=Asia/Singapore:20270402T093000\nSUMMARY:Synthetic flight\nEND:VEVENT\nEND:VCALENDAR";
        HttpContent Content(string value, string type = "text/calendar") => new StringContent(value, System.Text.Encoding.UTF8, type);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await factory.Send("POST", path, body: Content(calendar))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", path, editor, Content(calendar))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", path, viewer, Content(calendar))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("POST", $"/api/v1/trips/{Guid.NewGuid()}/imports/icalendar/preview", owner, Content(calendar))).StatusCode);
        var first = await factory.Send("POST", path, owner, Content(calendar));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var result = await Body(first);
        Assert.AreEqual("TripItCalendar", result.GetProperty("source").Get("type"));
        var item = result.GetProperty("items")[0];
        var key = item.Get("key");
        Assert.AreEqual("2027-04-02T01:30:00Z", item.GetProperty("time").Get("startsAtUtc"));
        Assert.AreEqual(0, result.GetProperty("duplicates").GetArrayLength());
        var second = await Body(await factory.Send("POST", path + "?knownKey=" + key, owner, Content(calendar)));
        Assert.AreEqual(key, second.GetProperty("knownDuplicates")[0].GetString());
        Assert.AreEqual(key, second.GetProperty("items")[0].Get("key"));
        Assert.AreEqual(0, await factory.Count("trip_imports"));
        var bad = await factory.Send("POST", path, owner, Content("private-sentinel"));
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.IsFalse((await bad.Content.ReadAsStringAsync()).Contains("private-sentinel", StringComparison.Ordinal));
        Assert.AreEqual(HttpStatusCode.UnsupportedMediaType, (await factory.Send("POST", path, owner, Content(calendar, "application/xml"))).StatusCode);
        var knownKeys = Enumerable.Range(0, 999).Select(index => index.ToString("D64", System.Globalization.CultureInfo.InvariantCulture)).Append(key).ToArray();
        var envelope = await factory.Send("POST", path, owner, new { content = calendar, knownKeys });
        Assert.AreEqual(HttpStatusCode.OK, envelope.StatusCode, await envelope.Content.ReadAsStringAsync());
        var envelopeBody = await Body(envelope);
        Assert.AreEqual(key, envelopeBody.GetProperty("knownDuplicates")[0].GetString());
        var notChecked = await Body(await factory.Send("POST", path, owner, Content(calendar)));
        Assert.AreEqual(JsonValueKind.Null, notChecked.GetProperty("knownDuplicates").ValueKind);
        var nullKey = await factory.Send("POST", path, owner, new { content = calendar, knownKeys = new string?[] { null } });
        Assert.AreEqual(HttpStatusCode.BadRequest, nullKey.StatusCode);
        StringAssert.Contains(await nullKey.Content.ReadAsStringAsync(), "invalid_known_keys");
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, (await factory.Send("POST", path, owner, Content(new string(' ', TripItCalendarParser.MaximumBytes + 1)))).StatusCode);
    }

    [TestMethod]
    public async Task Calendar_preview_rejects_invalid_envelopes_and_non_utf8_without_echoing_content()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/imports/icalendar/preview";
        const string calendar = "BEGIN:VCALENDAR\nVERSION:2.0\nBEGIN:VEVENT\nUID:synthetic-calendar\nDTSTART:20270402T093000Z\nEND:VEVENT\nEND:VCALENDAR";
        foreach (var body in new[] { "{", """{"content":null,"knownKeys":[]}""", """{"content":"private-sentinel"}""" })
        {
            var invalid = await factory.Send("POST", path, owner, new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
            var error = await invalid.Content.ReadAsStringAsync();
            StringAssert.Contains(error, body == "{" ? "malformed_calendar" : "invalid_calendar_envelope");
            Assert.IsFalse(error.Contains("private-sentinel", StringComparison.Ordinal));
        }
        var conflict = await factory.Send("POST", path + "?knownKey=synthetic", owner, new { content = calendar, knownKeys = Array.Empty<string>() });
        Assert.AreEqual(HttpStatusCode.BadRequest, conflict.StatusCode);
        StringAssert.Contains(await conflict.Content.ReadAsStringAsync(), "invalid_calendar_envelope");
        var malformed = await factory.Send("POST", path, owner, new ByteArrayContent([0xff, 0xfe]));
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        StringAssert.Contains(await malformed.Content.ReadAsStringAsync(), "malformed_calendar");
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed record Session(string Trip, string SessionId, string UserId, string Token, string Csrf);

    private sealed class Factory(WebApplication app, TestGateway gateway, HttpClient client, TestClock clock) : IAsyncDisposable
    {
        public TestGateway Gateway { get; } = gateway;
        public TestClock Clock { get; } = clock;

        public static async Task<Factory> Start(ICosmosStore? cosmos = null, int stagedRoutes = 0, bool stagedOperationNames = true)
        {
            var sqlite = new TestGateway();
            var clock = new TestClock();
            await Migrate(sqlite);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(cosmos is null ? sqlite : new CosmosGateway(cosmos));
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(clock);
            var app = builder.Build();
            app.UseTravelApi(includeImportReview: false);
            var api = app.MapGroup("/api/v1");
            var staged = new[] { ("/trips/{tripId}/imports/preview", "trip.import.preview"),
                ("/trips/{tripId}/imports/{draftId}/confirm", "trip.import.confirm"),
                ("/trips/{tripId}/imports/{draftId}/commit", "trip.import.commit") };
            foreach (var (path, operation) in staged.Take(stagedRoutes))
                api.MapPost(path, () => Results.Ok()).WithMetadata(new OperationName(stagedOperationNames ? operation : "different.operation"));
            await app.StartAsync();
            return new Factory(app, sqlite, app.GetTestClient(), clock);
        }

        public Task Migrate() => Migrate(Gateway);

        private static async Task Migrate(TestGateway gateway)
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "migrations", "0002_m02.sql"));
            foreach (var statement in Regex.Split(sql, @";(?=\r?\n(?:CREATE|INSERT|--))"))
                await gateway.Query(statement, [], default);
        }

        public async Task<int> Count(string table) =>
            (int)(await Gateway.Query($"SELECT COUNT(*) AS count FROM {table}", [], default)).First!.Value.Number("count");

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic owner", tripTitle = "Synthetic trip", tripSlug = "synthetic" }, secret: Secret);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Auth(response);
        }

        public async Task<Session> Member(Session owner, string role)
        {
            var invite = await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role });
            Assert.AreEqual(HttpStatusCode.Created, invite.StatusCode);
            var inviteBody = await Body(invite);
            var redeem = await Send("POST", "/api/v1/auth/accept-invite", body: new { token = inviteBody.Get("token"), displayName = "Synthetic " + role });
            Assert.AreEqual(HttpStatusCode.OK, redeem.StatusCode, await redeem.Content.ReadAsStringAsync());
            return await Auth(redeem);
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null,
            string origin = Origin, bool csrf = true, string? secret = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = body as HttpContent ?? JsonContent.Create(body);
            if (origin.Length != 0) request.Headers.Add("Origin", origin);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                if (csrf) request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
            return await client.SendAsync(request);
        }

        private static async Task<Session> Auth(HttpResponseMessage response)
        {
            var body = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.Get("tripId"), body.Get("sessionId"), body.Get("userId"), cookie.Split(';')[0].Split('=', 2)[1], body.Get("csrfToken"));
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
            Gateway.Dispose();
        }
    }
}
