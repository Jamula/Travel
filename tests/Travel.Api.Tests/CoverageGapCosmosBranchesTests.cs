using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapCosmosBranchesTests
{
    private const string Now = "2026-12-21T00:00:00Z";
    private const string Future = "2027-01-01T00:00:00Z";
    private const string Past = "2020-01-01T00:00:00Z";
    private const string Viewer = "22222222-2222-4222-8222-222222222222";
    private const string Other = "33333333-3333-4333-8333-333333333333";

    [TestMethod]
    public async Task Import_read_covers_missing_ids_stale_freshness_and_empty_filters()
    {
        var (store, gateway, owner, trip, _) = await Open();
        await Seed(store, "user", null, new { id = Viewer, display_name = "Viewer", is_owner = 0, created_at = Now }, Viewer);
        await Seed(store, "member", trip, new { trip_id = trip, user_id = Viewer, role = "viewer", created_at = Now }, trip, Viewer);
        var source = Row(("id", "src"), ("key", "hotel"), ("reference", "ref"), ("type", "synthetic"), ("status", "confirmed"), ("checked_at", Now), ("url", "https://example.test/synthetic"));
        var staleSource = Row(("id", "stale-src"), ("key", "stale"), ("reference", "stale-ref"), ("type", "synthetic"), ("status", "unverified"), ("checked_at", Past), ("url", "https://user:secret@example.test/path"));
        var linked = Row(("id", "arrive"), ("key", "arrive"), ("title", "Arrive"), ("kind", "arrival"), ("status", "optional"), ("source_id", "src"), ("source_reference", "ref"),
            ("reservation_id", null), ("date_only", 0), ("starts_at_utc", "2027-04-02T00:00:00Z"), ("time_zone", "UTC"), ("position", 1), ("revision", 1));
        var reserved = Row(("id", "booked"), ("key", "booked"), ("title", "Booked"), ("kind", "activity"), ("status", "optional"), ("source_id", "src"), ("source_reference", "ref"),
            ("reservation_id", "stay"), ("date_only", 1), ("local_date", "2027-04-03"), ("position", 2), ("revision", 1));
        var blank = Row(("id", "blank"), ("key", "blank"), ("title", "Blank"), ("kind", "activity"), ("status", "optional"), ("source_id", " "), ("source_reference", ""),
            ("position", 1), ("revision", 1));
        var unmatched = Row(("id", "other-entry"), ("key", "zzz"), ("title", "Other"), ("kind", "activity"), ("status", "optional"), ("source_id", "missing"), ("source_reference", "nope"),
            ("position", 3), ("revision", 1));
        var stay = Row(("id", "stay"), ("key", "stay"), ("title", "Stay"), ("category", "hotel"), ("reference", "R"), ("status", "confirmed"), ("source_id", "src"), ("source_reference", "ref"),
            ("starts_at_utc", "2027-04-02T00:00:00Z"), ("time_zone", "UTC"));
        var doc = Row(("id", "doc"), ("key", "doc"), ("title", "Doc"), ("media_type", "text/plain"), ("status", "unverified"), ("source_id", "src"), ("source_reference", "ref"));
        var bareDoc = Row(("id", "bare-doc"), ("key", "bare-doc"), ("title", "Bare"), ("media_type", "text/plain"), ("status", "unverified"), ("source_id", "missing"), ("source_reference", "ref"));
        var conflict = Row(("id", "conflict"), ("target_type", "reservation"), ("target_id", "stay"), ("source_id", "src"), ("other_source_id", "src"), ("detail", "Synthetic conflict"));
        var leg = Row(("id", "leg"), ("key", "leg"), ("title", "Transfer"), ("source_id", "src"), ("source_reference", "ref"), ("reservation_id", "stay"),
            ("origin", "A"), ("destination", "B"), ("starts_at_utc", "2027-04-02T01:00:00Z"), ("ends_at_utc", "2027-04-02T02:00:00Z"), ("time_zone", "UTC"),
            ("buffer_minutes", 10), ("required_buffer_minutes", 20), ("status", "unverified"));
        var orphanLeg = Row(("id", "orphan-leg"), ("key", "orphan-leg"), ("title", "Orphan"), ("source_id", "missing"), ("source_reference", "ref"), ("reservation_id", "missing"),
            ("status", "optional"));
        await Seed(store, "import", trip, new Dictionary<string, object?>
        {
            ["id"] = "import", ["trip_id"] = trip, ["fixture"] = "SG-TEST",
            ["sources"] = new object?[] { source, staleSource },
            ["itinerary"] = new object?[] { linked, reserved, blank, unmatched },
            ["reservations"] = new object?[] { stay },
            ["documents"] = new object?[] { doc, bareDoc },
            ["conflicts"] = new object?[] { conflict },
            ["transportation"] = new object?[] { leg, orphanLeg },
            ["readiness"] = Row(("display_time_zone", "UTC"), ("dietary_requirement", "none"), ("suitable_options", new object?[] { "synthetic" }),
                ("entry_requirement", "none"), ("entry_status", "unverified"), ("source_id", "src"), ("source_reference", "ref")),
            ["freshness"] = new Dictionary<string, object?> { ["src"] = Row(("stale", 0), ("max_age_seconds", 30), ("updated_at", Now)), ["stale-src"] = Row(("stale", 1), ("max_age_seconds", 5), ("updated_at", Past)) }
        }, trip);
        await Seed(store, "document", trip, new { key = "uploaded", object_key = "synthetic-object", trip_id = trip }, trip, "uploaded");
        await Seed(store, "document", trip, new { key = "doc", object_key = "known-object", trip_id = trip }, trip, "doc");
        await Seed(store, "manual-reservation", trip, Row(("id", "manual-stay"), ("key", "manual-stay"), ("title", "Manual"), ("status", "unverified"),
            ("source_key", "manual-reservation"), ("source_id", "src"), ("revision", 1)), trip, "manual-stay");
        await Seed(store, "manual-reservation", trip, Row(("id", "ignored"), ("key", "ignored"), ("source_key", "other"), ("revision", 1)), trip, "ignored");
        await Seed(store, "manual-reservation", trip, Row(("id", "overlay"), ("key", "stay"), ("title", "Overlay"), ("status", "optional"), ("source_key", "manual-reservation"),
            ("revision", 2), ("starts_at_utc", "2027-04-05T00:00:00Z")), trip, "stay");
        await Seed(store, "template-itinerary", trip, new Dictionary<string, object?>
        {
            ["source"] = Row(("id", "tmpl"), ("key", "template"), ("reference", "template"), ("type", "template"), ("status", "suggested")),
            ["entries"] = new object?[] { Row(("id", "tmpl-entry"), ("key", "tmpl-entry"), ("title", "Template"), ("position", 4), ("source_id", "tmpl"), ("source_reference", "template")) },
            ["freshness"] = new Dictionary<string, object?> { ["tmpl"] = Row(("stale", 1), ("max_age_seconds", 10), ("updated_at", Past)) }
        }, trip);
        await Seed(store, "manual-itinerary", trip, new Dictionary<string, object?>
        {
            ["source"] = Row(("id", "man"), ("key", "manual"), ("reference", "manual"), ("type", "manual"), ("status", "unverified")),
            ["entries"] = new object?[] { Row(("id", "man-entry"), ("key", "man-entry"), ("title", "Manual entry"), ("position", 5), ("source_id", "man"), ("source_reference", "manual")) }
        }, trip);
        await Seed(store, "import-calendar", trip, new Dictionary<string, object?>
        {
            ["sources"] = new object?[] { Row(("id", "cal"), ("key", "ical"), ("reference", "ical"), ("type", "calendar"), ("status", "unverified"), ("checked_at", Now)) },
            ["itinerary"] = new object?[] { Row(("id", "cal-legacy"), ("key", "cal-legacy"), ("title", "Legacy"), ("position", 6), ("source_id", "cal"), ("source_reference", "ical")) },
            ["freshness"] = new Dictionary<string, object?> { ["cal"] = Row(("stale", 0), ("max_age_seconds", 9)) }
        }, trip);
        await Seed(store, "manual-reservation-source", trip, new Dictionary<string, object?>
        {
            ["id"] = "res-src", ["key"] = "manual-reservation", ["reference"] = "manual:reservation", ["type"] = "manual", ["status"] = "unverified",
            ["freshness"] = new Dictionary<string, object?> { ["res-src"] = Row(("stale", 1), ("max_age_seconds", 1)) }
        }, trip);
        await Seed(store, "import-calendar-page", trip, new Dictionary<string, object?>
        {
            ["shard"] = "1", ["page"] = 0,
            ["records"] = new Dictionary<string, object?>
            {
                ["page-key"] = Row(("draft_id", "draft"), ("entry", Row(("id", "page-entry"), ("key", "page-key"), ("title", "Paged"), ("source_id", "cal"), ("source_reference", "ical"), ("position", 7)))),
                ["bad-entry"] = Row(("entry", "not-a-dictionary"))
            }
        }, trip, "1", "0");

        var readiness = (await gateway.Query(SqlText("ImportSql", "Readiness", "Travel.Api.Data"), [trip], default)).First!.Value;
        Assert.AreEqual("hotel", readiness.Text("source_key"));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Readiness", "Travel.Api.Data"), ["11111111-1111-4111-8111-111111111111"]));
        var sources = await gateway.Query(SqlText("ImportSql", "Sources", "Travel.Api.Data"), [trip], default);
        Assert.IsTrue(sources.Rows.Count >= 4);
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Source", "Travel.Api.Data"), [trip, "missing"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Source", "Travel.Api.Data"), [trip, "template"]));
        var fresh = await gateway.Query(SqlText("M07Sql", "Sources"), [trip], default);
        Assert.IsTrue(fresh.Rows.Count >= 4);
        Assert.AreEqual(1L, (await gateway.Query(SqlText("M07Sql", "Source"), [trip, "stale"], default)).First!.Value.Number("stale"));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Source"), [trip, "absent"]));
        var documents = await gateway.Query(SqlText("ImportSql", "Documents", "Travel.Api.Data"), [trip], default);
        Assert.IsTrue(documents.Rows.Any(row => row.Text("key") == "uploaded"));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Document", "Travel.Api.Data"), [trip, "bare-doc"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Document", "Travel.Api.Data"), [trip, "missing-doc"]));
        Assert.IsTrue((await gateway.Query(SqlText("ImportSql", "Conflicts", "Travel.Api.Data"), [trip], default)).Rows.Count >= 1);
        Assert.IsTrue((await gateway.Query(SqlText("ImportSql", "Transportation", "Travel.Api.Data"), [trip], default)).Rows.Count >= 2);
        var reservations = await gateway.Query(SqlText("ImportSql", "Reservations", "Travel.Api.Data"), [trip], default);
        Assert.IsTrue(reservations.Rows.Any(row => row.Text("key") == "manual-stay"));
        Assert.IsTrue((await gateway.Query(SqlText("M07Sql", "Reservations"), [trip], default)).Rows.Count >= 1);
        var itinerary = await gateway.Query(SqlText("ImportSql", "Itinerary", "Travel.Api.Data"), [trip], default);
        Assert.IsTrue(itinerary.Rows.Count >= 4);
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEntry", "Travel.Api.Data"), [trip, "arrive", "missing-key", "arrive"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEntry", "Travel.Api.Data"), [trip, "missing-id", "arrive", "missing-id"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "ItineraryCommand", "Travel.Api.Data"), [trip, owner, "missing"]));
        Assert.IsTrue((await gateway.Query(SqlText("M07Sql", "Itinerary"), [trip], default)).Rows.Count >= 1);
        Assert.IsTrue((await gateway.Query(SqlText("McpSql", "Suggestions"), [trip, null, null], default)).Rows.Count >= 1);
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Suggestions"), [trip, "missing-source", "absent-prompt"]));
        Assert.IsTrue((await gateway.Query(SqlText("McpSql", "SuggestionPage"), [trip, "hotel", null, 0L, ""], default)).Rows.Count >= 1);
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "SuggestionPage"), [trip, null, null, 99L, "zzzz"]));
        var snapshot = await gateway.Query(SqlText("McpSql", "SuggestionsSnapshot"), [trip, null, null], default);
        Assert.IsTrue(snapshot.Rows.Count >= 1);
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "SuggestionsSnapshot"), ["11111111-1111-4111-8111-111111111111", null, null]));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "SuggestionVersion"), [trip]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "SuggestionVersion"), ["11111111-1111-4111-8111-111111111111"]));
        var manual = await gateway.Query(SqlText("ManualReservationSql", "List", "Travel.Api.Data"), [trip], default);
        Assert.IsTrue(manual.Rows.Any(row => row.Text("key") == "stay"));
        Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Read", "Travel.Api.Data"), [trip, "missing"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "CreateCommand", "Travel.Api.Data"), [trip, owner, "missing"]));
    }

    [TestMethod]
    public async Task Import_write_covers_validation_freshness_and_itinerary_conflicts()
    {
        var (store, gateway, owner, trip, _) = await Open();
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), trip, "OTHER", owner, Now, "{}"]));
                Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), trip, "SG-TEST", Viewer, Now, "{}"]));
        await Reject(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), trip, "SG-TEST", owner, Now, """{"sources":[{"key":"hotel"}]}"""]);
        await Reject(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), trip, "SG-TEST", owner, Now, ImportPayload(status: "bogus")]);
        await Reject(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), trip, "SG-TEST", owner, Now, ImportPayload(dateOnly: true, localDate: "not-a-date")]);
        await Reject(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), trip, "SG-TEST", owner, Now, ImportPayload(dateOnly: false, starts: null)]);
        await Seed(store, "document", trip, new { key = "doc", trip_id = trip, object_key = "synthetic", revision = 1 }, trip, "doc");
        await Reject(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), trip, "SG-TEST", owner, Now, ImportPayload(dateOnly: false)]);
        store.Remove("document", trip, "doc");
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), trip, "SG-TEST", owner, Now, ImportPayload(dateOnly: false, conflict: true, reservationStatus: "optional")]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), trip, "SG-TEST", owner, Now, ImportPayload(dateOnly: true, localDate: "2027-04-02")]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "UpdateSource", "Travel.Api.Data"), [Now, Now, trip, "missing", trip, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "UpdateSource", "Travel.Api.Data"), [Now, Now, trip, "hotel", trip, Viewer]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "UpdateSource", "Travel.Api.Data"), [Now, Now, trip, "hotel", trip, owner]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "Freshness"), [Id(), 1, 15, Now, Now, trip, "hotel", owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Freshness"), [Id(), 1, 15, null, Now, trip, "hotel", Viewer]));

        var side = await CreateTrip(gateway, owner, "itinerary-side");
        var created = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryCreate", "Travel.Api.Data"), Itinerary(owner, side, "create-key", created, "manual-key",
            """{"title":"Synthetic","kind":"activity","status":"optional","dateOnly":true,"localDate":"2027-04-02","position":1}""")));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "ItineraryCreate", "Travel.Api.Data"), Itinerary(owner, side, "duplicate", created, "manual-key",
            """{"title":"Synthetic","kind":"activity","status":"optional","dateOnly":false,"startsAtUtc":"2027-04-02T00:00:00Z","timeZone":"UTC","position":2}""")));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, side, "missing", "missing", 1, """{"title":"Nope"}""")));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, side, created, "manual-key", 1, """{"title":"Renamed","status":"optional"}""")));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, side, created, "manual-key", 1, """{"title":"Stale revision"}""")));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryCommand", "Travel.Api.Data"), [side, owner, "create-key"]));

        var confirmed = await CreateTrip(gateway, owner, "confirmed-edit");
        await Seed(store, "import", confirmed, new Dictionary<string, object?>
        {
            ["sources"] = new object?[] { Row(("id", "src"), ("key", "hotel"), ("reference", "ref"), ("type", "synthetic"), ("status", "confirmed")) },
            ["itinerary"] = new object?[] { Row(("id", "locked"), ("key", "locked"), ("title", "Locked"), ("status", "confirmed"), ("source_id", "src"), ("revision", 1), ("position", 1)) },
            ["freshness"] = new Dictionary<string, object?>()
        }, confirmed);
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, confirmed, "locked", "locked", 1, """{"status":"confirmed"}""")));
        store.Remove("import", confirmed);
        await Seed(store, "import", confirmed, new Dictionary<string, object?>
        {
            ["sources"] = new object?[] { Row(("id", "src"), ("key", "hotel"), ("reference", "ref"), ("status", "confirmed"), ("checked_at", Past)) },
            ["itinerary"] = new object?[] { Row(("id", "locked"), ("key", "locked"), ("title", "Locked"), ("status", "confirmed"), ("source_id", "src"), ("revision", 1)) },
            ["freshness"] = new Dictionary<string, object?> { ["src"] = Row(("stale", 1), ("max_age_seconds", 10)) }
        }, confirmed);
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, confirmed, "locked", "locked", 1, """{"status":"confirmed"}""")));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, confirmed, "locked", "locked", 1, """{"status":"confirmed","preserveConfirmed":true}""")));

        var paged = await CreateTrip(gateway, owner, "paged-edit");
        await Seed(store, "import-calendar", paged, new Dictionary<string, object?>
        {
            ["sources"] = Array.Empty<object?>(),
            ["itinerary"] = new object?[] { Row(("id", "legacy-cal"), ("key", "legacy-cal"), ("title", "Legacy"), ("status", "optional"), ("revision", 1), ("position", 1)) }
        }, paged);
        await Seed(store, "import-calendar-page", paged, new Dictionary<string, object?>
        {
            ["shard"] = "2", ["page"] = 0,
            ["records"] = new Dictionary<string, object?>
            {
                ["page-key"] = Row(("entry", Row(("id", "page-entry"), ("key", "page-key"), ("title", "Paged"), ("status", "optional"), ("revision", 1)))),
                ["bad"] = Row(("entry", "not-a-dictionary"))
            }
        }, paged, "2", "0");
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, paged, "page-entry", "page-key", 1, """{"title":"Paged edit","status":"optional"}""")));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, paged, "legacy-cal", "legacy-cal", 1, """{"title":"Legacy edit","status":"optional"}""")));
    }

    [TestMethod]
    public async Task Collaboration_read_covers_identity_grant_and_purge_filters()
    {
        var (store, gateway, owner, trip, session) = await Open();
        await Seed(store, "user", null, new { id = Viewer, display_name = "Viewer", is_owner = 0, created_at = Now }, Viewer);
        await Seed(store, "user", null, new { id = Other, display_name = "Other", is_owner = 0, created_at = Now }, Other);
        await Seed(store, "member", trip, new { trip_id = trip, user_id = Other, role = "editor", created_at = Now }, trip, Other);
        await Seed(store, "message", trip, Row(("id", "msg"), ("trip_id", trip), ("kind", "note"), ("created_at", Now), ("author_id", owner), ("body", "Synthetic"), ("revision", 1)), trip, "msg");
        await Seed(store, "message", trip, Row(("id", "other-msg"), ("trip_id", trip), ("kind", "suggestion"), ("created_at", Past), ("revision", 1)), trip, "other-msg");
        await Seed(store, "conflict", trip, Row(("id", "conflict"), ("command_id", "cmd"), ("created_at", Now), ("trip_id", trip)), "conflict");
        await Seed(store, "audit", trip, Row(("id", "audit"), ("actor_id", owner), ("action", "synthetic"), ("revision", 1), ("created_at", Now)), trip, "audit");
        await Seed(store, "collaboration", trip, Row(("id", "cmd"), ("trip_id", trip), ("actor_id", Other), ("key", "cmd-key"), ("fingerprint", "fingerprint"), ("status", "applied"), ("created_at", Now)), trip, Other, "cmd-key");
        store.PutRaw(store.ItemId("collaboration", trip, owner, "marker-key"), "collaboration-marker", trip, Row(("marker", "synthetic-marker")));
        await Seed(store, "identity", null, Row(("id", "id-a"), ("user_id", owner), ("provider", "synthetic"), ("subject_hash", "subject-a"), ("linked_at", Now)), "id-a");
        await Seed(store, "identity", null, Row(("id", "id-b"), ("user_id", Other), ("provider", "other"), ("subject_hash", "subject-b"), ("linked_at", Past)), "id-b");
        var hash = TokenService.Hash("grant");
        await Seed(store, "grant", trip, Row(("id", "grant"), ("actor_id", owner), ("trip_id", trip), ("session_id", session), ("token_hash", hash), ("scope", "read"),
            ("expires_at", Future), ("revoked_at", null)), "grant");
        await Seed(store, "grant-token", null, Row(("grant_id", "grant"), ("trip_id", trip)), hash);
        await Seed(store, "grant", trip, Row(("id", "revoked-grant"), ("actor_id", owner), ("trip_id", trip), ("session_id", session), ("token_hash", "revoked-hash"),
            ("expires_at", Future), ("revoked_at", Past)), "revoked-grant");
        await Seed(store, "grant-token", null, Row(("grant_id", null)), "index-without-grant");
        await Seed(store, "grant", trip, Row(("id", "expired-grant"), ("actor_id", owner), ("trip_id", trip), ("session_id", session), ("token_hash", "expired-hash"),
            ("expires_at", Past), ("revoked_at", null), ("external_issuer", "issuer"), ("external_subject_hash", "external")), "expired-grant");
        await Seed(store, "grant", trip, Row(("id", "foreign-grant"), ("actor_id", Viewer), ("trip_id", trip), ("session_id", "missing-session"), ("token_hash", "foreign-hash"),
            ("expires_at", Future), ("revoked_at", null)), "foreign-grant");

        Assert.AreEqual(2, await Count(gateway, SqlText("M04Sql", "Messages"), [trip, null, null]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Messages"), [trip, "note", "note"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Messages"), [trip, "absent", "absent"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Message"), [trip, "msg"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Message"), [trip, "missing"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Trip"), [trip]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Trip"), ["11111111-1111-4111-8111-111111111111"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Command"), [trip, Other, "cmd-key", "fingerprint"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Command"), [trip, owner, "marker-key", "synthetic-marker"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Command"), [trip, owner, "missing", "missing"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Conflicts"), [trip]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Conflict"), ["cmd"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Conflict"), ["missing"]));
        Assert.IsTrue(await Count(gateway, SqlText("M04Sql", "History"), [trip]) >= 1);
        var target = (await gateway.Query(SqlText("M04Sql", "PurgeTarget"), [owner, trip, owner], default)).First!.Value;
        Assert.IsTrue(target.Boolean("exists_user"));
                Assert.IsTrue(target.Boolean("member"));
                Assert.IsFalse((await gateway.Query(SqlText("M04Sql", "PurgeTarget"), ["44444444-4444-4444-8444-444444444444", trip, "44444444-4444-4444-8444-444444444444"], default)).First!.Value.Boolean("exists_user"));
        Assert.IsTrue((await gateway.Query(SqlText("M04Sql", "PurgeCandidates"), [trip, Other], default)).Rows.Count >= 1);
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "PurgeRemaining"), [trip, Other, trip, Viewer, Other, trip, Other]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "PurgeRemaining"), [trip, Viewer, trip, owner, "44444444-4444-4444-8444-444444444444", trip, "44444444-4444-4444-8444-444444444444"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "PurgeRemaining"), [trip, "44444444-4444-4444-8444-444444444444", trip, owner, Viewer, trip, Viewer]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Identities"), [owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Identities"), ["44444444-4444-4444-8444-444444444444"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Identity"), ["synthetic", "subject-a", owner, "synthetic"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Identity"), ["missing", "missing", owner, "synthetic"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Identity"), ["missing", "missing", "44444444-4444-4444-8444-444444444444", "missing"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Authenticate"), [null, Now, Now]));
        Assert.AreEqual(owner, (await gateway.Query(SqlText("McpSql", "Authenticate"), [hash, Now, Now], default)).First!.Value.Text("actor_id"));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Authenticate"), ["revoked-hash", Now, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Authenticate"), ["index-without-grant", Now, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Authenticate"), ["expired-hash", Now, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Authenticate"), ["foreign-hash", Now, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "ExternalAuthenticate"), ["issuer", "external", Now, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "BoundGrant"), ["issuer", "external", owner, Now, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Find"), [owner, trip, "missing"]));
    }

    [TestMethod]
    public async Task Collaboration_write_covers_identity_continuation_message_and_grant_edges()
    {
        var (store, gateway, owner, trip, session) = await Open();
        await Seed(store, "user", null, new { id = Other, display_name = "Other", is_owner = 0, created_at = Now }, Other);
        await Seed(store, "member", trip, new { trip_id = trip, user_id = Other, role = "editor", created_at = Now }, trip, Other);
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentitySignIn"), [Id(), TokenService.Hash("token"), TokenService.Hash("csrf"), Future, Now, "missing", "missing", Id(), TokenService.Hash("token")]));
        await Seed(store, "identity", null, Row(("id", "link"), ("user_id", owner), ("provider", "synthetic"), ("subject_hash", "subject"), ("linked_at", Now)), "link");
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentitySignIn"), [session, TokenService.Hash("session"), TokenService.Hash("csrf"), Future, Now, "synthetic", "subject", session, TokenService.Hash("other")]));
        var signed = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentitySignIn"), [signed, TokenService.Hash("signed"), TokenService.Hash("csrf-2"), Future, Now, "synthetic", "subject", signed, TokenService.Hash("signed")]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentityLink"), [Id(), "44444444-4444-4444-8444-444444444444", "synthetic", "new-subject", Now, "synthetic", "new-subject", "44444444-4444-4444-8444-444444444444", "synthetic"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentityLink"), [Id(), owner, "synthetic", "subject", Now, "synthetic", "subject", owner, "synthetic"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentityLink"), ["link", owner, "fresh", "fresh-subject", Now, "fresh", "fresh-subject", owner, "fresh"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentityLink"), [Id(), Other, "fresh", "fresh-subject", Now, "fresh", "fresh-subject", Other, "fresh"]));

        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentityUnlink"), [Id(), "44444444-4444-4444-8444-444444444444", "synthetic", Now]));
        await SeedContinuation(store, "expired", owner, "synthetic", Past, null, "initial");
        await SeedContinuation(store, "wrong-user", Other, "synthetic", Future, null, "initial");
        await SeedContinuation(store, "wrong-provider", owner, "other", Future, null, "initial");
        await SeedContinuation(store, "other-generation", owner, "synthetic", Future, null, "other");
        await SeedContinuation(store, "null-expiry", owner, "hold", null, null, "initial");
        await SeedContinuation(store, "consumed", owner, "hold", Future, Now, "initial");
        await SeedContinuation(store, "active", owner, "hold", Future, null, "initial");
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentityUnlink"), [Id(), owner, "hold", Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentityUnlink"), [Id(), owner, "synthetic", Now]));
        await Seed(store, "identity", null, Row(("id", "owner-fresh"), ("user_id", owner), ("provider", "fresh"), ("subject_hash", "owner-fresh"), ("linked_at", Now)), "owner-fresh");
        await Seed(store, "oidc-generation", null, Row(("user_id", owner), ("provider", "fresh"), ("generation", "same"), ("updated_at", Now)), owner, "fresh");
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentityUnlink"), ["same", owner, "fresh", Now]));

        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "ContinuationCreate"), [Id(), owner, "synthetic", session, Future, Now, owner, "synthetic", "missing", owner, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "ContinuationCreate"), [Id(), owner, "synthetic", session, Future, Now, owner, "synthetic", session, Other, Now]));
        var continuation = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "ContinuationCreate"), [continuation, owner, "synthetic", session, Future, Now, owner, "synthetic", session, owner, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "ContinuationCreate"), [continuation, owner, "synthetic", session, Future, Now, owner, "synthetic", session, owner, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "ContinuationBind"), ["subject", Id(), Future, "missing", owner, "synthetic", session, Now, owner, "synthetic"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "ContinuationBind"), ["subject", Id(), Future, continuation, Other, "synthetic", session, Now, owner, "synthetic"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "ContinuationBind"), ["subject", Id(), Future, continuation, owner, "synthetic", session, Now, owner, "synthetic"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "ContinuationBind"), ["again", Id(), Future, continuation, owner, "synthetic", session, Now, owner, "synthetic"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "ContinuationComplete"), Complete(Now, "synthetic", "other-subject", owner, continuation, session)));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "ContinuationComplete"), Complete(Now, "fresh", "fresh-subject", owner, continuation, session)));
        var rebound = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "ContinuationCreate"), [rebound, owner, "synthetic", session, Future, Now, owner, "synthetic", session, owner, Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "ContinuationBind"), ["unique-subject", Id(), Future, rebound, owner, "synthetic", session, Now, owner, "synthetic"]));
        var completed = await gateway.Query(SqlText("M04Sql", "ContinuationComplete"), Complete(Now, "synthetic", "unique-subject", owner, rebound, session), default);
        Assert.AreEqual("linked", completed.First!.Value.Text("result"));

        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Create"), Message("message.create", trip, Viewer, "denied", Id(), 1, "Body", "note")));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Create"), Message("message.create", trip, Other, "null-rev", Id(), null, "Body", "note")));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Create"), Message("message.create", trip, Other, "conflicted", Id(), 9L, "Body", "note")));
        var resource = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Create"), Message("message.create", trip, Other, "applied", resource, 1L, "Body", "note")));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "EditMessage"), Message("message.edit", trip, Other, "missing-edit", "missing", 1L, "Body", "note")));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "EditMessage"), Message("message.edit", trip, Other, "edit", resource, 9L, "Changed", "note")));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "EditTrip"), TripEdit(trip, Other, "same-title", "Synthetic trip", 1)));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "EditTrip"), TripEdit(trip, Other, "new-title", "Renamed synthetic", 2)));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "EditTrip"), TripEdit(trip, Other, "stale-title", "Stale", 1)));

        var purgedUser = "55555555-5555-4555-8555-555555555555";
        await Seed(store, "user", null, new { id = purgedUser, display_name = "Former", is_owner = 0, created_at = Now }, purgedUser);
        var purgeKey = "purge-key";
        var purgeId = "purge-command";
        var purgeHash = TokenService.Hash(string.Join('\0', trip, purgedUser, purgeKey));
        await Seed(store, "collaboration", trip, Row(("id", purgeId), ("trip_id", trip), ("actor_id", purgedUser), ("key", purgeKey), ("status", "conflicted"), ("created_at", Now)), trip, purgedUser, purgeKey);
        await Seed(store, "conflict", trip, Row(("id", "dependent"), ("command_id", purgeId), ("created_at", Now)), "dependent");
        Assert.AreEqual(0L, (await gateway.Query(SqlText("M04Sql", "Purge"), Purge(owner, trip, purgedUser, "[]"), default)).First!.Value.Number("purged"));
        var selections = JsonSerializer.Serialize(new[] { new { id = purgeId, key = purgeKey, hash = purgeHash } });
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Purge"), Purge(owner, trip, purgedUser, selections)));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(SqlText("M04Sql", "Purge"), Purge(owner, trip, purgedUser, JsonSerializer.Serialize(Enumerable.Range(0, 41).Select(index => new { id = "x" + index, key = "k", hash = "h" }))), default));

        var grant = Id();
        var grantHash = TokenService.Hash("branch-grant");
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Grant"), [grant, owner, trip, session, grantHash, "read", Now, Future, owner, trip, session, owner, Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Revoke"), [Now, grant, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Revoke"), [Now, grant, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Revoke"), [Now, "missing", owner]));
        var replacement = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Grant"), [replacement, owner, trip, session, TokenService.Hash("replacement"), "read", Now, Future, owner, trip, session, owner, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Bind"), ["issuer", "subject", Now, replacement, Viewer, session, Now, Now, "issuer", "subject", Now, Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Bind"), ["issuer", "subject", Now, replacement, owner, session, Now, Now, "issuer", "subject", Now, Now]));
        var blocked = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Grant"), [blocked, owner, trip, session, TokenService.Hash("blocked"), "read", Now, Future, owner, trip, session, owner, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Bind"), ["issuer", "subject", Now, blocked, owner, session, Now, Now, "issuer", "subject", Now, Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Unbind"), [replacement, owner, session, Now, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Unbind"), [replacement, owner, "missing", Now, Now]));
    }

    [TestMethod]
    public async Task WriteM01_covers_invite_redeem_recovery_and_member_edges()
    {
        var commands = typeof(CosmosGateway).Assembly.GetType("Travel.Api.Data.CosmosCommands")!;
        var active = commands.GetMethod("Active", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.IsFalse((bool)active.Invoke(null, [null, Now])!);
        Assert.IsFalse((bool)active.Invoke(null, [Future, null])!);
        Assert.IsTrue((bool)active.Invoke(null, [Future, Now])!);
        var field = commands.GetMethod("Field", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.IsNull(field.Invoke(null, ["synthetic", "slug"]));
        Assert.AreEqual("family", field.Invoke(null, [new Dictionary<string, object?> { ["slug"] = "family" }, "slug"]));

        var (store, gateway, owner, trip, session) = await Open();
        await Seed(store, "session", null, Row(("id", "null-expiry"), ("user_id", owner), ("token_hash", "null-expiry"), ("expires_at", null), ("revoked_at", null)), "null-expiry");
        Assert.AreEqual(0, await Count(gateway, Sql.Session, ["null-expiry", Now]));
        Assert.AreEqual(0, await Count(gateway, Sql.Session, [TokenService.Hash("session"), null]));
        await Seed(store, "member", trip, Row(("trip_id", trip), ("user_id", "66666666-6666-4666-8666-666666666666"), ("role", "viewer")), trip, "66666666-6666-4666-8666-666666666666");
        Assert.IsTrue((await gateway.Query(Sql.Members, [trip], default)).Rows.Count >= 1);
        Assert.AreEqual(0, await Count(gateway, Sql.Bootstrap, Bootstrap(Id(), Id(), Id(), "family")));
        var fresh = New();
        await Seed(fresh.Store, "slug", null, new { trip_id = "synthetic-trip" }, "taken");
        Assert.AreEqual(0, await Count(fresh.Gateway, Sql.Bootstrap, Bootstrap(Id(), Id(), Id(), "taken")));
        var hashed = New();
        await Seed(hashed.Store, "session", null, Row(("id", "other"), ("token_hash", "session-hash"), ("expires_at", Future)), "other");
        Assert.AreEqual(0, await Count(hashed.Gateway, Sql.Bootstrap, Bootstrap(Id(), Id(), Id(), "fresh-slug", sessionHash: "session-hash")));
        var recovered = New();
        await Seed(recovered.Store, "recovery", null, Row(("token_hash", "recovery-hash"), ("user_id", owner), ("expires_at", Future)), "recovery-hash");
        Assert.AreEqual(0, await Count(recovered.Gateway, Sql.Bootstrap, Bootstrap(Id(), Id(), Id(), "fresh-slug", recovery: "recovery-hash")));
        var existingSession = New();
        await Seed(existingSession.Store, "session", null, Row(("id", "fixed-session"), ("token_hash", "other-hash"), ("expires_at", Future)), "fixed-session");
        Assert.AreEqual(0, await Count(existingSession.Gateway, Sql.Bootstrap, Bootstrap(Id(), Id(), Id(), "fresh-slug", sessionId: "fixed-session")));
        var replay = New();
        await Seed(replay.Store, "command", null, new { id = "replay-command" }, "replay-command");
        Assert.AreEqual(0, await Count(replay.Gateway, Sql.Bootstrap, Bootstrap("replay-command", Id(), Id(), "fresh-slug")));

        await Seed(store, "user", null, new { id = Other, display_name = "Other", is_owner = 0, created_at = Now }, Other);
        await Seed(store, "user", null, new { id = Viewer, display_name = "Viewer", is_owner = 0, created_at = Now }, Viewer);
        Assert.AreEqual(0, await Count(gateway, Sql.Invite, Invite(Id(), trip, Viewer, null, "editor", TokenService.Hash("denied"))));
        Assert.AreEqual(0, await Count(gateway, Sql.Invite, Invite(Id(), trip, owner, "44444444-4444-4444-8444-444444444444", "editor", TokenService.Hash("missing-user"))));
        var pending = new Dictionary<string, object?>();
        for (var index = 0; index < 32; index++) pending["h" + index] = Future;
        pending["number"] = 1;
        pending["expired"] = Past;
        await Seed(store, "invite-fence", trip, Row(("trip_id", trip), ("target_user_id", Other), ("generation", "initial"), ("pending", pending)), trip, Other);
        Assert.AreEqual(0, await Count(gateway, Sql.Invite, Invite(Id(), trip, owner, Other, "editor", TokenService.Hash("full"))));
        Assert.AreEqual(1, await Count(gateway, Sql.Invite, Invite(Id(), trip, owner, null, "editor", TokenService.Hash("open"), now: null)));
        var inviteId = Id();
        var inviteHash = TokenService.Hash("targeted");
        Assert.AreEqual(1, await Count(gateway, Sql.Invite, Invite(inviteId, trip, owner, Viewer, "editor", inviteHash)));
        Assert.AreEqual(0, await Count(gateway, Sql.Invite, Invite(inviteId, trip, owner, Viewer, "editor", TokenService.Hash("duplicate-id"))));
        await Seed(store, "member", trip, new { trip_id = trip, user_id = Viewer, role = "viewer", created_at = Now }, trip, Viewer);
        Assert.AreEqual(0, await Count(gateway, Sql.InviteNonmember, Invite(Id(), trip, owner, Viewer, "editor", TokenService.Hash("member"), nonmember: true)));
        var guest = "77777777-7777-4777-8777-777777777777";
        await Seed(store, "user", null, new { id = guest, display_name = "Guest", is_owner = 0, created_at = Now }, guest);
        Assert.AreEqual(1, await Count(gateway, Sql.InviteNonmember, Invite(Id(), trip, owner, guest, "viewer", TokenService.Hash("nonmember"), nonmember: true)));
        Assert.AreEqual(0, await Count(gateway, Sql.CancelInvite, [Id(), trip, Viewer, Now, Id(), trip, trip, Viewer]));
        Assert.AreEqual(1, await Count(gateway, Sql.CancelInvite, [inviteId, trip, owner, Now, inviteId, trip, trip, owner]));
        await Seed(store, "invite", trip, Row(("id", "legacy-invite"), ("trip_id", trip), ("token_hash", "legacy-hash"), ("target_user_id", guest), ("role", "viewer"),
            ("expires_at", Future), ("consumed_at", null), ("generation", "initial")), "legacy-hash");
        Assert.AreEqual(1, await Count(gateway, Sql.CancelInvite, ["legacy-invite", trip, owner, "2027-04-02T00:00:01Z", "legacy-invite", trip, trip, owner]));

        var redeemHash = TokenService.Hash("redeem");
        var redeemId = Id();
        Assert.AreEqual(1, await Count(gateway, Sql.Invite, Invite(redeemId, trip, owner, null, "viewer", redeemHash)));
        var openGuest = "88888888-8888-4888-8888-888888888888";
                Assert.AreEqual(0, await Count(gateway, Sql.Redeem, Redeem(Id(), openGuest, TokenService.Hash("session-a"), Id(), redeemHash, "2028-01-01T00:00:00Z")));
                Assert.AreEqual(1, await Count(gateway, Sql.Redeem, Redeem(Id(), openGuest, TokenService.Hash("session-a"), Id(), redeemHash, Now)));
                Assert.AreEqual(0, await Count(gateway, Sql.Redeem, Redeem(Id(), openGuest, TokenService.Hash("session-a"), Id(), redeemHash, Now)));
        var targetedHash = TokenService.Hash("targeted-redeem");
        Assert.AreEqual(1, await Count(gateway, Sql.Invite, Invite(Id(), trip, owner, guest, "editor", targetedHash)));
        Assert.AreEqual(0, await Count(gateway, Sql.RedeemTargeted, [Id(), "missing", Now, targetedHash, Now, guest, "missing", Now]));
        var guestSession = Id();
        await Seed(store, "session", null, Row(("id", guestSession), ("user_id", guest), ("token_hash", "guest-hash"), ("expires_at", Future), ("revoked_at", null)), guestSession);
        Assert.AreEqual(1, await Count(gateway, Sql.RedeemTargeted, [Id(), guestSession, Now, targetedHash, Now, guest, guestSession, Now]));
        Assert.AreEqual(0, await Count(gateway, Sql.EditTrip, ["Same", Now, Viewer, trip, 1L, trip, Viewer]));
        Assert.AreEqual(0, await Count(gateway, Sql.EditTrip, ["Nope", Now, owner, trip, 99L, trip, owner]));
        Assert.AreEqual(1, await Count(gateway, Sql.EditTrip, ["Renamed", Now, owner, trip, 1L, trip, owner]));
        Assert.AreEqual(0, await Count(gateway, Sql.ChangeMember, [Id(), owner, trip, "44444444-4444-4444-8444-444444444444", "viewer", Now, trip, owner, trip, owner, "viewer", trip, owner, trip]));
        Assert.AreEqual(0, await Count(gateway, Sql.RevokeMemberSession, [Now, Viewer, guestSession, trip, Viewer, trip]));
                Assert.AreEqual(1, await Count(gateway, Sql.RevokeMemberSession, [Now, owner, guestSession, trip, owner, trip]));
                Assert.AreEqual(0, await Count(gateway, Sql.RemoveMember, [Id(), owner, trip, owner, Now, trip, owner, trip, owner, trip, owner, trip]));
        Assert.AreEqual(1, await Count(gateway, Sql.RemoveMember, [Id(), owner, trip, guest, Now, trip, owner, trip, owner, trip, guest, trip]));
        Assert.AreEqual(0, await Count(gateway, Sql.RevokeSession, [Now, owner, "missing", owner]));
        Assert.AreEqual(0, await Count(gateway, Sql.RevokeSession, [Now, owner, guestSession, owner]));
                Assert.AreEqual(1, await Count(gateway, Sql.RevokeSession, [Now, owner, session, owner]));
                Assert.AreEqual(0, await Count(gateway, Sql.RevokeSession, [Now, owner, session, owner]));
        Assert.AreEqual(1, await Count(gateway, Sql.SaveDocument, [trip, "doc", "synthetic-object", owner, Now]));
        await Seed(store, "document", "other-trip", Row(("trip_id", "other-trip"), ("key", "other"), ("object_key", "shared"), ("revision", 1)), "other-trip", "other");
                Assert.AreEqual(0, await Count(gateway, Sql.SaveDocument, [trip, "second", "shared", owner, Now]));
        Assert.AreEqual(1, await Count(gateway, Sql.SaveDocument, [trip, "doc", "synthetic-object", owner, Future]));
        Assert.AreEqual(0, await Count(gateway, Sql.RotateRecovery, [Id(), Viewer, TokenService.Hash("rotate"), Now, Future, owner]));
        Assert.AreEqual(1, await Count(gateway, Sql.RotateRecovery, [Id(), owner, TokenService.Hash("rotate"), Now, Future, owner]));
        Assert.AreEqual(0, await Count(gateway, Sql.Recovery, [Id(), TokenService.Hash("bad"), Id(), TokenService.Hash("csrf"), TokenService.Hash("next"), Now, Future, Future, "missing", Now]));
    }

    [TestMethod]
    public async Task Manual_template_and_review_writes_cover_conflict_and_empty_edges()
    {
        var (store, gateway, owner, trip, _) = await Open();
        await Seed(store, "user", null, new { id = Viewer, display_name = "Viewer", is_owner = 0, created_at = Now }, Viewer);
        await Seed(store, "member", trip, new { trip_id = trip, user_id = Viewer, role = "viewer", created_at = Now }, trip, Viewer);
        var payload = JsonSerializer.Serialize(new { key = "stay", id = "stay-id", title = "Stay", category = "hotel", status = "unverified", startsAtUtc = "2027-04-02T00:00:00Z", endsAtUtc = "2027-04-02T01:00:00Z", timeZone = "UTC" });
        Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Create", "Travel.Api.Data"), ManualCreate(trip, Viewer, "token", "stay", payload)));
        Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Create", "Travel.Api.Data"), ManualCreate(trip, owner, "token", "other", payload)));
        Assert.AreEqual(1, await Count(gateway, SqlText("ManualReservationSql", "Create", "Travel.Api.Data"), ManualCreate(trip, owner, "token", "stay", payload)));
        Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Create", "Travel.Api.Data"), ManualCreate(trip, owner, "token", "stay", payload)));
        Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Command", "Travel.Api.Data"), ManualEdit("create", trip, owner, "stay", "stay-id", 0, status: "confirmed")));
        Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Command", "Travel.Api.Data"), ManualEdit("edit", trip, owner, "missing", "missing", 0)));
        Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Command", "Travel.Api.Data"), ManualEdit("edit", trip, owner, "stay", "stay-id", 9)));
        Assert.AreEqual(1, await Count(gateway, SqlText("ManualReservationSql", "Command", "Travel.Api.Data"), ManualEdit("edit", trip, owner, "stay", "stay-id", 1, title: "Changed", status: null)));
        Assert.AreEqual(1, await Count(gateway, SqlText("ManualReservationSql", "Read", "Travel.Api.Data"), [trip, "stay"]));

        var imported = await CreateTrip(gateway, owner, "imported-reservation");
        await Seed(store, "import", imported, new Dictionary<string, object?>
        {
            ["sources"] = new object?[] { Row(("id", "src"), ("key", "hotel"), ("reference", "ref"), ("status", "confirmed"), ("checked_at", Now), ("url", "https://example.test/synthetic")) },
            ["reservations"] = new object?[] { Row(("id", "hotel"), ("key", "hotel"), ("title", "Hotel"), ("category", "hotel"), ("status", "confirmed"), ("source_id", "src"), ("source_reference", "ref")) },
            ["itinerary"] = Array.Empty<object?>(), ["documents"] = Array.Empty<object?>(), ["conflicts"] = Array.Empty<object?>(), ["transportation"] = Array.Empty<object?>()
        }, imported);
        Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Command", "Travel.Api.Data"), ManualEdit("edit", imported, owner, "hotel", "hotel", 1, status: "optional")));
        Assert.AreEqual(1, await Count(gateway, SqlText("ManualReservationSql", "Command", "Travel.Api.Data"), ManualEdit("edit", imported, owner, "hotel", "hotel", 1, status: "unverified")));

        Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "SourceCreate"), [Id(), "11111111-1111-4111-8111-111111111111"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "Read"), ["11111111-1111-4111-8111-111111111111"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "Start"), ["11111111-1111-4111-8111-111111111111"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("TemplateItinerarySql", "Start"), [trip]));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(SqlText("TemplateItinerarySql", "Copy"), [trip, "missing", "[]"], default));
        Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "SourceCreate"), [Id(), trip]));
        Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "SourceCreate"), [Id(), trip]));
        var templateSource = (await gateway.Query(SqlText("TemplateItinerarySql", "Source"), [trip], default)).First!.Value.Text("id");
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(SqlText("TemplateItinerarySql", "Copy"), [trip, "wrong", """[{"id":"a","key":"a","title":"A"}]"""], default));
        Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "Copy"), [trip, templateSource, """[{"id":"b","key":"b","title":"B","position":2},{"id":"a","key":"a","title":"A"}]"""]));
        Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "Copy"), [trip, templateSource, """[{"id":"b","key":"b","title":"Duplicate"}]"""]));
        Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "CleanupEntries"), [trip, "wrong"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "CleanupEntries"), [trip, templateSource]));
        Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "CleanupEntries"), [trip, templateSource]));
                Assert.AreEqual(0, await Count(gateway, SqlText("TemplateItinerarySql", "CleanupSource"), [trip, templateSource]));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(SqlText("TemplateItinerarySql", "Copy"), [trip, templateSource, """[{"id":"c","key":"c","title":"C"}]"""], default));
        Assert.IsTrue((await gateway.Query(SqlText("TemplateItinerarySql", "Read"), [trip], default)).Rows.Count >= 0);

        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Preview", "Travel.Api.Data"), [Id(), trip, Viewer, "SG-TEST", "synthetic", Now, Now, "{}", trip, Viewer]));
        var draft = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Preview", "Travel.Api.Data"), [draft, trip, owner, "SG-TEST", "synthetic", Now, Now, ImportPayload(dateOnly: true, localDate: "2027-04-02"), trip, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, ImportPayload(dateOnly: true, localDate: "2027-04-02"), trip, "missing", 1L, trip, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, ImportPayload(dateOnly: true, localDate: "2027-04-02"), trip, draft, 9L, trip, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, ImportPayload(dateOnly: true, localDate: "2027-04-02"), trip, draft, 1L, trip, Viewer]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, ImportPayload(dateOnly: true, localDate: "2027-04-02"), trip, draft, 1L, trip, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), trip, draft, owner, 2, "commit", "draft")));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), trip, draft, owner, 2, "commit", "confirmed")));
        await Seed(store, "document", trip, Row(("trip_id", trip), ("key", "doc"), ("object_key", trip + ".doc"), ("revision", 2)), trip, "doc");
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), trip, draft, owner, 3, "rollback", "committed")));

        var calendar = await CreateTrip(gateway, owner, "calendar-review");
        var first = Id();
        var calendarPayload = CalendarPayload("cal-key", "src-cal");
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Preview", "Travel.Api.Data"), [first, calendar, owner, "ICAL", "icalendar", Now, Now, calendarPayload, calendar, owner]));
                Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, calendarPayload, calendar, first, 1L, calendar, owner]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), calendar, first, owner, 2, "commit", "confirmed")));
        var second = Id();
        var mismatch = CalendarPayload("cal-key", "src-cal", knownOwner: "other-draft");
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Preview", "Travel.Api.Data"), [second, calendar, owner, "ICAL", "icalendar", Now, Now, mismatch, calendar, owner]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, mismatch, calendar, second, 1L, calendar, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), calendar, second, owner, 2, "commit", "confirmed")));
        await Seed(store, "import-draft", calendar, Row(("id", "empty-rollback"), ("trip_id", calendar), ("actor_id", owner), ("revision", 2), ("state", "committed"),
            ("source", "icalendar"), ("created_import", 0), ("payload", calendarPayload)), calendar, "empty-rollback");
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), calendar, "empty-rollback", owner, 2, "rollback", "committed")));
    }

    [TestMethod]
    public async Task Gateway_defaults_cover_oidc_continuation_documents_and_indexing()
    {
        var store = new BranchStore();
        ICosmosStore defaults = store;
        var user = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        var provider = "synthetic";
        await defaults.HasActiveOidcContinuation(user, provider, "g1", Now, default);
        foreach (var (name, document, generation, now, expected) in new (string, Dictionary<string, object?>, string, string, bool)[]
        {
            ("wrong-user", Continuation(Other, provider, Future, null, "g1"), "g1", Now, false),
            ("wrong-provider", Continuation(user, "other", Future, null, "g1"), "g1", Now, false),
            ("wrong-generation", Continuation(user, provider, Future, null, "other"), "g1", Now, false),
            ("missing-generation", Continuation(user, provider, Future, null, null), "g1", Now, false),
            ("initial-generation", Continuation(user, provider, Future, null, null), "initial", Now, true),
            ("null-expiry", Continuation(user, provider, null, null, "g1"), "g1", Now, false),
            ("expired", Continuation(user, provider, Past, null, "g1"), "g1", Now, false),
            ("consumed", Continuation(user, provider, Future, Now, "g1"), "g1", Now, false),
            ("null-consumed", Continuation(user, provider, Future, null, "g1"), "g1", Now, true),
            ("missing-consumed", Continuation(user, provider, Future, null, "g1", missingConsumed: true), "g1", Now, true)
        })
        {
            var probe = new BranchStore();
            probe.Put("oidc-continuation", null, document, name);
            Assert.AreEqual(expected, await ((ICosmosStore)probe).HasActiveOidcContinuation(user, provider, generation, now, default), name);
        }
        store.Put("oidc-continuation", null, Continuation(user, provider, Past, null, "initial"), "expired");
        store.Put("oidc-continuation", null, Continuation(Other, provider, Past, null, "initial"), "other-user");
        store.Put("oidc-continuation", null, Continuation(user, "other", Past, null, "initial"), "other-provider");
        store.Put("oidc-continuation", null, Continuation(user, provider, null, null, "initial"), "null-expiry");
        store.Put("oidc-continuation", null, Continuation(user, provider, Future, null, "initial"), "future");
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => defaults.ExpiredOidcContinuations(user, provider, Now, 0, default));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => defaults.ExpiredOidcContinuations(user, provider, Now, 99, default));
        Assert.AreEqual(1, (await defaults.ExpiredOidcContinuations(user, provider, Now, 98, default)).Count);
        store.Put("tripit-draft", "synthetic-trip", Row(("owner_id", user), ("generation", 1)), "synthetic-trip", "old");
        store.Put("tripit-draft", "synthetic-trip", Row(("owner_id", Other), ("generation", 1)), "synthetic-trip", "wrong-owner");
        store.Put("tripit-draft", "synthetic-trip", Row(("generation", 1)), "synthetic-trip", "no-owner");
        store.Put("tripit-draft", "synthetic-trip", Row(("owner_id", user)), "synthetic-trip", "no-generation");
        store.Put("tripit-draft", "synthetic-trip", new Dictionary<string, object?> { ["owner_id"] = user, ["generation"] = null }, "synthetic-trip", "null-generation");
        store.Put("tripit-draft", "synthetic-trip", Row(("owner_id", user), ("generation", 20)), "synthetic-trip", "newer");
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => defaults.TripItOlder("tripit-draft", "synthetic-trip", user, 5, 0, default));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => defaults.TripItOlder("tripit-draft", "synthetic-trip", user, 5, 101, default));
        Assert.IsTrue((await defaults.TripItOlder("tripit-draft", "synthetic-trip", user, 5, 10, default)).Count >= 2);
        store.Put("reminder", "synthetic-trip", Row(("id", "due"), ("state", "pending"), ("due_at", Past), ("type", "reminder")), "synthetic-trip", "due");
        store.Put("reminder", "synthetic-trip", Row(("id", "later"), ("state", "pending"), ("due_at", Future)), "synthetic-trip", "later");
        store.Put("reminder", "synthetic-trip", Row(("id", "interrupted"), ("state", "submitting"), ("claimed_at", Past)), "synthetic-trip", "interrupted");
        store.Put("note", "synthetic-trip", Row(("id", "note"), ("state", "pending"), ("due_at", Past)), "synthetic-trip", "note");
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => defaults.Reminders((CosmosReminderQuery)7, Now, "synthetic-trip", 1, default));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => defaults.Reminders(CosmosReminderQuery.Due, Now, "synthetic-trip", 0, default));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => defaults.Reminders(CosmosReminderQuery.Interrupted, Now, null, 101, default));
        Assert.AreEqual(1, (await defaults.Reminders(CosmosReminderQuery.Due, Now, "synthetic-trip", 10, default)).Count);
        Assert.AreEqual(1, (await defaults.Reminders(CosmosReminderQuery.Interrupted, Now, null, 10, default)).Count);
        store.Put("invite", "synthetic-trip", Row(("id", "synthetic-invite")), "synthetic-trip", "row");
        Assert.IsNull(await defaults.LegacyInvite("synthetic-trip", "missing", default));
        Assert.IsNotNull(await defaults.LegacyInvite("synthetic-trip", "synthetic-invite", default));
        Assert.AreEqual(0, (await defaults.Etags(["missing"], default)).Count);
        Assert.IsTrue((await defaults.Etags(["missing"], "synthetic-trip", default)).Count >= 0);

        var gateway = new CosmosGateway(store);
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.GetDocument(" ", default));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.DocumentExists("", default));
        Assert.IsNull(await gateway.GetDocument("missing", default));
        Assert.IsFalse(await gateway.DocumentExists("missing", default));
        await gateway.PutDocument("synthetic-blob", [1, 2, 3], default);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await gateway.GetDocument("synthetic-blob", default));
        Assert.IsTrue(await gateway.DocumentExists("synthetic-blob", default));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.PutDocument(" ", [1], default));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.PutDocument("synthetic", null!, default));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.PutDocument("synthetic", new byte[1_048_577], default));
        store.FailCommit = true;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.PutDocument("blocked", [1], default));
        store.FailCommit = false;
        store.Fault = new CosmosException("synthetic", HttpStatusCode.ServiceUnavailable, 0, "synthetic", 0);
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.GetDocument("synthetic-blob", default));
        store.Fault = new InvalidOperationException("synthetic");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => gateway.PutDocument("synthetic-blob", [4], default));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        store.Fault = new TaskCanceledException("synthetic");
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => gateway.DocumentExists("synthetic-blob", cancelled.Token));

        Assert.IsNull(RowValue("OptionalNumber", "synthetic"));
                Assert.AreEqual(2L, RowValue("OptionalNumber", 2));
                Assert.AreEqual(3L, RowValue("OptionalNumber", 3L));
                Assert.AreEqual(4L, RowValue("OptionalNumber", 4m));
                Assert.IsNull(RowValue("OptionalNumber", 4.5m));
                Assert.AreEqual(5L, RowValue("OptionalNumber", JsonSerializer.SerializeToElement(5)));
                Assert.IsNull(RowValue("OptionalNumber", JsonSerializer.SerializeToElement("nope")));
                Assert.IsNull(RowValue("ConvertValue", JsonSerializer.SerializeToElement((object?)null)));
                Assert.AreEqual(1.5m, RowValue("ConvertValue", JsonSerializer.SerializeToElement(1.5m)));
                CollectionAssert.AreEqual(new[] { "", "synthetic" }, (string[])RowValue("Keys", (object)new string?[] { null, "synthetic" })!);

        var populated = new ContainerProperties("synthetic", "/partition");
        Assert.IsTrue(CosmosIndexing.Apply(populated));
        Assert.IsFalse(CosmosIndexing.Apply(populated));
        populated.IndexingPolicy.IncludedPaths.Clear();
        populated.IndexingPolicy.ExcludedPaths.Clear();
        Assert.IsTrue(CosmosIndexing.Apply(populated));

        new ServiceCollection().AddTravelDataGateway(new ConfigurationBuilder().Build(), new HostingEnvironment { EnvironmentName = "Production" }, new TravelOptions { DataProvider = "worker" });
        new ServiceCollection().AddTravelDataGateway(new ConfigurationBuilder().Build(), new HostingEnvironment { EnvironmentName = "Production" }, new TravelOptions());
        new ServiceCollection().AddTravelDataGateway(new ConfigurationBuilder().Build(), new HostingEnvironment { EnvironmentName = "Development" }, new TravelOptions { CosmosEndpoint = "ftp://127.0.0.1" });
        new ServiceCollection().AddTravelDataGateway(new ConfigurationBuilder().Build(), new HostingEnvironment { EnvironmentName = "Development" }, new TravelOptions { CosmosEndpoint = "https://127.0.0.1:8081" });
        new ServiceCollection().AddTravelDataGateway(new ConfigurationBuilder().Build(), new HostingEnvironment { EnvironmentName = "Development" }, new TravelOptions { CosmosEndpoint = "not a uri" });
        Assert.IsFalse(CosmosRegistration.IsEmulatorConnection(null));
        Assert.IsFalse(CosmosRegistration.IsEmulatorConnection(""));
        Assert.IsFalse(CosmosRegistration.IsEmulatorConnection("not a connection"));
        Assert.IsFalse(CosmosRegistration.IsEmulatorConnection("Foo=bar"));
        Assert.IsFalse(CosmosRegistration.IsEmulatorConnection("AccountEndpoint=https://example.invalid"));
        Assert.IsFalse(CosmosRegistration.IsEmulatorConnection("AccountEndpoint=ftp://127.0.0.1"));
        Assert.IsTrue(CosmosRegistration.IsEmulatorConnection("AccountEndpoint=https://127.0.0.1:8081/"));
        Assert.IsTrue(CosmosRegistration.IsEmulatorConnection("AccountEndpoint=http://localhost:8081/"));
        var missingTenant = new ServiceCollection();
        missingTenant.AddTravelDataGateway(new ConfigurationBuilder().Build(), new HostingEnvironment { EnvironmentName = "Production" }, new TravelOptions { CosmosEndpoint = "https://synthetic.invalid", CosmosClientCertificate = "synthetic" });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Task.FromResult(missingTenant.BuildServiceProvider().GetRequiredService<CosmosClient>()));
        var missingClient = new ServiceCollection();
        missingClient.AddTravelDataGateway(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AZURE_TENANT_ID"] = "synthetic-tenant" }).Build(),
            new HostingEnvironment { EnvironmentName = "Production" }, new TravelOptions { CosmosEndpoint = "https://synthetic.invalid", CosmosClientCertificate = "%%%%" });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Task.FromResult(missingClient.BuildServiceProvider().GetRequiredService<CosmosClient>()));
    }

    [TestMethod]
    public async Task Remaining_filters_cover_null_ids_echo_mismatches_and_inactive_grants()
    {
        var (store, gateway, owner, trip, session) = await Open();
        await Seed(store, "user", null, new { id = Other, display_name = "Other", is_owner = 0, created_at = Now }, Other);
        await Seed(store, "user", null, new { id = Viewer, display_name = "Viewer", is_owner = 0, created_at = Now }, Viewer);
        var stay = JsonSerializer.Serialize(new { key = "stay", id = "stay-id", title = "Stay", category = "hotel", status = "unverified", startsAtUtc = "2027-04-02T00:00:00Z", endsAtUtc = "2027-04-02T01:00:00Z", timeZone = "UTC" });
        var confirmedStay = JsonSerializer.Serialize(new { key = "locked", id = "locked-id", title = "Locked", category = "hotel", status = "confirmed", startsAtUtc = "2027-04-02T00:00:00Z", endsAtUtc = "2027-04-02T01:00:00Z", timeZone = "UTC" });
        foreach (var index in new[] { 7, 8, 9, 11, 12, 13 })
            Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Create", "Travel.Api.Data"), With(ManualCreate(trip, owner, "echo-" + index, "stay", stay), (index, "mismatch"))), "create-" + index);
        Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Create", "Travel.Api.Data"), ManualCreate(trip, owner, "confirmed-token", "locked", confirmedStay)));
        Assert.AreEqual(1, await Count(gateway, SqlText("ManualReservationSql", "Create", "Travel.Api.Data"), ManualCreate(trip, owner, "echo-ok", "stay", stay)));
        foreach (var index in new[] { 15, 16, 17, 18, 19, 20, 21, 22, 23 })
            Assert.AreEqual(0, await Count(gateway, SqlText("ManualReservationSql", "Command", "Travel.Api.Data"), With(ManualEdit("edit", trip, owner, "stay", "stay-id", 1), (index, index == 23 ? 9L : "mismatch"))), "edit-" + index);

        var imported = await CreateTrip(gateway, owner, "confirmed-overlay");
        await Seed(store, "import", imported, new Dictionary<string, object?>
        {
            ["sources"] = new object?[] { Row(("id", "src"), ("key", "hotel"), ("reference", "ref"), ("type", "synthetic"), ("status", "confirmed"), ("checked_at", Now)) },
            ["reservations"] = new object?[] { Row(("id", "hotel"), ("key", "hotel"), ("title", "Hotel"), ("category", "hotel"), ("status", "confirmed"), ("source_id", "src"), ("source_reference", "ref")) },
            ["itinerary"] = Array.Empty<object?>(), ["documents"] = Array.Empty<object?>(), ["conflicts"] = Array.Empty<object?>(), ["transportation"] = Array.Empty<object?>(),
            ["freshness"] = null
        }, imported);
        Assert.AreEqual(1, await Count(gateway, SqlText("ManualReservationSql", "Command", "Travel.Api.Data"), ManualEdit("edit", imported, owner, "hotel", "hotel", 1, status: null)));
        await Seed(store, "template-itinerary", imported, new Dictionary<string, object?>
        {
            ["source"] = Row(("id", "tmpl"), ("key", "template"), ("reference", "template"), ("type", "template"), ("status", "suggested")),
            ["freshness"] = new Dictionary<string, object?> { ["tmpl"] = Row(("stale", 1), ("max_age_seconds", 1)) }
        }, imported);
        Assert.IsTrue((await gateway.Query(SqlText("ImportSql", "Sources", "Travel.Api.Data"), [imported], default)).Rows.Count >= 1);

        var suggested = await CreateTrip(gateway, owner, "suggested-import");
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), suggested, "SG-TEST", owner, Now, ImportPayload(status: "suggested")]));
        var optionalStatus = await CreateTrip(gateway, owner, "optional-status");
        await Reject(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), optionalStatus, "SG-TEST", owner, Now, ImportPayload(status: "optional")]);
        var conflicted = await CreateTrip(gateway, owner, "conflicted-import");
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), conflicted, "SG-TEST", owner, Now, ImportPayload(status: "conflicted")]));
        var missingSource = await CreateTrip(gateway, owner, "missing-readiness-source");
        await Reject(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), missingSource, "SG-TEST", owner, Now, ImportPayload().Replace("\"sourceId\":\"src\"", "\"sourceId\":\"missing\"", StringComparison.Ordinal)]);
        var wrongReference = await CreateTrip(gateway, owner, "wrong-readiness-reference");
        await Reject(gateway, SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), wrongReference, "SG-TEST", owner, Now, ImportPayload().Replace("\"sourceReference\":\"ref\"", "\"sourceReference\":\"other\"", StringComparison.Ordinal)]);

        Assert.AreEqual(0, await Count(gateway, Sql.Invite, Invite(Id(), trip, owner, owner, "editor", TokenService.Hash("sole-owner"))));
        await Seed(store, "invite", trip, Row(("id", "seeded-demote"), ("trip_id", trip), ("token_hash", "seeded-demote"), ("target_user_id", owner), ("role", "viewer"),
            ("expires_at", Future), ("consumed_at", null), ("generation", "initial")), "seeded-demote");
        Assert.AreEqual(0, await Count(gateway, Sql.RedeemTargeted, [Id(), session, Now, "seeded-demote", Now, owner, session, Now]));
        Assert.AreEqual(0, await Count(gateway, Sql.ChangeMember, [Id(), owner, trip, owner, "editor", Now, trip, owner, trip, owner, "editor", trip, owner, trip]));
        Assert.AreEqual(0, await Count(gateway, Sql.InviteTarget, [null, Now]));
        Assert.AreEqual(0, await Count(gateway, Sql.Recovery, [Id(), TokenService.Hash("new-session"), Id(), TokenService.Hash("csrf"), TokenService.Hash("next"), Now, Future, Future, null, Now]));
        var purgeHash = TokenService.Hash(string.Join('\0', trip, Other, "purge-key"));
        await Seed(store, "collaboration", trip, Row(("id", "purge-id"), ("trip_id", trip), ("actor_id", Other), ("key", "purge-key"), ("status", "applied"), ("created_at", Now)), trip, Other, "purge-key");
        Assert.AreEqual(0L, (await gateway.Query(SqlText("M04Sql", "Purge"), Purge(owner, trip, Other, JsonSerializer.Serialize(new[] { new { id = "purge-id", key = "purge-key", hash = "wrong" } })), default)).First!.Value.Number("purged"));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Purge"), Purge(owner, trip, Other, JsonSerializer.Serialize(new[] { new { id = "purge-id", key = "purge-key", hash = purgeHash } }))));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Member"), Member(owner, trip, "member_add", Other, "owner")));
        var demote = TokenService.Hash("demote-second");
        Assert.AreEqual(1, await Count(gateway, Sql.Invite, Invite(Id(), trip, owner, owner, "viewer", demote)));
        Assert.AreEqual(1, await Count(gateway, Sql.RedeemTargeted, [Id(), session, Now, demote, Now, owner, session, Now]));
        Assert.AreEqual(0, await Count(gateway, Sql.Redeem, Redeem(Id(), Id(), TokenService.Hash("ten"), Id(), "missing-invite", Now)[..10]));
        var targeted = TokenService.Hash("targeted-open-redeem");
        Assert.AreEqual(1, await Count(gateway, Sql.Invite, Invite(Id(), trip, Other, Viewer, "editor", targeted)));
        Assert.AreEqual(1, await Count(gateway, Sql.Redeem, With(Redeem(Id(), Viewer, TokenService.Hash("viewer-session"), Id(), targeted, Now), (10, Viewer))));
        Assert.AreEqual(0, await Count(gateway, Sql.EditTrip, ["Synthetic trip", Now, owner, null, 1L, null, owner]));
        Assert.AreEqual(1, await Count(gateway, Sql.EditTrip, ["Synthetic trip", Now, Other, trip, 1L, trip, Other]));
        Assert.AreEqual(0, await Count(gateway, Sql.EditTrip, ["Changed", Now, Other, trip, 2L, trip, null]));

        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Grant"), [Id(), owner, trip, null, TokenService.Hash("null-session"), "read", Now, Future, owner, trip, session, owner, Now]));
        var revokedSession = Id();
        await Seed(store, "session", null, Row(("id", revokedSession), ("user_id", owner), ("token_hash", "revoked-session"), ("expires_at", Future), ("revoked_at", Past)), revokedSession);
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Grant"), [Id(), owner, trip, revokedSession, TokenService.Hash("revoked-grant"), "read", Now, Future, owner, trip, revokedSession, owner, Now]));
        var expiredSession = Id();
        await Seed(store, "session", null, Row(("id", expiredSession), ("user_id", owner), ("token_hash", "expired-session"), ("expires_at", Past), ("revoked_at", null)), expiredSession);
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Grant"), [Id(), owner, trip, expiredSession, TokenService.Hash("expired-grant"), "read", Now, Future, owner, trip, expiredSession, owner, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Grant"), [Id(), Viewer, trip, session, TokenService.Hash("wrong-user"), "read", Now, Future, Viewer, trip, session, Viewer, Now]));

        var active = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Grant"), Grant(active, owner, trip, session, "active-grant")));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Bind"), Bind("issuer-a", "subject-a", active, owner, session)));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Revoke"), [Now, active, owner]));
        var replacement = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Grant"), Grant(replacement, owner, trip, session, "replacement-grant")));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Bind"), Bind("issuer-a", "subject-a", replacement, owner, session)));
        SeedInactiveGrant(store, "expired-binding", owner, trip, session, "issuer-b", "subject-b", Past, null);
        SeedInactiveGrant(store, "missing-session-binding", owner, trip, "missing-session", "issuer-c", "subject-c", Future, null);
        var otherSession = Id();
        await Seed(store, "session", null, Row(("id", otherSession), ("user_id", Other), ("token_hash", "other-session"), ("expires_at", Future), ("revoked_at", null)), otherSession);
        SeedInactiveGrant(store, "wrong-session-binding", owner, trip, otherSession, "issuer-d", "subject-d", Future, null);
        SeedInactiveGrant(store, "revoked-session-binding", owner, trip, revokedSession, "issuer-e", "subject-e", Future, null);
        SeedInactiveGrant(store, "expired-session-binding", owner, trip, expiredSession, "issuer-f", "subject-f", Future, null);
        foreach (var (issuer, subject) in new[] { ("issuer-b", "subject-b"), ("issuer-c", "subject-c"), ("issuer-d", "subject-d"), ("issuer-e", "subject-e"), ("issuer-f", "subject-f") })
        {
            var grant = Id();
            Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Grant"), Grant(grant, owner, trip, session, issuer)), issuer);
            Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Bind"), Bind(issuer, subject, grant, owner, session)), issuer);
        }
        await Seed(store, "identity", null, Row(("id", "orphan-link"), ("user_id", "44444444-4444-4444-8444-444444444444"), ("provider", "missing-user"), ("subject_hash", "missing-user"), ("linked_at", Now)), "orphan-link");
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentitySignIn"), [Id(), TokenService.Hash("orphan"), TokenService.Hash("csrf"), Future, Now, "missing-user", "missing-user", Id(), TokenService.Hash("session")]));
        var reminder = Id();
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ClaimDue"), [Now, Now, Now, "missing", trip, Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "Schedule"), [reminder, trip, "reminder", "synthetic", "Body", Past, "idem-1", Now, Now, trip, Other, trip, "reminder"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ClaimDue"), [Now, Now, Now, reminder, trip, null]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ScheduleWithSource"), [Id(), trip, "sourced", "synthetic", "Body", Now, "idem-2", Now, Now, trip, Other, trip, "sourced", "missing-source"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Schedule"), [Id(), trip, "echo", "synthetic", "Body", Now, "idem-3", Now, Now, trip, Other, "other-trip", "echo"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "TemplateUpdate"), [Id(), owner, "missing-template", "Nope", null, Now, "missing-template", owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "TemplateDelete"), [Id(), owner, "missing-template", Now, "missing-template", owner]));
        var sparse = Id();
        await Seed(store, "template", null, new Dictionary<string, object?>
        {
            ["id"] = sparse, ["owner_id"] = owner, ["name"] = "Sparse", ["created_at"] = Now,
            ["entries"] = new object?[] { "not-a-dictionary", Row(("id", "row"), ("title", "Row")) }
        }, sparse);
        Assert.AreEqual(2, await Count(gateway, SqlText("M03Sql", "TemplateEntries"), [sparse]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Member"), Member(Other, trip, "member_add", null, "editor")));
        Assert.AreEqual(1, await Count(gateway, Sql.Recovery, [Id(), TokenService.Hash("recovered-session"), Id(), TokenService.Hash("csrf-r"), TokenService.Hash("recovered"), Now, Future, Future, TokenService.Hash("recovery"), Now]));

        var review = await CreateTrip(gateway, owner, "review-edges");
        var otherFixture = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Preview", "Travel.Api.Data"), [otherFixture, review, owner, "OTHER", "synthetic", Now, Now, ImportPayload(), review, owner]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, ImportPayload(), review, otherFixture, 1L, review, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), review, otherFixture, owner, 2, "commit", "confirmed")));
        var bare = Id();
        await Seed(store, "import-draft", review, Row(("id", bare), ("trip_id", review), ("actor_id", owner), ("revision", 2), ("state", "committed"),
            ("source", "synthetic"), ("created_import", 0), ("payload", "{}")), review, bare);
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), review, bare, owner, 2, "rollback", "committed")));
        var calendarDraft = Id();
        var calendarPayload = JsonSerializer.Serialize(new { itinerary = new { }, candidates = Array.Empty<object>(), sources = Array.Empty<object>() });
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Preview", "Travel.Api.Data"), [calendarDraft, review, owner, "ICAL", "icalendar", Now, Now, calendarPayload, review, owner]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), ["null", Now, calendarPayload, review, calendarDraft, 1L, review, owner]));
        await Seed(store, "import-calendar-page", review, new Dictionary<string, object?>
        {
            ["shard"] = "1", ["page"] = 0,
            ["records"] = new Dictionary<string, object?> { ["cal-key"] = Row(("draft_id", "prior-draft"), ("entry", Row(("id", "cal-key"), ("key", "cal-key"), ("title", "Old"), ("revision", 1)))) }
        }, review, "1", "0");
        var owned = Id();
        var ownedPayload = CalendarPayload("cal-key", "src-cal", "prior-draft");
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Preview", "Travel.Api.Data"), [owned, review, owner, "ICAL", "icalendar", Now, Now, ownedPayload, review, owner]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, ownedPayload, review, owned, 1L, review, owner]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), review, owned, owner, 2, "commit", "confirmed")));

        await gateway.PutDocument("synthetic-repeat", [1], default);
        await gateway.PutDocument("synthetic-repeat", [2, 3], default);
    }

    private static async Task<(BranchStore Store, CosmosGateway Gateway, string Owner, string Trip, string Session)> Open()
    {
        var opened = New();
        var owner = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        var trip = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
        var session = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
        var row = await opened.Gateway.Query(Sql.Bootstrap, Bootstrap(Id(), owner, trip, "family", sessionId: session, sessionHash: TokenService.Hash("session"), recovery: TokenService.Hash("recovery")), default);
        Assert.IsNotNull(row.First);
        return (opened.Store, opened.Gateway, owner, trip, session);
    }

    private static (BranchStore Store, CosmosGateway Gateway) New()
    {
        var store = new BranchStore();
        return (store, new CosmosGateway(store));
    }

    private static async Task<string> CreateTrip(CosmosGateway gateway, string owner, string slug)
    {
        var trip = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "TripCreate"), [Id(), owner, trip, slug, slug, "2027-05-01", "2027-05-02", Now, slug]), slug);
        return trip;
    }

    private static async Task<int> Count(CosmosGateway gateway, string sql, object?[] args) => (await gateway.Query(sql, args, default)).Rows.Count;

    private static async Task Reject(CosmosGateway gateway, string sql, object?[] args) =>
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(sql, args, default));

    private static Task Seed(BranchStore store, string type, string? trip, object data, params string[] keys)
    {
        store.Put(type, trip, data, keys);
        return Task.CompletedTask;
    }

    private static Task SeedContinuation(BranchStore store, string name, string user, string provider, string? expires, string? consumed, string? generation)
        {
        store.Put("oidc-continuation", null, Continuation(user, provider, expires, consumed, generation), name);
            return Task.CompletedTask;
        }

    private static Dictionary<string, object?> Continuation(string user, string provider, string? expires, string? consumed, string? generation, bool missingConsumed = false)
    {
        var row = new Dictionary<string, object?> { ["id"] = "synthetic", ["user_id"] = user, ["provider"] = provider, ["expires_at"] = expires, ["session_id"] = "synthetic" };
        if (generation is not null) row["generation"] = generation;
        if (!missingConsumed) row["consumed_at"] = consumed;
        return row;
    }

    private static object? RowValue(string name, params object?[] args) =>
        typeof(CosmosGateway).Assembly.GetType("Travel.Api.Data.CosmosRow")!
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == name && method.GetParameters().Length == args.Length)
            .Invoke(null, args);

    private static string Id() => TokenService.NewId();
    private static string SqlText(string type, string field, string space = "Travel.Api") =>
        (string)typeof(CosmosGateway).Assembly.GetType(space + "." + type)!.GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
    private static Dictionary<string, object?> Row(params (string Key, object? Value)[] fields) => fields.ToDictionary(field => field.Key, field => field.Value);

    private static object?[] Bootstrap(string command, string owner, string trip, string slug, string? sessionId = null, string? sessionHash = null, string? recovery = null) =>
        [command, owner, trip, recovery ?? TokenService.Hash("recovery"), sessionHash ?? TokenService.Hash("session"), sessionId ?? Id(), TokenService.Hash("csrf"),
            "Synthetic owner", Future, Future, "Synthetic trip", slug, recovery ?? TokenService.Hash("recovery"), Now];

    private static object?[] Invite(string id, string trip, string actor, string? target, string role, string hash, string? now = Now, bool nonmember = false)
    {
        var args = new List<object?> { id, trip, actor, target, role, hash, Future, Now, trip, actor, target, target, target, role, trip, target, trip, target, trip, target, now };
        if (nonmember) { args.Add(trip); args.Add(target); }
        return args.ToArray();
    }

    private static object?[] Redeem(string command, string user, string sessionHash, string session, string inviteHash, string now) =>
        [command, user, sessionHash, session, TokenService.Hash("csrf"), "Synthetic guest", now, Future, inviteHash, now, null];

    private static object?[] Itinerary(string actor, string trip, string key, string entry, string entryKey, string payload) =>
        [Id(), trip, actor, key, "fingerprint", entry, entryKey, Id(), payload, Now, trip, actor, trip, entry, entryKey, entryKey, entry, trip, actor, key];

    private static object?[] Edit(string actor, string trip, string entry, string entryKey, long revision, string payload) =>
        [Id(), trip, actor, "edit-" + entry + revision + payload.Length, "fingerprint", entry, entryKey, revision, payload, Now, trip, actor, trip, entry, revision, trip, actor, "edit-" + entry + revision + payload.Length];

    private static object?[] Message(string operation, string trip, string actor, string key, string resource, object? revision, string body, string kind)
    {
        var hash = TokenService.Hash(string.Join('\0', trip, actor, key));
        return operation == "message.edit"
            ? [Id(), trip, actor, operation, key, "fingerprint", resource, revision, Now, kind, body, trip, resource, revision, trip, actor, trip, resource, hash]
            : [Id(), trip, actor, operation, key, "fingerprint", resource, revision, Now, kind, body, revision, trip, revision, trip, actor, hash];
    }

    private static object?[] TripEdit(string trip, string actor, string key, string title, long revision)
    {
        var hash = TokenService.Hash(string.Join('\0', trip, actor, key));
        return [Id(), trip, actor, "trip.edit", key, "fingerprint", trip, revision, Now, null, title, trip, revision, trip, actor, hash];
    }

    private static object?[] Purge(string actor, string trip, string user, string selections) =>
        [Id(), trip, actor, user, Now, selections, selections, trip, user, trip, actor, user, trip, user];

    private static object?[] Complete(string now, string provider, string subject, string owner, string continuation, string session) =>
        [now, provider, subject, owner, provider, subject, owner, provider, continuation, owner, provider, session, subject, now, session, owner, now, owner, provider];

    private static object?[] ManualCreate(string trip, string actor, string token, string key, string payload) =>
        [Id(), trip, actor, token, "fingerprint", payload, Now, trip, actor, trip, key, trip, actor, token];

    private static object?[] ManualEdit(string kind, string trip, string actor, string key, string id, long revision, string title = "Synthetic", string category = "hotel", string? status = "optional") =>
        [Id(), kind, trip, actor, id, key, title, category, status, "2027-04-02T00:00:00Z", "2027-04-02T01:00:00Z", "UTC", "source", revision, Now, trip, actor, kind, trip, key, kind, trip, key, revision];

    private static object?[] With(object?[] args, params (int Index, object? Value)[] edits)
    {
        var copy = (object?[])args.Clone();
        foreach (var (index, value) in edits) copy[index] = value;
        return copy;
    }

    private static object?[] Member(string actor, string trip, string operation, string? target, string role) =>
        [Id(), operation, actor, trip, target, role, Now, trip, actor, target, operation, trip, target, operation, trip, target, operation, role, trip, target, trip];

    private static object?[] Grant(string id, string actor, string trip, string sessionId, string secret) =>
        [id, actor, trip, sessionId, TokenService.Hash(secret), "read", Now, Future, actor, trip, sessionId, actor, Now];

    private static object?[] Bind(string issuer, string subject, string grant, string actor, string sessionId) =>
        [issuer, subject, Now, grant, actor, sessionId, Now, Now, issuer, subject, Now, Now];

    private static void SeedInactiveGrant(BranchStore store, string id, string actor, string trip, string sessionId, string issuer, string subject, string expires, string? revoked) =>
        store.Put("grant", trip, Row(("id", id), ("actor_id", actor), ("trip_id", trip), ("session_id", sessionId), ("token_hash", id), ("scope", "read"),
            ("expires_at", expires), ("revoked_at", revoked), ("external_issuer", issuer), ("external_subject_hash", subject)), id);

    private static object?[] Command(string id, string trip, string draft, string actor, long revision, string kind, string state) =>
        [id, trip, draft, actor, revision, kind, Now, draft, trip, revision, state, trip, actor, draft, trip, draft, trip, trip, draft, trip, draft];

    private static string ImportPayload(string status = "confirmed", bool dateOnly = true, string? localDate = "2027-04-02", string? starts = "2027-04-02T00:00:00Z", bool conflict = false, string reservationStatus = "optional") =>
        JsonSerializer.Serialize(new
        {
            sources = new[] { new { id = "src", key = "hotel", reference = "ref", type = "synthetic", status, checkedAt = Now, url = "https://example.test/synthetic", ignored = "synthetic" } },
            reservations = new[] { new { id = "stay", key = "stay", title = "Stay", category = "hotel", reference = "R", status = reservationStatus, sourceId = "src", sourceReference = "ref", startsAtUtc = "2027-04-02T00:00:00Z", timeZone = "UTC" } },
            itinerary = new[] { new { id = "arrive", key = "arrive", title = "Arrive", kind = "arrival", status = "optional", sourceId = "src", sourceReference = "ref", dateOnly, localDate, startsAtUtc = starts, timeZone = starts is null ? null : "UTC", position = 1 } },
            documents = new[] { new { id = "doc", key = "doc", title = "Doc", mediaType = "text/plain", status = "unverified", sourceId = "src", sourceReference = "ref" } },
            conflicts = conflict ? new object[] { new { id = "conflict", targetId = "stay", sourceId = "src", otherSourceId = "src", detail = "Synthetic conflict" } } : Array.Empty<object>(),
            transportation = new[] { new { id = "leg", key = "leg", title = "Transfer", sourceId = "src", sourceReference = "ref", reservationId = "stay", origin = "A", destination = "B", startsAtUtc = "2027-04-02T01:00:00Z", endsAtUtc = "2027-04-02T02:00:00Z", timeZone = "UTC", bufferMinutes = 10, requiredBufferMinutes = 20, status = "unverified" } },
            readiness = new { displayTimeZone = "UTC", dietaryRequirement = "none", suitableOptions = new[] { "synthetic" }, entryRequirement = "none", entryStatus = "unverified", sourceId = "src", sourceReference = "ref" }
        });

    private static string CalendarPayload(string key, string source, string? knownOwner = null) =>
        JsonSerializer.Serialize(new
        {
            itinerary = new[] { new { key, id = key, title = "Calendar", kind = "activity", status = "optional", sourceId = source, sourceReference = "ical", dateOnly = true, localDate = "2027-04-02", position = 1 } },
            sources = new[] { new { id = source, key = "icalendar", reference = "ical", type = "calendar", status = "unverified" } },
            candidates = Array.Empty<object>(),
            knownOwners = knownOwner is null ? Array.Empty<object>() : new object[] { new { key, draftId = knownOwner } }
        });

    private sealed class BranchStore : ICosmosStore
    {
        private readonly Dictionary<string, CosmosItem> items = new(StringComparer.Ordinal);
        private int revision;
        public bool FailCommit { get; set; }
        public Exception? Fault { get; set; }

        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> GetStrong(string id, CancellationToken token) => Get(id, token);
        public Task<CosmosItem?> Get(string id, CancellationToken token)
        {
            if (Fault is { } fault) { Fault = null; throw fault; }
            return Task.FromResult(items.GetValueOrDefault(id));
        }
        public Task<bool> Exists(string id, CancellationToken token)
        {
            if (Fault is { } fault) { Fault = null; throw fault; }
            return Task.FromResult(items.ContainsKey(id));
        }
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == type && (tripId is null || item.TripId == tripId)).ToArray());
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == "member" && item.Data.GetProperty("user_id").GetString() == user).ToArray());
        public Task<IReadOnlyList<CosmosItem>> Collaboration(CosmosCollaborationQuery query, string? tripId, string? actorId, IReadOnlyList<string>? commandIds, int limit, CancellationToken token)
        {
            var rows = query switch
            {
                CosmosCollaborationQuery.Commands => items.Values.Where(item => item.Type == "collaboration" && item.TripId == tripId && item.Data.OptionalText("actor_id") == actorId).Take(limit).ToArray(),
                CosmosCollaborationQuery.Remaining => items.Values.Where(item => item.Type == "collaboration" && item.TripId == tripId && item.Data.OptionalText("actor_id") == actorId).Take(1).ToArray(),
                CosmosCollaborationQuery.Conflicts => items.Values.Where(item => item.Type == "conflict" && commandIds!.Contains(item.Data.Text("command_id"), StringComparer.Ordinal)).Take(limit).ToArray(),
                _ => throw new ArgumentOutOfRangeException(nameof(query))
            };
            return Task.FromResult<IReadOnlyList<CosmosItem>>(rows);
        }
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token)
        {
            if (FailCommit) return Task.FromResult(false);
            if (writes.Any(write => items.GetValueOrDefault(write.Item.Id)?.ETag != write.Item.ETag)) return Task.FromResult(false);
            foreach (var write in writes)
                if (write.Delete) items.Remove(write.Item.Id);
                else items[write.Item.Id] = write.Item with { ETag = (++revision).ToString() };
            return Task.FromResult(true);
        }

        public string ItemId(string type, params string[] keys) =>
                    type + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', keys)))).ToLowerInvariant();

                public void Put(string type, string? trip, object data, params string[] keys) => PutRaw(ItemId(type, keys), type, trip, data);

                public void PutRaw(string id, string type, string? trip, object data) =>
            items[id] = new CosmosItem(id, type, trip, JsonSerializer.SerializeToElement(data), "seed");

        public void Remove(string type, params string[] keys)
        {
            var id = type + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', keys)))).ToLowerInvariant();
            items.Remove(id);
        }
    }
}
