using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapCommandTests
{
    private const string Now = "2026-12-21T00:00:00Z";
    private const string Future = "2027-01-01T00:00:00Z";
    private const string Past = "2020-01-01T00:00:00Z";

    [TestMethod]
    public async Task Query_covers_feature_dispatch_and_read_branches()
    {
        var (store, gateway, owner, trip, session) = await Open();
        var missing = "11111111-1111-4111-8111-111111111111";
        Assert.AreEqual(1, await Count(gateway, Sql.Health, []));

        Assert.AreEqual(0, await Count(gateway, TripIt("State"), [missing]));
        Assert.AreEqual(1, await Count(gateway, TripIt("Generation"), [trip, owner]));
        Assert.AreEqual(1, await Count(gateway, TripIt("SessionActive"), [session, owner, Now]));
        Assert.AreEqual(0, await Count(gateway, TripIt("SessionActive"), [missing, owner, Now]));
        Assert.AreEqual(0, await Count(gateway, TripIt("PendingCleanup"), []));
        Assert.AreEqual(0, await Count(gateway, TripIt("PendingRevocations"), []));
        Assert.AreEqual(0, await Count(gateway, TripIt("PendingOwnerRevocations"), [missing]));
        Assert.AreEqual(0, await Count(gateway, TripIt("Draft"), [trip, owner, "100"]));

        Assert.AreEqual(1, await Count(gateway, Integration("Trip"), [trip]));
        Assert.AreEqual(0, await Count(gateway, Integration("Trip"), [missing]));
        Assert.AreEqual(0, await Count(gateway, Integration("Revoked"), [trip, "synthetic", "credential"]));
        Assert.AreEqual(0, await Count(gateway, Integration("State"), [trip, "travel", "synthetic", "subject"]));
        Assert.AreEqual(0, await Count(gateway, Integration("ReadFallback"), [trip, "travel", "synthetic"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "Trip"), [trip, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Trip"), [trip, missing]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Trip"), [missing, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Reminder"), [trip, missing]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ReminderByKey"), [trip, "missing"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ReminderSource"), [trip, missing]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ReminderSources"), [trip, "null"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ReminderSources"), [trip, "[]"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Entry"), [trip, missing]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Entries"), [trip, null, null]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Trip"), [missing]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Trip"), [trip]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Conflict"), [missing]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Find"), [owner, trip, "missing"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Authenticate"), [null, Now, Now]));

        var side = await CreateTrip(gateway, owner, "read-side");
        await Seed(store, "template-itinerary", side, new Dictionary<string, object?>
        {
            ["source"] = Row(("id", "tmpl"), ("key", "template"), ("reference", "template"), ("type", "template"), ("status", "suggested")),
            ["freshness"] = new Dictionary<string, object?> { ["tmpl"] = Row(("stale", 1), ("max_age_seconds", 10), ("updated_at", Now)) }
        }, side);
        var source = (await gateway.Query(SqlText("ImportSql", "Source", "Travel.Api.Data"), [side, "template"], default)).First!.Value;
        Assert.AreEqual(1L, source.Number("freshness_stale"));

        var manualOnly = await CreateTrip(gateway, owner, "manual-fresh");
        await Seed(store, "manual-itinerary", manualOnly, new Dictionary<string, object?>
        {
            ["source"] = Row(("id", "man"), ("key", "manual"), ("reference", "manual"), ("type", "manual"), ("status", "unverified")),
            ["freshness"] = new Dictionary<string, object?> { ["man"] = Row(("stale", 0), ("max_age_seconds", 5)) }
        }, manualOnly);
        Assert.AreEqual(0L, (await gateway.Query(SqlText("M07Sql", "Source"), [manualOnly, "manual"], default)).First!.Value.Number("stale"));

        var calendarOnly = await CreateTrip(gateway, owner, "calendar-fresh");
        await Seed(store, "import-calendar", calendarOnly, new Dictionary<string, object?>
        {
            ["sources"] = new object?[] { Row(("id", "cal"), ("key", "ical"), ("reference", "ical"), ("type", "calendar"), ("status", "unverified")) },
            ["freshness"] = new Dictionary<string, object?> { ["cal"] = Row(("stale", 1), ("max_age_seconds", 9), ("updated_at", Now)) }
        }, calendarOnly);
        Assert.AreEqual(1L, (await gateway.Query(SqlText("ImportSql", "Sources", "Travel.Api.Data"), [calendarOnly], default)).First!.Value.Number("freshness_stale"));

        await Seed(store, "import", side, ImportDocument(side), side);
        var merged = (await gateway.Query(SqlText("ImportSql", "Sources", "Travel.Api.Data"), [side], default)).Rows;
        Assert.IsTrue(merged.Count >= 2);
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "SuggestionVersion"), [missing]));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "SuggestionVersion"), [trip]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "SuggestionsSnapshot"), [missing, null, null]));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "SuggestionsSnapshot"), [trip, null, null]));
    }

    [TestMethod]
    public async Task Query_covers_feature_write_branches()
    {
        var (store, gateway, owner, trip, session) = await Open();
        var viewer = "22222222-2222-4222-8222-222222222222";
        var other = "33333333-3333-4333-8333-333333333333";
        await Seed(store, "user", null, new { id = viewer, display_name = "Viewer", is_owner = 0, created_at = Now }, viewer);
        await Seed(store, "user", null, new { id = other, display_name = "Other", is_owner = 0, created_at = Now }, other);
        await Seed(store, "member", trip, new { trip_id = trip, user_id = viewer, role = "viewer", created_at = Now }, trip, viewer);

        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "TripCreate"), [Id(), owner, Id(), "Nope", "family", null, null, Now, "family"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "TripCreate"), [Id(), "44444444-4444-4444-8444-444444444444", Id(), "Nope", "missing-user", null, null, Now, "missing-user"]));
        var created = await CreateTrip(gateway, owner, "created-trip");
                var replay = store.Snapshot().Where(item => item.Type == "command").Select(item => item.Data.Text("id")).First();
                Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "TripCreate"), [replay, owner, Id(), "Replay", "replay-slug", null, null, Now, "replay-slug"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Settings"), [Id(), owner, "55555555-5555-4555-8555-555555555555", "T", null, null, 1L, "{}", Now, trip, owner, trip, 1L]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Settings"), [Id(), owner, created, "T", null, null, 9L, "{}", Now, created, owner, created, 9L]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Settings"), [Id(), viewer, created, "T", null, null, 1L, "{}", Now, created, viewer, created, 1L]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Settings"), [Id(), owner, created, null, "2027-06-01", "2027-06-02", 1L, """{"timeZone":"UTC"}""", Now, created, owner, created, 1L]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Settings"), [Id(), owner, created, "Renamed", "2027-06-01", "2027-06-02", 2L, """{"budget":null}""", Now, created, owner, created, 2L]));
        Assert.AreEqual("Renamed", (await gateway.Query(SqlText("M03Sql", "Trip"), [owner, created], default)).First!.Value.Text("title"));

        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Lifecycle"), Lifecycle(owner, created, "trip_restore", 3L)));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Lifecycle"), Lifecycle(owner, created, "trip_archive", 3L)));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Lifecycle"), Lifecycle(owner, created, "trip_archive", null)));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Lifecycle"), Lifecycle(viewer, created, "trip_restore", null)));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Lifecycle"), Lifecycle(owner, created, "trip_restore", null)));

        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Member"), Member(viewer, trip, "member_add", other, "editor")));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Member"), Member(owner, trip, "member_add", "66666666-6666-4666-8666-666666666666", "editor")));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Member"), Member(owner, trip, "member_change", other, "editor")));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Member"), Member(owner, trip, "member_change", owner, "editor")));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Member"), Member(owner, trip, "member_add", other, "owner")));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Member"), Member(owner, trip, "member_add", other, "editor")));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Member"), Member(owner, trip, "member_change", owner, "editor")));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Member"), Member(other, trip, "member_remove", owner, "editor")));
        var guest = "77777777-7777-4777-8777-777777777771";
                await Seed(store, "user", null, new { id = guest, display_name = "Guest", is_owner = 0, created_at = Now }, guest);
                Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Member"), Member(other, trip, "member_add", guest, "viewer")));
                Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Member"), Member(other, trip, "member_remove", guest, "viewer")));

        var template = Id();
        var entries = """[{"id":"b","title":"Second","dayOffset":1,"sortOrder":2},{"id":"a","title":"First"}]""";
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "TemplateCreate"), [Id(), "77777777-7777-4777-8777-777777777777", template, "Template", entries, Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "TemplateCreate"), [Id(), other, template, "Template", null, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "TemplateEntries"), [template]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "TemplateUpdate"), [Id(), other, template, "Renamed template", entries, Now, template, other]));
        var ordered = (await gateway.Query(SqlText("M03Sql", "TemplateEntries"), [template], default)).Rows;
        Assert.AreEqual("a", ordered[0].Text("id"));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "TemplateUpdate"), [Id(), owner, template, "Stolen", null, Now, template, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "TemplateDelete"), [Id(), other, template, Now, Id(), other]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Clone"), [Id(), owner, Id(), template, "Clone", "clone-mismatch", null, null, Now, template, owner, "clone-mismatch"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Clone"), [Id(), other, Id(), Id(), "Missing", "clone-missing", null, null, Now, Id(), other, "clone-missing"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Clone"), [Id(), other, Id(), template, "Family", "family", null, null, Now, template, other, "family"]));
        var cloned = Id();
        var cloneCommand = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "Clone"), [cloneCommand, other, cloned, template, "Clone", "clone-ok", null, null, Now, template, other, "clone-ok"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "Clone"), [cloneCommand, other, Id(), template, "Again", "clone-again", null, null, Now, template, other, "clone-again"]));
        Assert.AreEqual(2, await Count(gateway, SqlText("M03Sql", "ClonedEntries"), [cloned]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M03Sql", "RollbackClone"), [trip, trip]));
        await gateway.Query(SqlText("TemplateItinerarySql", "SourceCreate"), [Id(), cloned], default);
        Assert.IsTrue(store.Snapshot().Any(item => item.Type == "template-itinerary" && item.TripId == cloned));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "RollbackClone"), [cloned, cloned]));
        Assert.IsFalse(store.Snapshot().Any(item => item.Type == "trip" && item.Id == ItemId("trip", cloned)));
        Assert.IsFalse(store.Snapshot().Any(item => item.Type == "template-itinerary" && item.TripId == cloned));
        Assert.AreEqual(1, await Count(gateway, SqlText("M03Sql", "TemplateDelete"), [Id(), other, template, Now, template, other]));

        Assert.AreEqual(0, await Count(gateway, Integration("Event"), [trip, "travel", "synthetic", "event", 1L, Now, "subject", "confirmed", "hash", "88888888-8888-4888-8888-888888888888"]));
        Assert.AreEqual(1, await Count(gateway, Integration("Event"), [trip, "travel", "synthetic", "event", 1L, Now, "subject", "confirmed", "hash", trip]));
        Assert.AreEqual(2L, (await gateway.Query(Integration("Event"), [trip, "travel", "synthetic", "event", 1L, Now, "subject", "confirmed", "hash", trip], default)).First!.Value.Number("attempts"));
        Assert.AreEqual(1, await Count(gateway, Integration("Event"), [trip, "travel", "synthetic", "later", 2L, Now, "subject", "updated", "hash-2", trip]));
        Assert.AreEqual("later", (await gateway.Query(Integration("State"), [trip, "travel", "synthetic", "subject"], default)).First!.Value.Text("event_id"));
        Assert.AreEqual(0, await Count(gateway, Integration("Fallback"), [trip, "travel", "synthetic", "manual", Now, "88888888-8888-4888-8888-888888888888"]));
        Assert.AreEqual(1, await Count(gateway, Integration("Fallback"), [trip, "travel", "synthetic", "manual", Now, trip]));
        Assert.AreEqual("manual", (await gateway.Query(Integration("ReadFallback"), [trip, "travel", "synthetic"], default)).First!.Value.Text("source"));
        Assert.AreEqual(1, await Count(gateway, Integration("Fallback"), [trip, "travel", "synthetic", "retried", Now, trip]));
        Assert.AreEqual(1, await Count(gateway, Integration("Revoke"), [trip, "travel", "synthetic", "credential", Now]));
        Assert.AreEqual(Now, (await gateway.Query(Integration("Revoke"), [trip, "travel", "synthetic", "credential", Future], default)).First!.Value.Text("revoked_at"));
        Assert.AreEqual(Now, (await gateway.Query(Integration("Revoked"), [trip, "synthetic", "credential"], default)).First!.Value.Text("revoked_at"));

        var entry = Id();
                Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "AddEntry"), [entry, trip, "note", "Title", "Body", Now, Now, trip, viewer]));
                Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "AddEntry"), [entry, trip, "note", "Title", "Body", Now, Now, trip, other]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "Entries"), [trip, "note", null]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Entries"), [trip, "other", null]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "Entry"), [trip, entry]));

        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryCreate", "Travel.Api.Data"), Itinerary(other, trip, "create-key", entry, "manual-key",
                    """{"title":"Synthetic","kind":"activity","status":"optional","dateOnly":true,"localDate":"2027-04-02","position":1}""")));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ScheduleWithSource"), Schedule(trip, other, "sourced", "source-key", "missing-source", true)));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Schedule"), Schedule(trip, viewer, "owner-only", "owner-key", null, false)));
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "ScheduleWithSource"), Schedule(trip, other, "sourced", "source-key", "manual", true)));
        Assert.AreEqual("manual", (await gateway.Query(SqlText("M07Sql", "ReminderSource"), [trip, "sourced"], default)).First!.Value.Text("source_key"));
                Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Schedule"), [Id(), trip, "other-key", "synthetic", "Body", Now, "other-key-idem", Now, Now, trip, other, trip, "different-key"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Schedule"), Schedule(trip, other, "fresh", "source-key", null, false)));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Schedule"), [Id(), trip, "mismatch", "synthetic", "Body", Now, "mismatch-key", Now, Now, trip, other, created, "mismatch"]));
        var plain = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "Schedule"), Schedule(trip, other, plain, "plain-key", null, false)));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ReminderSource"), [trip, plain]));
        var selected = (await gateway.Query(SqlText("M07Sql", "ReminderSources"), [trip, JsonSerializer.Serialize(new[] { plain, "sourced" })], default)).Rows;
        Assert.AreEqual(1, selected.Count);
        Assert.AreEqual(2, await Count(gateway, SqlText("M07Sql", "Due"), [Future, trip, trip, 10]));
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => gateway.Query(SqlText("M07Sql", "Due"), [Future, trip, trip, 0], default));

        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ClaimDue"), [Now, Now, Now, plain, trip, Past]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "ClaimDue"), [Now, Now, Now, plain, trip, Future]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ClaimDue"), [Now, Now, Now, plain, trip, Future]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Finish"), ["sent", null, Now, trip, plain, 9L]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "Finish"), ["failed", "synthetic", Now, trip, plain, 1L]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Retry"), [Now, Now, Now, plain, trip, Future, 9L, 9L, trip, other]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Retry"), [Now, Now, Now, plain, trip, Future, 1L, 1L, trip, viewer]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "Retry"), [Now, Now, Now, plain, trip, Future, null, null, trip, other]));

        var bare = Id();
        await Seed(store, "reminder", trip, new Dictionary<string, object?>
        {
            ["id"] = bare, ["trip_id"] = trip, ["key"] = "bare", ["state"] = "pending", ["due_at"] = null, ["attempts"] = 0, ["idempotency_key"] = "bare-key"
        }, trip, bare);
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "ClaimDue"), [Now, Now, Now, bare, trip, null]));
                Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "ClaimDue"), [Now, Now, Now, bare, trip, Future]));
        var interrupted = Id();
        await Seed(store, "reminder", trip, new Dictionary<string, object?>
        {
            ["id"] = interrupted, ["trip_id"] = trip, ["state"] = "submitting", ["claimed_at"] = Past, ["attempts"] = 1, ["idempotency_key"] = "interrupted-key",
            ["attempt_history"] = new Dictionary<string, object?> { ["1"] = Row(("state", "submitting"), ("failure", null)) }
        }, trip, interrupted);
        Assert.IsTrue(await Count(gateway, SqlText("M07Sql", "Interrupted"), [Now, Future, trip, trip]) >= 1);
        Assert.AreEqual("failed", store.Snapshot().Single(item => item.Data.OptionalText("id") == interrupted).Data.Text("state"));

        Assert.AreEqual(1, await Count(gateway, TripIt("SaveState"), Pad(16, "state-id", trip, other, "access", "token", "secret", Future, Now, 0L)));
        Assert.AreEqual(1, await Count(gateway, TripIt("SaveDraft"), [Id(), trip, other, "100", "{}", Now, Now, 0L, trip, other, trip, other, 0]));
        Assert.AreEqual(1, await Count(gateway, TripIt("DeleteDraft"), [trip, other, "100", 0L, trip, other, trip, other, 0]));
        Assert.AreEqual(1, await Count(gateway, TripIt("DeleteState"), ["state-id"]));
        Assert.AreEqual(0, await Count(gateway, TripIt("FinishRevocation"), [Id()]));
        Assert.AreEqual(0, await Count(gateway, TripIt("DeleteRequests"), [trip, other, 1L, Now]));
        Assert.AreEqual(0, await Count(gateway, TripIt("DeleteOwnerState"), [trip, other, 1L]));
        Assert.AreEqual(0, await Count(gateway, TripIt("DeleteOwnerDrafts"), [trip, other, 1L]));
        Assert.AreEqual(0, await Count(gateway, TripIt("CleanupOwner"), [trip, other, 1L]));
        Assert.AreEqual(1, await Count(gateway, TripIt("SaveRevocation"), [Id(), "binding", "token", "secret", Now]));
        Assert.AreEqual(0, await Count(gateway, TripIt("Complete"), Pad(24, Id(), Id(), trip, other)));
        Assert.AreEqual(1, await Count(gateway, TripIt("Revoke"), [Id(), "access", trip, other, Now, trip, other]));
    }

    [TestMethod]
    public async Task Query_covers_import_read_and_write_branches()
    {
        var (store, gateway, owner, trip, _) = await Open();
        var viewer = "22222222-2222-4222-8222-222222222222";
        await Seed(store, "user", null, new { id = viewer, display_name = "Viewer", is_owner = 0, created_at = Now }, viewer);
        await Seed(store, "member", trip, new { trip_id = trip, user_id = viewer, role = "viewer", created_at = Now }, trip, viewer);
        var import = SqlText("ImportSql", "Import", "Travel.Api.Data");
        var source = "99999999-9999-4999-8999-999999999999";
        var reservation = Id();
        var entry = Id();
        var document = Id();
        var payload = ValidImport(source, reservation, entry, document, "optional", false);

        Assert.AreEqual(0, await Count(gateway, import, [Id(), trip, "OTHER", owner, Now, payload]));
        Assert.AreEqual(0, await Count(gateway, import, [Id(), trip, "SG-TEST", viewer, Now, payload]));
        var ghost = Id();
        await Seed(store, "member", ghost, new { trip_id = ghost, user_id = owner, role = "owner", created_at = Now }, ghost, owner);
        Assert.AreEqual(0, await Count(gateway, import, [Id(), ghost, "SG-TEST", owner, Now, payload]));
        await Reject(gateway, import, trip, owner, """{"sources":{},"reservations":[],"itinerary":[],"documents":[],"conflicts":[],"transportation":[]}""");
        await Reject(gateway, import, trip, owner, """{"sources":[],"reservations":[],"itinerary":[],"documents":[],"conflicts":[],"transportation":[]}""");
        await Reject(gateway, import, trip, owner, """{"sources":[],"reservations":[],"itinerary":[],"documents":[],"conflicts":[],"transportation":[],"readiness":{"displayTimeZone":"UTC"}}""");
        await Reject(gateway, import, trip, owner, ValidImport(source, reservation, entry, document, "optional", false).Replace("\"sourceReference\":\"ref\"", "\"sourceReference\":\"mismatch\"", StringComparison.Ordinal));
        await Reject(gateway, import, trip, owner, ValidImport(source, reservation, entry, document, "confirmed", true));
        await Reject(gateway, import, trip, owner, """{"sources":[{"id":"s","status":"confirmed"}],"reservations":[],"itinerary":[],"documents":[],"conflicts":[],"transportation":[],"readiness":{"displayTimeZone":"UTC","dietaryRequirement":"x","suitableOptions":["y"],"entryRequirement":"z","entryStatus":"unverified"}}""");
        await Reject(gateway, import, trip, owner, """{"sources":[],"reservations":[{"id":"r","key":"r","status":"optional"}],"itinerary":[],"documents":[],"conflicts":[],"transportation":[],"readiness":{"displayTimeZone":"UTC","dietaryRequirement":"x","suitableOptions":["y"],"entryRequirement":"z","entryStatus":"unverified"}}""");
        await Reject(gateway, import, trip, owner, """{"sources":[],"reservations":[],"itinerary":[{"id":"e","key":"e","title":"E","status":"optional","sourceId":"s","sourceReference":"r","dateOnly":true}],"documents":[],"conflicts":[],"transportation":[],"readiness":{"displayTimeZone":"UTC","dietaryRequirement":"x","suitableOptions":["y"],"entryRequirement":"z","entryStatus":"unverified"}}""");
        await Reject(gateway, import, trip, owner, """{"sources":[],"reservations":[],"itinerary":[],"documents":[],"conflicts":[{"id":"c"}],"transportation":[],"readiness":{"displayTimeZone":"UTC","dietaryRequirement":"x","suitableOptions":["y"],"entryRequirement":"z","entryStatus":"unverified"}}""");
        await Seed(store, "document", trip, new { trip_id = trip, key = "doc", object_key = trip + ".doc", revision = 1 }, trip, "doc");
                await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(import, [Id(), trip, "SG-TEST", owner, Now, payload], default));
                foreach (var item in store.Snapshot().Where(item => item.Type == "document"))
                    Assert.IsTrue(await store.Commit([new CosmosWrite(item, true)], default));
        var importId = Id();
        await Seed(store, "import-id", null, new { id = importId, trip_id = trip }, importId);
                await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(import, [importId, trip, "SG-TEST", owner, Now, payload], default));
        Assert.AreEqual(1L, (await gateway.Query(import, [Id(), trip, "SG-TEST", owner, Now, payload], default)).First!.Value.Number("runs"));

        var readiness = (await gateway.Query(SqlText("ImportSql", "Readiness", "Travel.Api.Data"), [trip], default)).First!.Value;
        Assert.IsTrue(readiness.GetProperty("suitable_options").ValueKind == JsonValueKind.String);
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Itinerary", "Travel.Api.Data"), [trip]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEntry", "Travel.Api.Data"), [trip, entry, "arrive", entry]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Reservations", "Travel.Api.Data"), [trip]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Documents", "Travel.Api.Data"), [trip]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Document", "Travel.Api.Data"), [trip, "doc"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Transportation", "Travel.Api.Data"), [trip]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Conflicts", "Travel.Api.Data"), [trip]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "Itinerary"), [trip]));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Suggestions"), [trip, null, null]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Suggestions"), [trip, null, "absent-prompt"]));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "SuggestionPage"), [trip, null, null, 0L, ""]));

        await gateway.Query(SqlText("M07Sql", "Freshness"), [Id(), 1L, 30L, null, Now, trip, "hotel", owner], default);
        Assert.AreEqual(1L, (await gateway.Query(SqlText("ImportSql", "Readiness", "Travel.Api.Data"), [trip], default)).First!.Value.Number("source_stale"));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Freshness"), [Id(), 0L, 30L, Now, Now, trip, "hotel", viewer]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "UpdateSource", "Travel.Api.Data"), [Now, Now, trip, "missing", trip, owner]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "UpdateSource", "Travel.Api.Data"), [Now, Now, trip, "hotel", trip, owner]));

        var unmatched = await CreateTrip(gateway, owner, "unmatched");
        await Seed(store, "import", unmatched, new Dictionary<string, object?>
        {
            ["sources"] = new object?[] { Row(("id", "s"), ("key", "s"), ("reference", "s"), ("type", "synthetic"), ("status", "confirmed")) },
            ["reservations"] = Array.Empty<object?>(), ["conflicts"] = Array.Empty<object?>(),
            ["transportation"] = new object?[] { Row(("id", "t"), ("key", "t"), ("title", "Loose"), ("source_id", "missing"), ("reservation_id", "missing")) },
            ["documents"] = new object?[] { Row(("id", "d"), ("key", "loose"), ("title", "Loose")) },
            ["readiness"] = Row(("source_id", "missing"), ("display_time_zone", "UTC"))
        }, unmatched);
        var loose = (await gateway.Query(SqlText("ImportSql", "Transportation", "Travel.Api.Data"), [unmatched], default)).First!.Value;
        Assert.AreEqual(JsonValueKind.Null, loose.GetProperty("source_status").ValueKind);
        Assert.AreEqual(0L, loose.Number("reservation_conflict"));
        Assert.AreEqual(JsonValueKind.Null, (await gateway.Query(SqlText("ImportSql", "Readiness", "Travel.Api.Data"), [unmatched], default)).First!.Value.GetProperty("source_key").ValueKind);

        var badManual = await CreateTrip(gateway, owner, "bad-manual");
        await Seed(store, "manual-itinerary", badManual, new Dictionary<string, object?>
        {
            ["entries"] = Array.Empty<object?>(),
            ["source"] = Row(("id", "bad"), ("key", "manual"), ("reference", "other"), ("type", "manual"), ("status", "confirmed"))
        }, badManual);
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "ItineraryCreate", "Travel.Api.Data"), Itinerary(owner, badManual, "bad", Id(), "bad-key",
            """{"title":"Bad","status":"optional","dateOnly":true,"localDate":"2027-04-02"}""")));

        var confirmed = """{"title":"Confirmed","status":"confirmed","preserveConfirmed":false}""";
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, trip, entry, "arrive", 1L, confirmed.Replace("false", "true", StringComparison.Ordinal))));
        await gateway.Query(SqlText("M07Sql", "Freshness"), [Id(), 1L, 1L, Past, Now, trip, "hotel", owner], default);
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, trip, entry, "arrive", 2L, confirmed)));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, trip, entry, "arrive", 2L, confirmed.Replace("false", "true", StringComparison.Ordinal))));

        var pageTrip = await CreateTrip(gateway, owner, "page-edit");
        var pageEntry = Id();
        await Seed(store, "import-calendar-page", pageTrip, new Dictionary<string, object?>
        {
            ["shard"] = "00", ["page"] = 0,
            ["records"] = new Dictionary<string, object?> { ["page-key"] = Row(("draft_id", "legacy"), ("entry", Row(("id", pageEntry), ("key", "page-key"), ("title", "Old"), ("revision", 1), ("position", 1)))) }
        }, pageTrip, "00", "0");
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, pageTrip, pageEntry, "page-key", 1L,
            """{"title":"Page edit","status":"optional"}""")));
        Assert.AreEqual("Page edit", (await gateway.Query(SqlText("ImportSql", "Itinerary", "Travel.Api.Data"), [pageTrip], default)).First!.Value.Text("title"));

        var legacyTrip = await CreateTrip(gateway, owner, "legacy-edit");
        var legacyEntry = Id();
        await Seed(store, "import-calendar", legacyTrip, new Dictionary<string, object?>
        {
            ["itinerary"] = new object?[] { Row(("id", legacyEntry), ("key", "legacy-key"), ("title", "Legacy"), ("revision", 1), ("position", 1)) },
            ["sources"] = Array.Empty<object?>()
        }, legacyTrip);
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "ItineraryEdit", "Travel.Api.Data"), Edit(owner, legacyTrip, legacyEntry, "legacy-key", 1L,
            """{"title":"Legacy edit","status":"optional"}""")));
        Assert.AreEqual("Legacy edit", (await gateway.Query(SqlText("ImportSql", "Itinerary", "Travel.Api.Data"), [legacyTrip], default)).First!.Value.Text("title"));

        await Seed(store, "manual-reservation-source", trip, Row(("id", "manual-source"), ("key", "manual-reservation"), ("reference", "manual"), ("type", "manual"), ("status", "unverified")), trip);
        Assert.AreEqual(1, await Count(gateway, SqlText("M07Sql", "Freshness"), [Id(), 0L, 15L, Now, Now, trip, "manual-reservation", owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M07Sql", "Freshness"), [Id(), 0L, 15L, Now, Now, trip, "not-a-source", owner]));
    }

    [TestMethod]
    public async Task Query_covers_collaboration_branches()
    {
        var (store, gateway, owner, trip, session) = await Open();
        var other = "33333333-3333-4333-8333-333333333333";
        var purged = "44444444-4444-4444-8444-444444444444";
        await Seed(store, "user", null, new { id = other, display_name = "Other", is_owner = 0, created_at = Now }, other);
        await Seed(store, "user", null, new { id = purged, display_name = "Purged", is_owner = 0, created_at = Now }, purged);
        var message = Id();
        var key = "message-key";
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Create"), Message("message.create", trip, owner, key, message, 1L, "Synthetic body", "note")));
                Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Create"), Message("message.create", trip, owner, "conflict-key", Id(), 9L, "Conflict", "note")));
                Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Messages"), [trip, null, null]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Messages"), [trip, "note", null]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Message"), [trip, message]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Message"), [trip, Id()]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "EditMessage"), Message("message.edit", trip, owner, "edit-missing", Id(), 1L, "Missing", "note")));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "EditMessage"), Message("message.edit", trip, owner, "edit-key", message, 1L, "Edited", "note")));
        Assert.AreEqual("Edited", (await gateway.Query(SqlText("M04Sql", "Message"), [trip, message], default)).First!.Value.Text("body"));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "EditTrip"), [Id(), trip, owner, "trip.edit", "trip-key", "fingerprint", trip, 1L, Now, null, "Renamed trip", trip, 1L, trip, owner, TokenService.Hash(string.Join('\0', trip, owner, "trip-key"))]));
        Assert.IsTrue(await Count(gateway, SqlText("M04Sql", "History"), [trip]) >= 1);
        var conflict = (await gateway.Query(SqlText("M04Sql", "Conflicts"), [trip], default)).Rows.Single();
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Conflict"), [conflict.Text("command_id")]));
        await Seed(store, "collaboration", trip, Row(("id", "marker"), ("marker", "kept")), trip, owner, "marker-key");
        var markerItem = store.Snapshot().Single(item => item.Data.OptionalText("id") == "marker");
        await store.Commit([new CosmosWrite(markerItem with { Type = "collaboration-marker" })], default);
        Assert.AreEqual("probe", (await gateway.Query(SqlText("M04Sql", "Command"), [trip, owner, "marker-key", "probe"], default)).First!.Value.Text("marker"));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Command"), [trip, owner, key, TokenService.Hash(string.Join('\0', trip, owner, key))]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Command"), [trip, owner, "absent", "probe"]));

        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentityLink"), [Id(), owner, "oidc", TokenService.Hash("subject"), Now, "oidc", TokenService.Hash("subject"), owner, "oidc"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentityLink"), [Id(), owner, "oidc", TokenService.Hash("subject"), Now, "oidc", TokenService.Hash("subject"), owner, "oidc"]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentityLink"), [Id(), "55555555-5555-4555-8555-555555555555", "other", TokenService.Hash("other"), Now, "other", TokenService.Hash("other"), "55555555-5555-4555-8555-555555555555", "other"]));
        var identities = (await gateway.Query(SqlText("M04Sql", "Identity"), ["oidc", TokenService.Hash("subject"), other, "oidc"], default)).Rows;
        Assert.AreEqual(owner, identities[0].Text("user_id"));
        await Seed(store, "identity", null, new { id = "other-link", user_id = other, provider = "oidc", subject_hash = TokenService.Hash("other-subject"), linked_at = Now }, "other-link");
        var ordered = (await gateway.Query(SqlText("M04Sql", "Identity"), ["oidc", TokenService.Hash("other-subject"), owner, "oidc"], default)).Rows;
        Assert.AreEqual("other-link", ordered[0].Text("id"));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "Identities"), [owner]));
        var signed = Id();
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentitySignIn"), [signed, TokenService.Hash("missing"), TokenService.Hash("csrf"), Future, Now, "missing", "missing", signed, TokenService.Hash("missing")]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentitySignIn"), [signed, TokenService.Hash("signed"), TokenService.Hash("csrf"), Future, Now, "oidc", TokenService.Hash("subject"), signed, TokenService.Hash("signed")]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentitySignIn"), [Id(), TokenService.Hash("again"), TokenService.Hash("csrf2"), Future, Now, "oidc", TokenService.Hash("subject"), signed, TokenService.Hash("again")]));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "IdentitySignIn"), [Id(), TokenService.Hash("signed"), TokenService.Hash("csrf3"), Future, Now, "oidc", TokenService.Hash("subject"), Id(), TokenService.Hash("signed")]));

        var freshFlow = TokenService.NewToken();
                Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "ContinuationCreate"), [TokenService.Hash(freshFlow), owner, "fresh-provider", session, Future, Now, owner, "fresh-provider", session, owner, Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentityUnlink"), [Id(), owner, "fresh-provider", Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentityLink"), [Id(), other, "fresh-provider", TokenService.Hash("fresh"), Now, "fresh-provider", TokenService.Hash("fresh"), other, "fresh-provider"]));
                Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentityUnlink"), [Id(), other, "fresh-provider", Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentityLink"), [Id(), other, "fresh-provider", TokenService.Hash("fresh-again"), Now, "fresh-provider", TokenService.Hash("fresh-again"), other, "fresh-provider"]));
                var otherGeneration = store.Snapshot().Single(item => item.Type == "oidc-generation" && item.Data.Text("user_id") == other).Data.Text("generation");
                Assert.AreEqual(1L, (await gateway.Query(SqlText("M04Sql", "IdentityUnlink"), [otherGeneration, other, "fresh-provider", Now], default)).First!.Value.Number("linked"));
        Assert.AreEqual(1, await Count(gateway, SqlText("M04Sql", "IdentityUnlink"), [Id(), other, "fresh-provider", Now]));

        await Complete(gateway, owner, session, "link-provider", TokenService.Hash("linked-subject"), false);
        await Seed(store, "identity", null, new { id = "conflict-link", user_id = other, provider = "conflict-provider", subject_hash = TokenService.Hash("conflict-subject"), linked_at = Now }, "conflict-link");
        Assert.AreEqual("conflict", await Complete(gateway, owner, session, "conflict-provider", TokenService.Hash("conflict-subject"), true));
        await gateway.Query(SqlText("M04Sql", "IdentityLink"), [Id(), owner, "own-provider", TokenService.Hash("own-subject"), Now, "own-provider", TokenService.Hash("own-subject"), owner, "own-provider"], default);
        Assert.AreEqual("linked", await Complete(gateway, owner, session, "own-provider", TokenService.Hash("own-subject"), true));

        var grant = Id();
        var hash = TokenService.Hash("grant");
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Grant"), [grant, owner, trip, session, hash, "read", Now, Future, owner, trip, session, owner, Now]));
        var index = store.Snapshot().Single(item => item.Type == "grant-token");
        Assert.IsTrue(await store.Commit([new CosmosWrite(index, true)], default));
        Assert.AreEqual(owner, (await gateway.Query(SqlText("McpSql", "Authenticate"), [hash, Now, Now], default)).First!.Value.Text("actor_id"));
        var issuer = "https://issuer.test/synthetic";
        var subject = TokenService.Hash("external");
        await Seed(store, "grant", trip, new Dictionary<string, object?>
        {
            ["id"] = "expired", ["actor_id"] = owner, ["trip_id"] = trip, ["session_id"] = session, ["token_hash"] = TokenService.Hash("expired"),
            ["expires_at"] = Past, ["revoked_at"] = null, ["external_issuer"] = issuer, ["external_subject_hash"] = subject
        }, "expired");
        var bound = Id();
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "GrantBound"), [bound, owner, trip, session, TokenService.Hash("bound"), "read", Now, Future, owner, trip, session, owner, Now, issuer, subject, issuer, subject, Now, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "GrantBound"), [Id(), owner, trip, session, TokenService.Hash("blocked"), "read", Now, Future, owner, trip, session, owner, Now, issuer, subject, issuer, subject, Now, Now]));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Bind"), [issuer, subject, Now, grant, owner, session, Now, Now, issuer, subject, Now, Now]));
        var replacement = Id();
        await gateway.Query(SqlText("McpSql", "Grant"), [replacement, owner, trip, session, TokenService.Hash("replacement"), "read", Now, Future, owner, trip, session, owner, Now], default);
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Bind"), [issuer, subject, Now, replacement, owner, session, Now, Now, issuer, subject, Now, Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Unbind"), [bound, owner, session, Now, Now]));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Bind"), [issuer, subject, Now, replacement, owner, session, Now, Now, issuer, subject, Now, Now]));

        var approval = Id();
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Command"), Mcp(owner, trip, "travel.update_trip", "mismatch", null, "Trip", 9L, "approve")));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Command"), Mcp(owner, trip, "travel.update_trip", "same", null, "Renamed trip", 2L, "approve")));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Command"), Mcp(owner, trip, "travel.update_trip", "changed", null, "Changed", 3L, "approve")));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Command"), Mcp(owner, trip, "travel.approve_action", "approve", approval, null, null, "approve", "book", "target")));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Command"), Mcp(owner, trip, "travel.approve_action", "approve-again", approval, null, null, "approve", "book", "target")));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Command"), Mcp(owner, trip, "travel.external_action", "effect", approval, null, null, "approve", "book", "target")));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Command"), Mcp(owner, trip, "travel.approve_action", "reject", null, null, null, "reject", "book", "other")));
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Command"), Mcp(owner, trip, "travel.unknown", "unknown", null, null, null, "approve")));
        await Seed(store, "member", "66666666-6666-4666-8666-666666666666", new { trip_id = "66666666-6666-4666-8666-666666666666", user_id = owner, role = "owner" }, "66666666-6666-4666-8666-666666666666", owner);
        Assert.AreEqual(0, await Count(gateway, SqlText("McpSql", "Command"), Mcp(owner, "66666666-6666-4666-8666-666666666666", "travel.update_trip", "ghost", null, "Ghost", 1L, "approve")));
        Assert.AreEqual(1, await Count(gateway, SqlText("McpSql", "Find"), [owner, trip, "changed"]));

        Assert.IsTrue((await gateway.Query(SqlText("M04Sql", "PurgeTarget"), [owner, trip, owner], default)).First!.Value.Boolean("exists_user"));
        Assert.IsFalse((await gateway.Query(SqlText("M04Sql", "PurgeTarget"), [Id(), trip, Id()], default)).First!.Value.Boolean("exists_user"));
        Assert.AreEqual(1, (await gateway.Query(SqlText("M04Sql", "PurgeCandidates"), [trip, owner], default)).Rows.Count > 0 ? 1 : 0);
        var purgeKey = "purge-key";
        var purgeId = Id();
        await Seed(store, "collaboration", trip, Row(("id", purgeId), ("key", purgeKey), ("status", "conflicted"), ("actor_id", purged)), trip, purged, purgeKey);
        await Seed(store, "conflict", trip, Row(("id", Id()), ("command_id", purgeId), ("trip_id", trip)), Id());
        var tooMany = JsonSerializer.Serialize(Enumerable.Range(0, 41).Select(index => new { id = index.ToString(), key = "k" + index, hash = "h" }));
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.Query(SqlText("M04Sql", "Purge"), Purge(owner, trip, purged, tooMany), default));
        Assert.AreEqual(0L, (await gateway.Query(SqlText("M04Sql", "Purge"), Purge(owner, trip, purged, JsonSerializer.Serialize(new[] { new { id = purgeId, key = purgeKey, hash = "bad" } })), default)).First!.Value.Number("purged"));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "Purge"), Purge(purged, trip, purged, JsonSerializer.Serialize(new[] { new { id = purgeId, key = purgeKey, hash = TokenService.Hash(string.Join('\0', trip, purged, purgeKey)) } }))));
        Assert.IsTrue((await gateway.Query(SqlText("M04Sql", "PurgeRemaining"), [trip, purged, trip, owner, purged, trip, purged], default)).First!.Value.Boolean("remaining"));
        Assert.AreEqual(1L, (await gateway.Query(SqlText("M04Sql", "Purge"), Purge(owner, trip, purged, JsonSerializer.Serialize(new[] { new { id = purgeId, key = purgeKey, hash = TokenService.Hash(string.Join('\0', trip, purged, purgeKey)) } })), default)).First!.Value.Number("purged"));
        var plainId = Id();
        await Seed(store, "collaboration", trip, Row(("id", plainId), ("key", "plain"), ("status", "applied"), ("actor_id", purged)), trip, purged, "plain");
        Assert.AreEqual(1L, (await gateway.Query(SqlText("M04Sql", "Purge"), Purge(owner, trip, purged, JsonSerializer.Serialize(new[] { new { id = plainId, key = "plain", hash = TokenService.Hash(string.Join('\0', trip, purged, "plain")) } })), default)).First!.Value.Number("purged"));
        Assert.IsFalse((await gateway.Query(SqlText("M04Sql", "PurgeRemaining"), [trip, purged, trip, owner, purged, trip, purged], default)).First!.Value.Boolean("remaining"));
        Assert.AreEqual(0, await Count(gateway, SqlText("M04Sql", "PurgeRemaining"), [trip, owner, trip, owner, owner, trip, owner]));
    }

    [TestMethod]
    public async Task Query_covers_import_review_branches()
    {
        var (store, gateway, owner, trip, _) = await Open();
        var viewer = "22222222-2222-4222-8222-222222222222";
        await Seed(store, "user", null, new { id = viewer, display_name = "Viewer", is_owner = 0, created_at = Now }, viewer);
        var draft = Id();
        var payload = ValidImport(Id(), Id(), Id(), Id(), "optional", false);
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Preview", "Travel.Api.Data"), [draft, trip, owner, "SG-TEST", "synthetic", Now, Now, payload, trip, viewer]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Draft", "Travel.Api.Data"), [trip, draft]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Preview", "Travel.Api.Data"), [draft, trip, owner, "OTHER", "synthetic", Now, Now, payload, trip, owner]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Draft", "Travel.Api.Data"), [trip, draft]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Existing", "Travel.Api.Data"), [trip]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, payload, trip, draft, 9L, trip, owner]));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, payload, trip, draft, 1L, trip, owner]));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), trip, draft, owner, 2L, "commit", "confirmed")));

        var synthetic = await CreateTrip(gateway, owner, "synthetic-review");
        var syntheticDraft = await Preview(gateway, synthetic, owner, "SG-TEST", "synthetic", payload);
        await gateway.Query(SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, payload, synthetic, syntheticDraft, 1L, synthetic, owner], default);
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), synthetic, syntheticDraft, owner, 2L, "commit", "confirmed")));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Existing", "Travel.Api.Data"), [synthetic]));
        var committed = (await gateway.Query(SqlText("ImportSql", "Draft", "Travel.Api.Data"), [synthetic, syntheticDraft], default)).First!.Value;
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), synthetic, syntheticDraft, owner, committed.Number("revision"), "rollback", "committed")));
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Existing", "Travel.Api.Data"), [synthetic]));

        await gateway.Query(SqlText("ImportSql", "Import", "Travel.Api.Data"), [Id(), synthetic, "SG-TEST", owner, Now, payload], default);
        var existingDraft = await Preview(gateway, synthetic, owner, "SG-TEST", "synthetic", payload);
        await gateway.Query(SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, payload, synthetic, existingDraft, 1L, synthetic, owner], default);
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), synthetic, existingDraft, owner, 2L, "commit", "confirmed")));
        var existingCommitted = (await gateway.Query(SqlText("ImportSql", "Draft", "Travel.Api.Data"), [synthetic, existingDraft], default)).First!.Value;
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), synthetic, existingDraft, owner, existingCommitted.Number("revision"), "rollback", "committed")));

        var mismatch = await CreateTrip(gateway, owner, "mismatch");
        var mismatchDraft = await CommitSynthetic(gateway, mismatch, owner, payload);
        await gateway.Query(SqlText("M07Sql", "Freshness"), [Id(), 1L, 10L, null, Now, mismatch, "hotel", owner], default);
        var mismatchRow = (await gateway.Query(SqlText("ImportSql", "Draft", "Travel.Api.Data"), [mismatch, mismatchDraft], default)).First!.Value;
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), mismatch, mismatchDraft, owner, mismatchRow.Number("revision"), "rollback", "committed")));

        var readinessTrip = await CreateTrip(gateway, owner, "readiness-mismatch");
        var readinessDraft = await CommitSynthetic(gateway, readinessTrip, owner, payload);
        var imported = store.Snapshot().Single(item => item.Type == "import" && item.TripId == readinessTrip);
        var changed = JsonSerializer.Deserialize<Dictionary<string, object?>>(imported.Data.GetRawText())!;
        changed["readiness"] = Row(("display_time_zone", "Asia/Singapore"));
        Assert.IsTrue(await store.Commit([new CosmosWrite(imported with { Data = JsonSerializer.SerializeToElement(changed) })], default));
        var readinessRevision = (await gateway.Query(SqlText("ImportSql", "Draft", "Travel.Api.Data"), [readinessTrip, readinessDraft], default)).First!.Value.Number("revision");
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), readinessTrip, readinessDraft, owner, readinessRevision, "rollback", "committed")));

        var itineraryTrip = await CreateTrip(gateway, owner, "itinerary-mismatch");
        var itineraryDraft = await CommitSynthetic(gateway, itineraryTrip, owner, payload);
        var itineraryImport = store.Snapshot().Single(item => item.Type == "import" && item.TripId == itineraryTrip);
        var itineraryData = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(itineraryImport.Data.GetRawText())!;
        var itineraryItems = itineraryData["itinerary"].EnumerateArray().Select(item => JsonSerializer.Deserialize<Dictionary<string, object?>>(item.GetRawText())!).ToArray();
        itineraryItems[0]["title"] = "Changed";
        var replaced = itineraryData.ToDictionary(pair => pair.Key, pair => (object?)JsonSerializer.Deserialize<object>(pair.Value.GetRawText()));
        replaced["itinerary"] = itineraryItems;
        Assert.IsTrue(await store.Commit([new CosmosWrite(itineraryImport with { Data = JsonSerializer.SerializeToElement(replaced) })], default));
        var itineraryRevision = (await gateway.Query(SqlText("ImportSql", "Draft", "Travel.Api.Data"), [itineraryTrip, itineraryDraft], default)).First!.Value.Number("revision");
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), itineraryTrip, itineraryDraft, owner, itineraryRevision, "rollback", "committed")));

        var reservationTrip = await CreateTrip(gateway, owner, "reservation-mismatch");
        var reservationDraft = await CommitSynthetic(gateway, reservationTrip, owner, payload);
        var reservationImport = store.Snapshot().Single(item => item.Type == "import" && item.TripId == reservationTrip);
        var reservationData = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(reservationImport.Data.GetRawText())!;
        var reservationItems = reservationData["reservations"].EnumerateArray().Select(item => JsonSerializer.Deserialize<Dictionary<string, object?>>(item.GetRawText())!).ToArray();
        reservationItems[0]["title"] = "Changed reservation";
        var reservationReplaced = reservationData.ToDictionary(pair => pair.Key, pair => (object?)JsonSerializer.Deserialize<object>(pair.Value.GetRawText()));
        reservationReplaced["reservations"] = reservationItems;
        Assert.IsTrue(await store.Commit([new CosmosWrite(reservationImport with { Data = JsonSerializer.SerializeToElement(reservationReplaced) })], default));
        var reservationRevision = (await gateway.Query(SqlText("ImportSql", "Draft", "Travel.Api.Data"), [reservationTrip, reservationDraft], default)).First!.Value.Number("revision");
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), reservationTrip, reservationDraft, owner, reservationRevision, "rollback", "committed")));

        var manualTrip = await CreateTrip(gateway, owner, "manual-mismatch");
        var manualDraft = await CommitSynthetic(gateway, manualTrip, owner, payload);
        var manualReservation = store.Snapshot().Single(item => item.Type == "import" && item.TripId == manualTrip).Data.GetProperty("reservations")[0].GetProperty("id").GetString()!;
        await Seed(store, "manual-reservation", manualTrip, Row(("id", manualReservation), ("revision", 2)), manualTrip, manualReservation);
        var manualRevision = (await gateway.Query(SqlText("ImportSql", "Draft", "Travel.Api.Data"), [manualTrip, manualDraft], default)).First!.Value.Number("revision");
        Assert.AreEqual(0, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), manualTrip, manualDraft, owner, manualRevision, "rollback", "committed")));

        var calendar = await CreateTrip(gateway, owner, "calendar");
        await Seed(store, "import-records", calendar, new Dictionary<string, object?>
        {
            ["records"] = new Dictionary<string, object?> { ["cal-1"] = Row(("draft_id", "old"), ("entry", Row(("id", "old"), ("key", "cal-1")))) }
        }, calendar);
        await Seed(store, "import-calendar", calendar, new Dictionary<string, object?>
        {
            ["itinerary"] = new object?[] { Row(("id", "old-cal"), ("key", "cal-1"), ("title", "Old calendar")) },
            ["sources"] = Array.Empty<object?>()
        }, calendar);
        var calendarPayload = CalendarPayload("cal-new", "src-new");
        var first = await Preview(gateway, calendar, owner, "ICAL", "icalendar", calendarPayload);
        Assert.AreEqual("import_page_limit", (await gateway.Query(SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, CalendarPayload("28huge", "src-huge", new string('x', 270000)), calendar, first, 1L, calendar, owner], default)).First!.Value.Text("error"));
        await Seed(store, "import-calendar-page", calendar, new Dictionary<string, object?>
        {
            ["shard"] = "5", ["page"] = 0,
            ["records"] = Enumerable.Range(0, 8).ToDictionary(index => "full-" + index, _ => (object?)Row(("draft_id", "full")))
        }, calendar, "5", "0");
        var fullPage = store.Snapshot().Single(item => item.Type == "import-calendar-page" && item.TripId == calendar && item.Data.Text("shard") == "5");
        await store.Commit([new CosmosWrite(fullPage with { Id = "5:1" }, true)], default);
        await store.Commit([new CosmosWrite(fullPage with { Id = "5:1", ETag = null })], default);
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Confirm", "Travel.Api.Data"),
            ["""[{"conflictId":"duplicate:28item","choice":"accept-import"}]""", Now, CalendarPayload("28item", "src-28"), calendar, first, 1L, calendar, owner]));
        var confirmed = (await gateway.Query(SqlText("ImportSql", "Draft", "Travel.Api.Data"), [calendar, first], default)).First!.Value;
        await gateway.Query(SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, calendarPayload, calendar, Id(), 1L, calendar, owner], default);
        var secondPreview = await Preview(gateway, calendar, owner, "ICAL", "icalendar", calendarPayload);
        await gateway.Query(SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, calendarPayload, calendar, secondPreview, 1L, calendar, owner], default);
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), calendar, secondPreview, owner, 2L, "commit", "confirmed")));
        Assert.IsTrue((await gateway.Query(SqlText("ImportSql", "Known", "Travel.Api.Data"), [calendar], default)).Rows.Count > 0);
        await Seed(store, "import-calendar-page", calendar, new { shard = "9", page = 1 }, calendar, "9", "1");
        await Seed(store, "import-calendar-page", calendar, new Dictionary<string, object?> { ["shard"] = "9", ["page"] = 2, ["records"] = new Dictionary<string, object?> { ["gone"] = null } }, calendar, "9", "2");
        Assert.IsTrue((await gateway.Query(SqlText("ImportSql", "Known", "Travel.Api.Data"), [calendar], default)).Rows.Count > 0);
        Assert.IsTrue((await gateway.Query(SqlText("ImportSql", "Itinerary", "Travel.Api.Data"), [calendar], default)).Rows.Count > 0);
        var committedCalendar = (await gateway.Query(SqlText("ImportSql", "Draft", "Travel.Api.Data"), [calendar, secondPreview], default)).First!.Value;
        var records = store.Snapshot().Single(item => item.Type == "import-records" && item.TripId == calendar);
        var recordData = JsonSerializer.Deserialize<Dictionary<string, object?>>(records.Data.GetRawText())!;
        recordData["records"] = new Dictionary<string, object?> { ["legacy-owned"] = Row(("draft_id", secondPreview), ("entry", Row(("id", "legacy"), ("key", "legacy-owned")))) };
        Assert.IsTrue(await store.Commit([new CosmosWrite(records with { Data = JsonSerializer.SerializeToElement(recordData) })], default));
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), calendar, secondPreview, owner, committedCalendar.Number("revision"), "rollback", "committed")));

        var replaceTrip = await CreateTrip(gateway, owner, "replace");
        var firstPayload = CalendarPayload("replace-key", "src-replace");
        var firstDraft = await Preview(gateway, replaceTrip, owner, "ICAL", "icalendar", firstPayload);
        await gateway.Query(SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, firstPayload, replaceTrip, firstDraft, 1L, replaceTrip, owner], default);
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), replaceTrip, firstDraft, owner, 2L, "commit", "confirmed")));
        var secondPayload = CalendarPayload("replace-key", "src-replace-2", knownOwner: firstDraft);
        var secondDraft = await Preview(gateway, replaceTrip, owner, "ICAL", "icalendar", secondPayload);
        await gateway.Query(SqlText("ImportSql", "Confirm", "Travel.Api.Data"),
            ["""[{"conflictId":"duplicate:replace-key","choice":"accept-import"}]""", Now, secondPayload, replaceTrip, secondDraft, 1L, replaceTrip, owner], default);
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), replaceTrip, secondDraft, owner, 2L, "commit", "confirmed")));
        var secondCommitted = (await gateway.Query(SqlText("ImportSql", "Draft", "Travel.Api.Data"), [replaceTrip, secondDraft], default)).First!.Value;
        Assert.AreEqual(1, await Count(gateway, SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), replaceTrip, secondDraft, owner, secondCommitted.Number("revision"), "rollback", "committed")));
        _ = confirmed;
    }

    private static async Task<string> Complete(CosmosGateway gateway, string owner, string session, string provider, string subject, bool existing)
    {
        var flow = TokenService.NewToken();
        var continuation = TokenService.Hash(flow);
        await gateway.Query(SqlText("M04Sql", "ContinuationCreate"), [continuation, owner, provider, session, Future, Now, owner, provider, session, owner, Now], default);
        if (!existing)
            await gateway.Query(SqlText("M04Sql", "ContinuationBind"), [subject, Id(), Future, continuation, owner, provider, session, Now, owner, provider], default);
        else
            await gateway.Query(SqlText("M04Sql", "ContinuationBind"), [subject, Id(), Future, continuation, owner, provider, session, Now, owner, provider], default);
        return (await gateway.Query(SqlText("M04Sql", "ContinuationComplete"), [Now, provider, subject, owner, provider, subject, owner, provider, continuation, owner, provider, session, subject, Now, session, owner, Now, owner, provider], default)).First!.Value.Text("result");
    }

    private static async Task<string> Preview(CosmosGateway gateway, string trip, string owner, string fixture, string source, string payload)
    {
        var draft = Id();
        Assert.AreEqual(1, (await gateway.Query(SqlText("ImportSql", "Preview", "Travel.Api.Data"), [draft, trip, owner, fixture, source, Now, Now, payload, trip, owner], default)).Rows.Count);
        return draft;
    }

    private static async Task<string> CommitSynthetic(CosmosGateway gateway, string trip, string owner, string payload)
    {
        var draft = await Preview(gateway, trip, owner, "SG-TEST", "synthetic", payload);
        await gateway.Query(SqlText("ImportSql", "Confirm", "Travel.Api.Data"), [null, Now, payload, trip, draft, 1L, trip, owner], default);
        Assert.AreEqual(1, (await gateway.Query(SqlText("ImportSql", "Command", "Travel.Api.Data"), Command(Id(), trip, draft, owner, 2L, "commit", "confirmed"), default)).Rows.Count);
        return draft;
    }

    private static async Task Reject(CosmosGateway gateway, string sql, string trip, string owner, string payload)
        {
            try
            {
                var result = await gateway.Query(sql, [Id(), trip, "SG-TEST", owner, Now, payload], default);
                Assert.Fail("expected DataUnavailableException but got " + result.Rows.Count + " rows");
            }
            catch (DataUnavailableException)
            {
            }
            catch (Exception exception) when (exception is not AssertFailedException)
            {
                Assert.Fail(exception.GetType().Name + ": " + exception.Message);
            }
        }

    private static async Task<(CosmosGatewayTests.FakeCosmosStore Store, CosmosGateway Gateway, string Owner, string Trip, string Session)> Open()
    {
        var store = new CosmosGatewayTests.FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        var trip = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
        var session = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
        var row = await gateway.Query(Sql.Bootstrap, [Id(), owner, trip, TokenService.Hash("recovery"), TokenService.Hash("session"), session, TokenService.Hash("csrf"),
            "Synthetic owner", Future, Future, "Synthetic trip", "family", TokenService.Hash("recovery"), Now], default);
        Assert.IsNotNull(row.First);
        return (store, gateway, owner, trip, session);
    }

    private static async Task<string> CreateTrip(CosmosGateway gateway, string owner, string slug)
    {
        var trip = Id();
        Assert.AreEqual(1, (await gateway.Query(SqlText("M03Sql", "TripCreate"), [Id(), owner, trip, slug, slug, "2027-05-01", "2027-05-02", Now, slug], default)).Rows.Count, slug);
        return trip;
    }

    private static async Task<int> Count(CosmosGateway gateway, string sql, object?[] args) => (await gateway.Query(sql, args, default)).Rows.Count;

    private static async Task Seed(CosmosGatewayTests.FakeCosmosStore store, string type, string? trip, object data, params string[] keys)
    {
        var item = new CosmosItem(ItemId(type, keys), type, trip, JsonSerializer.SerializeToElement(data));
        Assert.IsTrue(await store.Commit([new CosmosWrite(item)], default), type);
    }

    private static string ItemId(string type, params string[] keys) =>
        type + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', keys)))).ToLowerInvariant();

    private static string Id() => TokenService.NewId();
    private static string SqlText(string type, string field, string space = "Travel.Api") =>
        (string)typeof(CosmosGateway).Assembly.GetType(space + "." + type)!.GetField(field, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
    private static string TripIt(string field) => SqlText("TripItSql", field, "Travel.Api.Data");
    private static string Integration(string field) => SqlText("IntegrationSql", field, "Travel.Api.Data");
    private static Dictionary<string, object?> Row(params (string Key, object? Value)[] fields) => fields.ToDictionary(field => field.Key, field => field.Value);
    private static object?[] Pad(int count, params object?[] head)
    {
        var args = new object?[count];
        Array.Fill(args, "synthetic");
        for (var index = 0; index < head.Length; index++) args[index] = head[index];
        return args;
    }

    private static object?[] Lifecycle(string actor, string trip, string operation, long? revision) =>
        [Id(), operation, actor, trip, revision, Now, trip, actor, revision, trip, revision, trip, operation == "trip_archive" ? 1 : 0, operation == "trip_archive" ? 1 : 0];

    private static object?[] Member(string actor, string trip, string operation, string target, string role) =>
        [Id(), operation, actor, trip, target, role, Now, trip, actor, target, operation, trip, target, operation, trip, target, operation, role, trip, target, trip];

    private static object?[] Schedule(string trip, string actor, string id, string key, string? source, bool sourced) =>
        sourced
            ? [id, trip, key, "synthetic", "Body", Now, key + "-idem", Now, Now, trip, actor, trip, key, source]
            : [id, trip, key, "synthetic", "Body", Now, key + "-idem", Now, Now, trip, actor, trip, key];

    private static object?[] Itinerary(string actor, string trip, string key, string entry, string entryKey, string payload) =>
        [Id(), trip, actor, key, "fingerprint", entry, entryKey, Id(), payload, Now, trip, actor, trip, entry, entryKey, entryKey, entry, trip, actor, key];

    private static object?[] Edit(string actor, string trip, string entry, string entryKey, long revision, string payload) =>
        [Id(), trip, actor, "edit-" + entry + revision, "fingerprint", entry, entryKey, revision, payload, Now, trip, actor, trip, entry, revision, trip, actor, "edit-" + entry + revision];

    private static object?[] Message(string operation, string trip, string actor, string key, string resource, long revision, string body, string kind)
    {
        var hash = TokenService.Hash(string.Join('\0', trip, actor, key));
        return operation == "message.edit"
            ? [Id(), trip, actor, operation, key, "fingerprint", resource, revision, Now, kind, body, trip, resource, revision, trip, actor, trip, resource, hash]
            : [Id(), trip, actor, operation, key, "fingerprint", resource, revision, Now, kind, body, revision, trip, revision, trip, actor, hash];
    }

    private static object?[] Mcp(string actor, string trip, string tool, string key, string? approval, string? title, object? revision, string decision, string? action = null, string? target = null) =>
        [Id(), actor, trip, tool, key, "fingerprint", approval, action, target, title, revision, Now, Future, decision, trip, actor, tool, tool, trip, revision, tool, approval, actor, trip, action, target, Now];

    private static object?[] Purge(string actor, string trip, string user, string selections) =>
        [Id(), trip, actor, user, Now, selections, selections, trip, user, trip, actor, user, trip, user];

    private static object?[] Command(string id, string trip, string draft, string actor, long revision, string kind, string state) =>
        [id, trip, draft, actor, revision, kind, Now, draft, trip, revision, state, trip, actor, draft, trip, draft, trip, trip, draft, trip, draft];

    private static string ValidImport(string source, string reservation, string entry, string document, string reservationStatus, bool conflict) =>
        JsonSerializer.Serialize(new
        {
            sources = new[] { new { id = source, key = "hotel", reference = "ref", type = "synthetic", status = "confirmed", checkedAt = Now, url = "https://example.test", DisplayTimeZone = "UTC" } },
            reservations = new[] { new { id = reservation, key = "stay", title = "Stay", category = "hotel", reference = "R", status = reservationStatus, sourceId = source, sourceReference = conflict ? "ref" : "ref", startsAtUtc = "2027-04-02T00:00:00Z", timeZone = "UTC" } },
            itinerary = new[] { new { id = entry, key = "arrive", title = "Arrive", kind = "arrival", status = "optional", sourceId = source, sourceReference = "ref", dateOnly = false, startsAtUtc = "2027-04-02T00:00:00Z", timeZone = "UTC", position = 1 } },
            documents = new[] { new { id = document, key = "doc", title = "Doc", mediaType = "text/plain", status = "unverified", sourceId = source, sourceReference = "ref" } },
            conflicts = conflict ? new object[] { new { id = "conflict", targetId = reservation, sourceId = source, otherSourceId = source, detail = "Synthetic conflict" } } : Array.Empty<object>(),
            transportation = new[] { new { id = "leg", key = "leg", title = "Transfer", sourceId = source, sourceReference = "ref", reservationId = reservation, origin = "A", destination = "B", startsAtUtc = "2027-04-02T01:00:00Z", endsAtUtc = "2027-04-02T02:00:00Z", timeZone = "UTC", bufferMinutes = 10, requiredBufferMinutes = 20, status = "unverified" } },
            readiness = new { displayTimeZone = "UTC", dietaryRequirement = "none", suitableOptions = new[] { "synthetic" }, entryRequirement = "none", entryStatus = "unverified", sourceId = source, sourceReference = "ref" }
        });

    private static string CalendarPayload(string key, string source, string? title = null, string? knownOwner = null) =>
        JsonSerializer.Serialize(new
        {
            itinerary = new[] { new { key, id = key, title = title ?? "Calendar", kind = "activity", status = "optional", sourceId = source, sourceReference = "ical", dateOnly = true, localDate = "2027-04-02", position = 1 } },
            sources = new[] { new { id = source, key = "icalendar", reference = "ical", type = "calendar", status = "unverified" } },
            candidates = Array.Empty<object>(),
            knownOwners = knownOwner is null ? Array.Empty<object>() : new object[] { new { key, draftId = knownOwner } }
        });

    private static Dictionary<string, object?> ImportDocument(string trip) => new()
    {
        ["id"] = "import", ["trip_id"] = trip, ["fixture"] = "SG-TEST",
        ["sources"] = new object?[] { Row(("id", "hotel-id"), ("key", "hotel"), ("reference", "ref"), ("type", "synthetic"), ("status", "confirmed"), ("checked_at", Now)) },
        ["freshness"] = new Dictionary<string, object?> { ["hotel-id"] = Row(("stale", 0), ("max_age_seconds", 30)) },
        ["itinerary"] = Array.Empty<object?>(), ["reservations"] = Array.Empty<object?>(), ["documents"] = Array.Empty<object?>(),
        ["conflicts"] = Array.Empty<object?>(), ["transportation"] = Array.Empty<object?>()
    };

}
