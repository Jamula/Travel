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
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
[DoNotParallelize]
public sealed class CoverageGapServiceBranchesTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-bootstrap-secret-for-test-only-0001";
    private const string Issuer = "https://issuer.test/tenant";
    private const string Keys = "https://issuer.test/keys";
    private static readonly DateTimeOffset Checked = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public void CalendarEntry_covers_timezone_kind_status_and_review_branches()
    {
        var start = Checked;
        var end = Checked.AddHours(1);
        var unknownZone = Entry(Item(ImportItemKind.Flight, "Synthetic flight", Time("2027-04-02", start, end, "Fake/Zone", localStart: "2027-04-02T09:30:00", localEnd: "2027-04-02T10:30:00")));
        Assert.AreEqual("UTC", unknownZone.TimeZone);
        Assert.AreEqual("2027-04-02", unknownZone.LocalDate);
        Assert.AreEqual("flight", unknownZone.ItemKind);

        var shortWall = Entry(Item(ImportItemKind.Lodging, "Synthetic lodging", Time("2027-04-02", start, null, "Fake/Zone", localStart: "short")));
        Assert.AreEqual("UTC", shortWall.TimeZone);
        Assert.AreEqual("2027-04-02", shortWall.LocalDate);

        var missingZone = Entry(Item(ImportItemKind.GroundTransport, "Synthetic train", Time(null, start, end, null)));
        Assert.AreEqual("UTC", missingZone.TimeZone);
        Assert.AreEqual("transportation", missingZone.ItemKind);

        var noStart = Entry(Item(ImportItemKind.Trip, "   ", Time("2027-04-02", null, end, "Fake/Zone")));
        Assert.AreEqual("Fake/Zone", noStart.TimeZone);
        Assert.AreEqual("Calendar item", noStart.Title);
        Assert.AreEqual("trip", noStart.ItemKind);

        var activity = Entry(Item(ImportItemKind.Itinerary, "Synthetic activity", Time("2027-04-02", start, null, "UTC", allDay: false, localEnd: "2027-04-02T10:30:00")));
        Assert.AreEqual("activity", activity.ItemKind);
        Assert.IsTrue(activity.ReviewReasons!.Any(reason => reason.Contains("end time", StringComparison.Ordinal)));

        var floating = Entry(Item(ImportItemKind.Unknown, "Synthetic floating", Time(null, null, null, null, floating: true, localStart: "2027-04-02T09:30:00"),
            unknowns: ["timezone"]));
        Assert.AreEqual("unknown", floating.ItemKind);
        Assert.IsTrue(floating.Floating);
        Assert.IsTrue(floating.ReviewOnly);

        var multiDay = Entry(Item(ImportItemKind.Itinerary, "Synthetic stay", Time("2027-04-02", null, null, null, allDay: true, localEnd: "2027-04-05")));
        Assert.IsTrue(multiDay.ReviewReasons!.Any(reason => reason.Contains("multi-day", StringComparison.Ordinal)));
        var oneDay = Entry(Item(ImportItemKind.Itinerary, "Synthetic day", Time("2027-04-02", null, null, null, allDay: true, localEnd: "2027-04-03")));
        Assert.IsFalse(oneDay.ReviewReasons!.Any(reason => reason.Contains("multi-day", StringComparison.Ordinal)));
        var unparsed = Entry(Item(ImportItemKind.Itinerary, "Synthetic date", Time("not-a-date", null, null, null, allDay: true, localEnd: "also-bad")));
        Assert.IsFalse(unparsed.ReviewReasons!.Any(reason => reason.Contains("multi-day", StringComparison.Ordinal)));

        var cancelled = Entry(Item(ImportItemKind.Flight, "Synthetic cancelled", Time("2027-04-02", start, end, "UTC"), ImportFieldStatus.Confirmed, cancelled: true,
            rule: "FREQ=DAILY", dates: ["20270403"], excluded: ["20270404"]));
        Assert.AreEqual("unverified", cancelled.Status);
        Assert.IsTrue(cancelled.Cancelled);
        Assert.HasCount(1, cancelled.RecurrenceDates!);
        Assert.HasCount(1, cancelled.ExcludedDates!);

        var suggested = Entry(Item(ImportItemKind.Flight, "Synthetic suggested", Time("2027-04-02", start, end, "UTC"), ImportFieldStatus.Suggested));
        var conflicted = Entry(Item(ImportItemKind.Flight, "Synthetic conflicted", Time("2027-04-02", start, end, "UTC"), ImportFieldStatus.Conflicted));
        var unverified = Entry(Item(ImportItemKind.Flight, "Synthetic unverified", Time("2027-04-02", start, end, "UTC"), ImportFieldStatus.Unverified));
        var cancelledStatus = Entry(Item(ImportItemKind.Flight, "Synthetic status", Time("2027-04-02", start, end, "UTC"), ImportFieldStatus.Cancelled));
        Assert.AreEqual("optional", suggested.Status);
        Assert.AreEqual("conflicted", conflicted.Status);
        Assert.AreEqual("unverified", unverified.Status);
        Assert.AreEqual("unverified", cancelledStatus.Status);
        Assert.IsNull(Entry(Item(ImportItemKind.Itinerary, "Synthetic none", null)).StartsAtUtc);
        Assert.IsNull(Entry(Item(ImportItemKind.Itinerary, "Synthetic open", Time("2027-04-02", start, null, "UTC"))).EndsAtUtc);
    }

    [TestMethod]
    public void ResolvePayload_covers_selection_owner_and_revision_branches()
    {
        var unchanged = Resolve("""{"itinerary":[{"key":"a"}]}""", [new("duplicate:a", "accept-import")], View());
        Assert.IsFalse(unchanged.Contains("knownOwners", StringComparison.Ordinal));

        var payload = """
            {"itinerary":[{"key":"kept"},{"key":"replaced"}],"candidates":[
              {"key":"kept","candidateId":"c-kept","itemKind":"activity","reviewOnly":false,"title":"Kept"},
              {"key":"replaced","candidateId":"c-new","itemKind":"flight","reviewOnly":false,"title":"Replacement"},
              {"key":"added","candidateId":"c-add","itemKind":"lodging","reviewOnly":false,"title":"Added"},
              {"key":"held","candidateId":"c-held","itemKind":"activity","reviewOnly":true,"title":"Held"},
              {"key":"other","candidateId":"c-other","itemKind":"activity","reviewOnly":false,"title":"Other"}]}
            """;
        var selected = new ImportSelection[]
        {
            new(null, "keep-existing"),
            new("manual:kept", "accept-import"),
            new("duplicate:kept", "keep-existing"),
            new("duplicate:missing", "keep-existing"),
            new("duplicate:replaced", "accept-import", "c-new"),
            new("duplicate:added", "accept-import", "c-add"),
            new("duplicate:held", "accept-import", "c-held"),
            new("duplicate:absent", "accept-import", "missing"),
            new("duplicate:other", "accept-import")
        };
        var conflicts = new[]
        {
            Conflict("duplicate:kept", "owner-draft"),
            Conflict("duplicate:missing"),
            Conflict("duplicate:replaced", "owner-draft"),
            Conflict("duplicate:added"),
            Conflict("duplicate:held"),
            Conflict("duplicate:other", "owner-draft"),
            Conflict("manual:kept")
        };
        var resolved = JsonSerializer.Deserialize<JsonElement>(Resolve(payload, selected, View(conflicts),
            [("replaced", 4), ("unused", 9)]));
        var keys = resolved.GetProperty("itinerary").EnumerateArray().Select(item => item.GetProperty("key").GetString()).ToArray();
        CollectionAssert.DoesNotContain(keys, "kept");
        CollectionAssert.Contains(keys, "replaced");
        CollectionAssert.Contains(keys, "added");
        CollectionAssert.DoesNotContain(keys, "held");
        Assert.AreEqual("Replacement", resolved.GetProperty("itinerary").EnumerateArray().Single(item => item.GetProperty("key").GetString() == "replaced").GetProperty("title").GetString());
        Assert.AreEqual(1, resolved.GetProperty("knownRevisions").GetArrayLength());
        Assert.IsTrue(resolved.GetProperty("conflicts").EnumerateArray().Any(item => item.GetProperty("key").ValueKind == JsonValueKind.Null));

        var withoutRevisions = JsonSerializer.Deserialize<JsonElement>(Resolve(payload, [new("duplicate:added", "accept-import", "c-add")], View(Conflict("duplicate:added"))));
        Assert.IsFalse(withoutRevisions.TryGetProperty("knownRevisions", out _));
    }

    [TestMethod]
    public async Task Import_review_routes_cover_preview_confirm_commit_and_view_branches()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.Member(owner, "editor");
        var path = $"/api/v1/trips/{owner.Trip}/imports";
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", "/api/v1/trips/not-a-trip/imports/preview", owner, new { fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", path + "/preview", editor, new { fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", path + "/preview", owner, raw: """{"fixture":"SG-TEST","extra":true}""")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", path + "/preview", owner, new { source = "pdf", content = "BEGIN:VCALENDAR" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", path + "/preview", owner, new { fixture = "SG-TEST", scenario = "nope" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", path + "/preview", owner, raw: "not-json")).StatusCode);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, (await host.Send("POST", path + "/preview", owner, raw: new string('{', 270_000))).StatusCode);

        var allowed = await host.Send("POST", path + "/preview", owner, new { fixture = "SG-TEST", scenario = "conflict" });
        Assert.AreEqual(HttpStatusCode.Created, allowed.StatusCode, await allowed.Content.ReadAsStringAsync());
        var calendar = Calendar(Event("synthetic-kind", "DTSTART:20270402T093000Z\r\nDTEND:20270402T103000Z\r\nSUMMARY:Synthetic flight\r\nX-TRIPIT-TYPE:flight"));
        var imported = await host.Send("POST", path + "/preview", owner, new { source = "tripit-icalendar", content = calendar });
        Assert.AreEqual(HttpStatusCode.Created, imported.StatusCode, await imported.Content.ReadAsStringAsync());

        host.Gateway.Override = (sql, _) => sql.Contains("INSERT INTO m08_import_drafts", StringComparison.Ordinal) ? ScriptGateway.Empty : null;
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", path + "/preview", owner, new { fixture = "SG-TEST" })).StatusCode);
        host.Gateway.Override = null;

        var rich = Calendar(
            Event("synthetic-cancelled", "DTSTART;VALUE=DATE:20270402\r\nDTEND;VALUE=DATE:20270405\r\nSUMMARY:\r\nSTATUS:CANCELLED") +
            Event("synthetic-float", "DTSTART:20270402T093000\r\nSUMMARY:Synthetic floating\r\nX-TRIPIT-TYPE:activity") +
            Event("synthetic-dup", "DTSTART:20270402T093000Z\r\nSUMMARY:First candidate\r\nSTATUS:CANCELLED") +
            Event("synthetic-dup", "DTSTART:20270402T100000Z\r\nDTEND:20270402T110000Z\r\nSUMMARY:Selected candidate\r\nX-TRIPIT-TYPE:lodging"));
        var draft = await host.Json(await host.Send("POST", path + "/preview", owner, new { source = "icalendar", content = rich }));
        var id = draft.GetProperty("draftId").GetString()!;
        Assert.IsTrue(draft.GetProperty("candidates").EnumerateArray().Any(item => item.GetProperty("reviewOnly").GetBoolean()));
        var conflict = draft.GetProperty("conflicts")[0].GetProperty("id").GetString();
        var candidate = draft.GetProperty("candidates").EnumerateArray().Single(item => item.GetProperty("title").GetString() == "Selected candidate").GetProperty("candidateId").GetString();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"{path}/{id}/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = conflict, choice = "keep-existing" } } })).StatusCode);
        var confirmed = await host.Send("POST", $"{path}/{id}/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = conflict, choice = "accept-import", candidateId = candidate } } });
        Assert.AreEqual(HttpStatusCode.OK, confirmed.StatusCode, await confirmed.Content.ReadAsStringAsync());

        var synthetic = await host.Json(await host.Send("POST", path + "/preview", owner, new { fixture = "SG-TEST" }));
        var syntheticId = synthetic.GetProperty("draftId").GetString()!;
        var syntheticConflict = synthetic.GetProperty("conflicts")[0].GetProperty("id").GetString();
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"{path}/{syntheticId}/confirm", owner, new { revision = 9, selections = new[] { new { conflictId = syntheticConflict, choice = "keep-existing" } } })).StatusCode);
        await host.Send("POST", $"{path}/{syntheticId}/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = syntheticConflict, choice = "keep-existing" } } });
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"{path}/{syntheticId}/commit", owner, new { revision = 2, scenario = "conflict" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"{path}/not-a-guid/commit", owner, new { revision = 2 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"{path}/{syntheticId}/rollback", editor, new { revision = 2 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"{path}/not-a-guid/rollback", owner, new { revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"{path}/{Guid.NewGuid()}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"{path}/{syntheticId}/rollback", owner, new { revision = 2 })).StatusCode);

        var prior = Guid.NewGuid().ToString();
        var current = Guid.NewGuid().ToString();
        var source = Guid.NewGuid().ToString();
        var now = "2026-12-21T12:00:00Z";
        await host.Gateway.Inner.Query("INSERT INTO m08_import_drafts(id,trip_id,actor_id,source,created_at,updated_at,revision,state,payload) VALUES(?,?,?,'icalendar',?,?,1,'draft',?)",
            [prior, owner.Trip, owner.UserId, now, now, Payload("other", source)], default);
        await host.Gateway.Inner.Query("INSERT INTO m08_import_records(trip_id,record_key,draft_id,import_id) VALUES(?,?,?,?)",
            [owner.Trip, "alpha", prior, prior], default);
        await host.Gateway.Inner.Query("INSERT INTO m08_import_drafts(id,trip_id,actor_id,source,created_at,updated_at,revision,state,payload,selections) VALUES(?,?,?,'icalendar',?,?,1,'draft',?,'null')",
            [current, owner.Trip, owner.UserId, now, now, Payload("alpha", source, missingKey: true)], default);
        var viewed = await host.Json(await host.Send("GET", $"{path}/{current}", owner));
        var viewedBody = viewed;
        var duplicate = viewedBody.GetProperty("conflicts").EnumerateArray().Single(item => item.GetProperty("id").GetString() == "duplicate:alpha");
        Assert.IsNotEmpty(duplicate.GetProperty("candidates").EnumerateArray());
        var other = viewedBody.GetProperty("conflicts").EnumerateArray().Single(item => item.GetProperty("id").GetString() == "manual:alpha");
        var confirmCrafted = await host.Send("POST", $"{path}/{current}/confirm", owner, new
        {
            revision = 1,
            selections = new[]
            {
                new { conflictId = "duplicate:alpha", choice = "keep-existing" },
                new { conflictId = other.GetProperty("id").GetString()!, choice = "accept-import" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, confirmCrafted.StatusCode, await confirmCrafted.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task MultiTrip_preferences_templates_and_state_cover_branches()
    {
        Assert.AreEqual("archived", MultiTripService.State(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31), "2026-12-21T12:00:00Z", "UTC", Checked));
        Assert.AreEqual("unscheduled", MultiTripService.State(null, null, null, "Fake/Zone", Checked));
        Assert.AreEqual("upcoming", MultiTripService.State(new DateOnly(2026, 12, 22), new DateOnly(2026, 12, 31), null, "Asia/Singapore", Checked));
        Assert.AreEqual("past", MultiTripService.State(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 20), null, "UTC", Checked));
        Assert.AreEqual("active", MultiTripService.State(new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 21), null, null, Checked));

        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.Member(owner, "editor");
        var trip = owner.Trip;
        var revision = (await host.Json(await host.Send("GET", $"/api/v1/trips/{trip}", owner))).GetProperty("revision").GetInt64();
        var wide = JsonSerializer.Serialize(Enumerable.Range(0, 31).ToDictionary(index => "k" + index, _ => "x"));
        var longList = JsonSerializer.Serialize(Enumerable.Repeat("window", 31));
        foreach (var body in new[]
        {
            $$"""{"revision":{{revision}},"preferences":"user@example.test"}""",
            $$"""{"revision":{{revision}},"preferences":["(555) 010-0199"]}""",
            $$"""{"revision":{{revision}},"preferences":[""]}""",
            $$"""{"revision":{{revision}},"preferences":[{}]}""",
            "{\"revision\":" + revision + ",\"preferences\":" + longList + "}",
            $$"""{"revision":{{revision}},"preferences":1}""",
            $$"""{"revision":{{revision}},"preferences":true}""",
            $$$"""{"revision":{{{revision}}},"preferences":{"secret":"none"}}""",
            $$$"""{"revision":{{{revision}}},"preferences":{"notes":1}}""",
            $$$"""{"revision":{{{revision}}},"preferences":{"notes":"user@example.test"}}""",
            "{\"revision\":" + revision + ",\"preferences\":" + wide + "}",
            $$"""{"revision":{{revision}},"timeZone":""}""",
            $$"""{"revision":{{revision}},"timeZone":"not-a-zone"}""",
            $$"""{"revision":{{revision}},"timeZone":"{{new string('A', 101)}}"}""",
            $$"""{"revision":{{revision}},"timeZone":"Fake/Zone"}""",
            $$"""{"revision":{{revision}},"title":"user@example.test"}""",
            $$"""{"revision":{{revision}},"title":"(555) 010-0199"}""",
            $$"""{"revision":{{revision}},"startDate":"2026-12-22"}""",
            $$"""{"revision":{{revision}},"startDate":"2026-12-31","endDate":"2026-12-01"}""",
            $$"""{"revision":{{revision}},"budget":-1}""",
            $$"""{"revision":{{revision}},"currency":"usd"}"""
        })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{trip}", owner, raw: body)).StatusCode, body);
        foreach (var preferences in new[] { "\"synthetic notes\"", "[\"window\",\"aisle\"]", "{}" })
        {
            var body = "{\"revision\":" + revision + ",\"preferences\":" + preferences + "}";
            var accepted = await host.Send("PATCH", $"/api/v1/trips/{trip}", owner, raw: body);
            var acceptedBody = await accepted.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, body + " " + acceptedBody);
            revision = JsonSerializer.Deserialize<JsonElement>(acceptedBody).GetProperty("revision").GetInt64();
        }

        var saved = await host.Send("PATCH", $"/api/v1/trips/{trip}", owner, raw: $$"""{"revision":{{revision}},"title":"Synthetic renamed","timeZone":"UTC","currency":"USD","budget":12.5,"preferences":{"dietary":"none","notes":"quiet"},"startDate":"2026-12-21","endDate":"2026-12-23"}""");
        var savedBody = await saved.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode, savedBody);
        revision = JsonSerializer.Deserialize<JsonElement>(savedBody).GetProperty("revision").GetInt64();
        var cleared = await host.Send("PATCH", $"/api/v1/trips/{trip}", owner, raw: $$"""{"revision":{{revision}},"preferences":null,"budget":null,"currency":null,"timeZone":"Asia/Singapore"}""");
        Assert.AreEqual(HttpStatusCode.OK, cleared.StatusCode, await cleared.Content.ReadAsStringAsync());

        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/trips/not-a-trip", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", "/api/v1/trips", owner, new { title = "Owner trip", slug = "owner" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", "/api/v1/trips/not-a-trip/archive", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", "/api/v1/trips/not-a-trip/members", owner, new { userId = editor.UserId, role = "editor" })).StatusCode);
        var archived = await host.Send("POST", $"/api/v1/trips/{trip}/archive", owner);
        var archivedBody = await archived.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, archived.StatusCode, archivedBody);
        var restored = await host.Send("POST", $"/api/v1/trips/{trip}/restore", owner, new { revision = JsonSerializer.Deserialize<JsonElement>(archivedBody).GetProperty("revision").GetInt64() });
        Assert.AreEqual(HttpStatusCode.OK, restored.StatusCode, await restored.Content.ReadAsStringAsync());

        foreach (var body in new object[]
        {
            new { name = "user@example.test" },
            new { name = "(555) 010-0199" },
            new { name = "Synthetic", entries = new[] { new { title = "Synthetic", dayOffset = -1 } } },
            new { name = "Synthetic", entries = new[] { new { title = "Synthetic" } }, itinerary = new[] { new { title = "Other" } } }
        })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/templates", owner, body)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/templates", owner, raw: "{\"name\":\"Synthetic\",\"" + new string('k', 101) + "\":1}")).StatusCode);
        var extras = await host.Send("POST", "/api/v1/templates", owner, raw: """{"name":"Synthetic extras","note":"allowed"}""");
        Assert.AreEqual(HttpStatusCode.Created, extras.StatusCode, await extras.Content.ReadAsStringAsync());
        var template = await host.Json(await host.Send("POST", "/api/v1/templates", owner, new { name = "Synthetic template", entries = new[] { new { title = "Synthetic entry", dayOffset = 1, sortOrder = 2 } } }));
        var templateId = template.GetProperty("id").GetString()!;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/templates/{templateId}", owner, new { entries = Array.Empty<object>(), itinerary = Array.Empty<object>() })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/templates/{templateId}", owner, raw: "{}")).StatusCode);
        var renamed = await host.Send("PATCH", $"/api/v1/templates/{templateId}", owner, new { name = "Synthetic renamed", entries = new[] { new { title = "Synthetic renamed entry" } } });
        Assert.AreEqual(HttpStatusCode.OK, renamed.StatusCode, await renamed.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", "/api/v1/templates/not-a-template", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", $"/api/v1/templates/{Guid.NewGuid()}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", "/api/v1/templates/not-a-template/trips", owner, new { title = "Synthetic clone", slug = "synthetic-clone" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/templates/{templateId}/trips", owner, new { title = "Owner trip", slug = "owner" })).StatusCode);
        var cloned = await host.Send("POST", $"/api/v1/templates/{templateId}/trips", owner, new { title = "Synthetic clone", slug = "synthetic-clone", startDate = "2026-12-21", endDate = "2026-12-22" });
        var clonedBody = await cloned.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Created, cloned.StatusCode, clonedBody);
        var clonedId = JsonSerializer.Deserialize<JsonElement>(clonedBody).GetProperty("id").GetString()!;
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", "/api/v1/trips/not-a-trip/template-entries", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{clonedId}/template-entries", owner)).StatusCode);

        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", "/api/v1/trips/not-a-trip/template", owner, new { name = "Synthetic from trip" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{trip}/template", editor, new { name = "Synthetic from trip" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{trip}/template", owner, new { name = "" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{trip}/template", owner, new { name = "Synthetic", entries = new[] { new { title = "Synthetic" } } })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{trip}/template", owner, new { name = "Synthetic", itinerary = new[] { new { title = "Synthetic" } } })).StatusCode);
        var fromTrip = await host.Send("POST", $"/api/v1/trips/{trip}/template", owner, new { name = "Synthetic from trip", entries = Array.Empty<object>() });
        Assert.AreEqual(HttpStatusCode.Created, fromTrip.StatusCode, await fromTrip.Content.ReadAsStringAsync());
        host.Gateway.Override = (sql, _) => sql.Contains("'template_create'", StringComparison.Ordinal) ? ScriptGateway.Empty : null;
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", "/api/v1/templates", owner, new { name = "Synthetic conflict" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{trip}/template", owner, new { name = "Synthetic conflict" })).StatusCode);
        host.Gateway.Override = (sql, _) => sql.Contains("'template_update'", StringComparison.Ordinal) ? ScriptGateway.Empty : null;
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/templates/{templateId}", owner, new { name = "Synthetic missing" })).StatusCode);
        host.Gateway.Override = null;

        var changed = await host.Send("PUT", $"/api/v1/trips/{trip}/members/{editor.UserId}", owner, new { role = "viewer" });
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode, await changed.Content.ReadAsStringAsync());
        await using var adapting = await Host.Start(adapter: true);
        var adaptedOwner = await adapting.Bootstrap();
        adapting.Adapter.Entries = null;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await adapting.Send("POST", $"/api/v1/trips/{adaptedOwner.Trip}/template", adaptedOwner, new { name = "Synthetic adapter" })).StatusCode);
        adapting.Adapter.Entries = [new("user@example.test")];
        Assert.AreEqual(HttpStatusCode.BadRequest, (await adapting.Send("POST", $"/api/v1/trips/{adaptedOwner.Trip}/template", adaptedOwner, new { name = "Synthetic adapter" })).StatusCode);
        adapting.Adapter.Entries = [new("Synthetic adapted", 2, 3)];
        var adapted = await adapting.Send("POST", $"/api/v1/trips/{adaptedOwner.Trip}/template", adaptedOwner, new { name = "Synthetic adapter" });
        Assert.AreEqual(HttpStatusCode.Created, adapted.StatusCode, await adapted.Content.ReadAsStringAsync());
        var adaptedTemplate = (await adapting.Json(await adapting.Send("POST", "/api/v1/templates", adaptedOwner, new { name = "Synthetic clone template", entries = new[] { new { title = "Synthetic" } } }))).GetProperty("id").GetString()!;
        adapting.Adapter.CopyError = new InvalidOperationException("synthetic");
        var failedCopy = await adapting.Send("POST", $"/api/v1/templates/{adaptedTemplate}/trips", adaptedOwner, new { title = "Synthetic failed", slug = "synthetic-failed" });
        Assert.IsTrue((int)failedCopy.StatusCode >= 500, await failedCopy.Content.ReadAsStringAsync());
        adapting.Adapter.CopyError = new DataUnavailableException();
        var unavailable = await adapting.Send("POST", $"/api/v1/templates/{adaptedTemplate}/trips", adaptedOwner, new { title = "Synthetic unavailable", slug = "synthetic-unavailable" });
        Assert.IsTrue((int)unavailable.StatusCode >= 500, await unavailable.Content.ReadAsStringAsync());
        adapting.Adapter.CopyError = null;
        Assert.AreEqual(HttpStatusCode.Created, (await adapting.Send("POST", $"/api/v1/templates/{adaptedTemplate}/trips", adaptedOwner, new { title = "Synthetic copied", slug = "synthetic-copied" })).StatusCode);
    }

    [TestMethod]
    public async Task Reliability_retry_schedule_and_freshness_cover_branches()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var viewer = await host.Member(owner, "viewer");
        var reminders = $"/api/v1/trips/{owner.Trip}/reminders";
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", "/api/v1/trips/not-a-trip/reminders", owner, new { key = "synthetic", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", reminders, viewer, new { key = "synthetic", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z" })).StatusCode);
        foreach (var body in new object[]
        {
            new { key = "synthetic", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z", extra = true },
            new { kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z" },
            new { key = "bad key", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z" },
            new { key = "synthetic", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z" },
            new { key = "synthetic", kind = "Bad", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z" },
            new { key = "synthetic", kind = "deadline", message = "", dueAt = "2026-12-21T12:00:00Z" },
            new { key = "synthetic", kind = "deadline", message = "password: synthetic", dueAt = "2026-12-21T12:00:00Z" },
            new { key = "synthetic", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00" },
            new { key = "synthetic", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z", sourceKey = "bad key" }
        })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", reminders, owner, body)).StatusCode);

        await host.Import(owner);
        var sourced = await host.Send("POST", reminders, owner, new { key = "sourced", kind = "deadline", message = "Synthetic sourced", dueAt = "2026-12-21T12:00:00Z", sourceKey = "hotel" });
        Assert.AreEqual(HttpStatusCode.Created, sourced.StatusCode, await sourced.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", reminders, owner, new { key = "missing-source", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z", sourceKey = "missing" })).StatusCode);
        var created = await host.Json(await host.Send("POST", reminders, owner, new { key = "retry", kind = "deadline", message = "Synthetic retry", dueAt = "2026-12-21T12:00:00Z" }));
        var id = created.GetProperty("id").GetString()!;
        host.Delivery.Next = TravelNotificationStatus.Failed;
        Assert.AreEqual("failed", (await host.Dispatch(owner)).Single(item => item.GetProperty("id").GetString() == id).GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"{reminders}/{id}/retry", owner, new { attempt = 0 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"{reminders}/{id}/retry", owner, raw: """{"attempt":1,"extra":true}""")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"{reminders}/{Guid.NewGuid()}", owner)).StatusCode);

        await ForceRetry(host, id, "accepted", null, HttpStatusCode.OK);
        await ForceRetry(host, id, "submitting", null, HttpStatusCode.OK);
        await ForceRetry(host, id, "failed", 9, HttpStatusCode.OK);
        await ForceRetry(host, id, "failed", 1, HttpStatusCode.OK);
        await ForceRetry(host, id, null, null, HttpStatusCode.Conflict);
        host.Delivery.Next = TravelNotificationStatus.Accepted;
        var retried = await host.Send("POST", $"{reminders}/{id}/retry", owner);
        Assert.AreEqual(HttpStatusCode.OK, retried.StatusCode, await retried.Content.ReadAsStringAsync());

        var lookups = 0;
        host.Gateway.Override = (sql, _) => sql.Contains("r.key=?", StringComparison.Ordinal) && Interlocked.Increment(ref lookups) == 1 ? ScriptGateway.Empty : null;
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", reminders, owner, new { key = "retry", kind = "deadline", message = "Different synthetic", dueAt = "2026-12-21T12:00:00Z" })).StatusCode);
        lookups = 0;
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", reminders, owner, new { key = "retry", kind = "deadline", message = "Synthetic retry", dueAt = "2026-12-21T12:00:00Z" })).StatusCode);
        host.Gateway.Override = (sql, _) => sql.Contains("INSERT INTO m07_reminders", StringComparison.Ordinal) || sql.Contains("r.key=?", StringComparison.Ordinal) ? ScriptGateway.Empty : null;
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", reminders, owner, new { key = "unseen", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z" })).StatusCode);
        var access = 0;
        host.Gateway.Override = (sql, _) =>
        {
            if (sql.Contains("INSERT INTO m07_reminders", StringComparison.Ordinal) || sql.Contains("r.key=?", StringComparison.Ordinal)) return ScriptGateway.Empty;
            if (sql.Contains("trip_members", StringComparison.Ordinal) && Interlocked.Increment(ref access) > 1) return ScriptGateway.Empty;
            return null;
        };
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", reminders, owner, new { key = "lost", kind = "deadline", message = "Synthetic", dueAt = "2026-12-21T12:00:00Z" })).StatusCode);
        host.Gateway.Override = null;

        var freshness = $"/api/v1/trips/{owner.Trip}/freshness";
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", "/api/v1/trips/not-a-trip/freshness/hotel", owner, new { stale = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"{freshness}/hotel", viewer, new { stale = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"{freshness}/missing", owner, new { stale = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"{freshness}/bad key", owner)).StatusCode);
        foreach (var body in new object?[] { new { }, new { extra = true }, new { maxAgeSeconds = 0 }, new { maxAgeSeconds = 31536001 }, new { checkedAt = "2026-12-21T13:00:00Z" }, new { checkedAt = "not-a-time" } })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"{freshness}/hotel", owner, body)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"{freshness}/hotel", owner, new { checkedAt = "2026-12-21T11:00:00Z" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"{freshness}/flight", owner, new { maxAgeSeconds = 120 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"{freshness}/flight", owner, new { stale = false })).StatusCode);
        host.Gateway.Override = (sql, _) => sql.Contains("m07_source_commands", StringComparison.Ordinal) ? ScriptGateway.Empty : null;
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"{freshness}/hotel", owner, new { stale = true })).StatusCode);
        var reads = 0;
        host.Gateway.Override = (sql, _) => sql.Contains("LEFT JOIN m07_source_freshness", StringComparison.Ordinal) && sql.Contains("s.key=?", StringComparison.Ordinal) && Interlocked.Increment(ref reads) > 1 ? ScriptGateway.Empty : null;
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"{freshness}/hotel", owner, new { stale = true })).StatusCode);
        host.Gateway.Override = (sql, _) => sql.Contains("m07_archive_entries", StringComparison.Ordinal) && sql.Contains("INSERT", StringComparison.Ordinal) ? ScriptGateway.Empty : null;
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/memories", owner, new { title = "Synthetic", body = "Synthetic memory" })).StatusCode);
        host.Gateway.Override = null;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/lessons", owner, new { title = "password: synthetic", body = "Synthetic lesson" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/memories", owner)).StatusCode);
        var current = await host.Json(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", owner));
        await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}", owner, raw: $$"""{"revision":{{current.GetProperty("revision").GetInt64()}},"title":"password: synthetic"}""");
        var archive = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive", owner);
        Assert.AreEqual(HttpStatusCode.OK, archive.StatusCode, await archive.Content.ReadAsStringAsync());
        var exported = await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/export", owner);
        var exportedBody = await exported.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, exported.StatusCode, exportedBody);
        Assert.Contains("[redacted]", exportedBody, StringComparison.Ordinal);

        var method = typeof(ReliabilityService).GetMethod("SourceFreshnessAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var missing = (Task)method.Invoke(null, [host.Gateway, owner.Trip, null, host.Clock, CancellationToken.None])!;
        var present = (Task)method.Invoke(null, [host.Gateway, owner.Trip, "hotel", host.Clock, CancellationToken.None])!;
        await missing;
        await present;
        Assert.IsNotNull(missing.GetType().GetProperty("Result")!.GetValue(missing));
        Assert.IsNotNull(present.GetType().GetProperty("Result")!.GetValue(present));
    }

    [TestMethod]
    public async Task Mcp_grant_protocol_and_binding_cover_branches()
    {
        await using var host = await Host.Start(mcp: true, oauth: true, feedback: true);
        var owner = await host.Bootstrap();
        var viewer = await host.Member(owner, "viewer");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("POST", "/mcp/authorizations", null, new { tripId = owner.Trip, scope = "read" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", "/mcp/authorizations", owner, new { tripId = owner.Trip, scope = "read" }, origin: false)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", "/mcp/authorizations", owner, new { tripId = owner.Trip, scope = "read" }, originValue: "https://evil.test")).StatusCode);
        foreach (var body in new object[]
        {
            new { scope = "read" },
            new { tripId = "not-a-trip", scope = "read" },
            new { tripId = owner.Trip, scope = "admin" },
            new { tripId = owner.Trip, scope = "read", expiresInSeconds = "soon" },
            new { tripId = owner.Trip, scope = "read", expiresInSeconds = 1 },
            new { tripId = owner.Trip, scope = "read", expiresInSeconds = 99999 },
            new { tripId = owner.Trip, scope = "read", proof = "synthetic-proof" },
            new { tripId = owner.Trip, scope = "read", issuer = Issuer, externalIssuer = "https://other.test", subject = "subject", proof = "synthetic-proof" },
            new { tripId = owner.Trip, scope = "read", issuer = Issuer, subject = "subject", externalSubject = "other", proof = "synthetic-proof" }
        })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/mcp/authorizations", owner, body)).StatusCode, JsonSerializer.Serialize(body));
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", "/mcp/authorizations/not-a-grant", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", $"/mcp/authorizations/{Guid.NewGuid()}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", "/mcp/authorizations/not-a-grant/binding", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("DELETE", $"/mcp/authorizations/{Guid.NewGuid()}", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("DELETE", $"/mcp/authorizations/{Guid.NewGuid()}", owner, origin: false)).StatusCode);

        var proof = host.Signer.Token("key", "travel:read");
        var granted = await host.Send("POST", "/mcp/authorizations", owner, new { tripId = owner.Trip, scope = "read", issuer = Issuer, subject = "subject", proof, expiresInSeconds = 120 });
        var grantedBody = await granted.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Created, granted.StatusCode, grantedBody);
        var grant = JsonSerializer.Deserialize<JsonElement>(grantedBody);
        var grantId = grant.GetProperty("id").GetString()!;
        var sawGrant = false;
        host.Gateway.Override = (sql, _) =>
        {
            if (sql.Contains("mcp_grant_binding_requests", StringComparison.Ordinal)) { sawGrant = true; return ScriptGateway.Empty; }
            if (sawGrant && (sql == Sql.Session || sql.Contains("mcp_oauth_bindings", StringComparison.Ordinal))) return ScriptGateway.Empty;
            return null;
        };
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", "/mcp/authorizations", owner, new { tripId = owner.Trip, scope = "write", issuer = Issuer, subject = "other-subject", proof = host.Signer.Token("key", "travel:write", subject: "other-subject") })).StatusCode);
        host.Gateway.Override = null;
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/mcp/authorizations/{grantId}/binding", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/mcp/authorizations/{grantId}", owner)).StatusCode);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(null, "ping", new { })).Status);
        var plain = await host.Rpc(owner, "ping", new { }, accept: "text/plain");
        Assert.AreEqual(HttpStatusCode.NotAcceptable, plain.Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "ping", new { }, raw: """{"jsonrpc":"1.0","id":1,"method":"ping"}""")).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "ping", new { }, raw: """{"jsonrpc":"2.0","id":true,"method":"ping"}""")).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "ping", new { }, raw: """{"jsonrpc":"2.0","id":1.5,"method":"ping"}""")).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "ping", new { }, raw: """{"jsonrpc":"2.0","id":1e2,"method":"ping"}""")).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "ping", new { }, raw: """{"jsonrpc":"2.0","id":1}""")).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "ping", new { }, raw: """{"jsonrpc":"2.0","id":1,"method":""}""")).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "ping", new { }, raw: $$"""{"jsonrpc":"2.0","id":1,"method":"{{new string('m', 129)}}"}""")).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "ping", new { }, raw: """{"jsonrpc":"2.0","id":1,"method":"ping","params":[]}""")).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "ping", new { }, protocol: "1999-01-01")).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Rpc(owner, "ping", new { }, origin: false)).Status);
        Assert.AreEqual(HttpStatusCode.Accepted, (await host.Rpc(owner, "notifications/initialized", new { }, notification: true)).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "tools/list", new { cursor = "next" })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "tools/call", new { name = "missing", arguments = new { } })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "tools/call", new { name = "travel.get_trip", arguments = new[] { 1 } })).Status);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Rpc(owner, "tools/call", new { name = "travel.get_trip", arguments = new { tripId = "not-a-trip" } })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "tools/call", new { name = "travel.suggest_itinerary", arguments = new { tripId = owner.Trip, sourceKey = 1 } })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "tools/call", new { name = "travel.send_feedback", arguments = new { kind = "Bug", title = "Synthetic", details = "Synthetic feedback", publish = false } })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "tools/call", new { name = "travel.send_feedback", arguments = new { kind = "Bug", title = "Synthetic", details = "Synthetic feedback", publish = "yes" } })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "tools/call", new { name = "travel.send_feedback", arguments = new { kind = "Bug", title = "Synthetic", details = "Synthetic feedback", publish = true, note = "extra" } })).Status);
        var published = await host.Rpc(owner, "tools/call", new { name = "travel.send_feedback", arguments = new { kind = "Bug", title = "Synthetic gap", details = "Synthetic feedback details", publish = true } });
        Assert.AreEqual(HttpStatusCode.OK, published.Status, published.Body.ToString());
        host.Feedback = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var failed = await host.Rpc(owner, "tools/call", new { name = "travel.send_feedback", arguments = new { kind = "Feature", title = "Synthetic gap", details = "Synthetic feedback details", publish = true } });
        Assert.AreEqual(HttpStatusCode.BadGateway, failed.Status);
        HttpStatusCode limited = HttpStatusCode.OK;
        for (var attempt = 0; attempt < 6 && limited != (HttpStatusCode)429; attempt++)
            limited = (await host.Rpc(viewer, "tools/call", new { name = "travel.send_feedback", arguments = new { kind = "General", title = "Synthetic limit", details = "Synthetic feedback details", publish = true } })).Status;
        Assert.AreEqual((HttpStatusCode)429, limited);

        host.Gateway.Override = (sql, _) => sql.Contains("atomic_snapshot", StringComparison.Ordinal)
            ? new QueryResult([JsonSerializer.SerializeToElement(new { title = "Synthetic", snapshot_version = "1", atomic_snapshot = 0 })])
            : sql.Contains("m05_suggestion_versions", StringComparison.Ordinal)
                ? new QueryResult([JsonSerializer.SerializeToElement(new { version = "2" })])
                : null;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Rpc(owner, "tools/call", new { name = "travel.suggest_itinerary", arguments = new { tripId = owner.Trip } })).Status);
        host.Gateway.Override = (sql, _) => sql.Contains("FROM trip_members", StringComparison.Ordinal) ? throw new DataUnavailableException() : null;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Rpc(owner, "tools/call", new { name = "travel.get_trip", arguments = new { tripId = owner.Trip } })).Status);

        await using var unavailable = await Host.Start(mcp: true);
        var traveler = await unavailable.Bootstrap();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await unavailable.Rpc(traveler, "tools/call", new { name = "travel.send_feedback", arguments = new { kind = "Bug", title = "Synthetic", details = "Synthetic feedback details", publish = true } })).Status);
    }

    [TestMethod]
    public async Task McpOAuth_keys_cover_local_handler_branches()
    {
        var configuration = typeof(McpJwtValidator).Assembly.GetType("Travel.Api.McpOAuthConfiguration")!;
        bool Https(string value, bool development = false) => (bool)configuration.GetMethod("Https", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [value, development])!;
        bool Audience(string origin, string audience) => (bool)configuration.GetMethod("Audience", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [origin, audience])!;
        bool Matches(string audience, string origin, string? path) => (bool)configuration.GetMethod("MatchesResource", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [audience, origin, path])!;
        Assert.IsFalse(Https("not a uri"));
        Assert.IsFalse(Https("https://user:pass@issuer.test/keys"));
        Assert.IsFalse(Https("https://issuer.test/keys?x=1"));
        Assert.IsFalse(Https("https://issuer.test/keys#frag"));
        Assert.IsFalse(Https("http://issuer.test/keys", true));
        Assert.IsTrue(Https("http://127.0.0.1/keys", true));
        Assert.IsTrue(Https("https://issuer.test/keys"));
        Assert.IsFalse(Audience("not a uri", Origin));
        Assert.IsTrue(Audience(Origin, Origin + "/mcp"));
        Assert.IsFalse(Matches(Origin, "not a uri", "/mcp"));
        Assert.IsTrue(Matches(Origin, Origin, null));
        Assert.IsFalse(Matches(Origin + "/other", Origin, null));

        using var rsa = new Signer("RS256");
        using var ec = new Signer("ES256");
        var rich = new Fixture(rsa, (_, _) => Task.FromResult(Ok(RichKeys(rsa, ec))));
        Assert.AreEqual("write", (await rich.Validate(rsa.Token("key", "travel:write"))).Scope);
        Assert.IsNull(await rich.Validate(rsa.Token("missing", "read\tbad")));
        Assert.IsNull(await rich.Validate("a.b.c"));
        Assert.IsNull(await rich.Validate("abcd.abcd.abcde"));

        var calls = 0;
        var refresh = new Fixture(rsa, (_, _) => Task.FromResult(++calls == 1 ? Ok(new { keys = new[] { rsa.Jwk("old") } }) : Ok(new { keys = "bad" })));
        Assert.AreEqual("read", (await refresh.Validate(rsa.Token("old", "read"))).Scope);
        Assert.IsNull(await refresh.Validate(rsa.Token("new", "read")));
        Assert.AreEqual(2, calls);
        Assert.IsNull(await refresh.Validate(rsa.Token("new", "read")));
        Assert.AreEqual(2, calls);

        Assert.IsNull(await new Fixture(rsa, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))).Validate(rsa.Token("key", "read")));
        Assert.IsNull(await new Fixture(rsa, (_, _) => Task.FromResult(Ok(new { keys = Array.Empty<object>() }))).Validate(rsa.Token("key", "read")));
        Assert.IsNull(await new Fixture(rsa, (_, _) => Task.FromResult(Ok(new { keys = "bad" }))).Validate(rsa.Token("key", "read")));

        var eviction = new Fixture(rsa, (uri, _) => Task.FromResult(Ok(new { keys = Array.Empty<object>() })));
        for (var index = 0; index < 33; index++)
            Assert.IsNull(await eviction.Validate(rsa.Token("key", "read", issuer: $"https://issuer-{index}.test/tenant"), issuer: $"https://issuer-{index}.test/tenant", keys: $"https://issuer-{index}.test/keys"));
        eviction.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.IsNull(await eviction.Validate(rsa.Token("key", "read", issuer: "https://issuer-final.test/tenant"), issuer: "https://issuer-final.test/tenant", keys: "https://issuer-final.test/keys"));
    }

    [TestMethod]
    public void Parser_parse_covers_reachable_time_zone_and_recurrence_branches()
    {
        var cases = new (string Content, string? Code)[]
        {
            (Calendar(""), null),
            (Calendar("BEGIN:VTODO\r\nEND:VTODO\r\n"), null),
            ("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:synthetic\r\nDTSTART:20270402T093000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\nBEGIN:VCALENDAR", "malformed_calendar"),
            ("BEGIN:VCALENDAR\r\nVERSION:1.0\r\nEND:VCALENDAR\r\n", "unsupported_calendar_version"),
            (Calendar(Event("synthetic-quoted", "DTSTART;X-TEST=\":20270402T093000Z")), "malformed_calendar"),
            (Calendar(Event("synthetic-unbalanced", "DTSTART;TZID=\"Synthetic/Fixed:20270402T093000Z")), "malformed_calendar"),
            (Calendar(Event("synthetic-inverted", "DTSTART:20270402T110000Z\r\nDTEND:20270402T100000Z")), "invalid_event_range"),
            (Calendar(Event("synthetic-float-range", "DTSTART:20270402T110000\r\nDTEND:20270402T100000")), "invalid_event_range"),
            (Calendar(Event("synthetic-period", "DTSTART:20270402T100000Z\r\nRDATE;VALUE=PERIOD:20270402T120000Z/20270402T110000Z")), "invalid_recurrence_date"),
            (Calendar(Zone("Synthetic/Fixed", "+0800", "+0800") + Event("synthetic-fixed", "DTSTART;TZID=Synthetic/Fixed:20270402T093000\r\nDURATION:PT2H\r\nSUMMARY:Synthetic zoned")), null),
            (Calendar(Zone("Synthetic/Unsupported", "+0800", "+0700", "FREQ=DAILY") + Event("synthetic-unsupported", "DTSTART;TZID=Synthetic/Unsupported:20270402T093000\r\nSUMMARY:Synthetic unresolved")), null),
            (Calendar(Zone("Synthetic/Interval", "+0000", "+0000", "FREQ=YEARLY;INTERVAL=2;BYMONTH=1;BYDAY=1MO;BYSETPOS=1") + Event("synthetic-interval", "DTSTART;TZID=Synthetic/Interval:20270402T093000\r\nSUMMARY:Synthetic interval")), null),
            (Calendar(Zone("Synthetic/Count", "+0000", "+0100", "FREQ=YEARLY;COUNT=1", "RDATE:20220301T000000") + Event("synthetic-count", "DTSTART;TZID=Synthetic/Count:20270402T093000\r\nSUMMARY:Synthetic count")), null),
            (Calendar(Zone("Synthetic/Until", "+0000", "-0500", "FREQ=YEARLY;UNTIL=20300101T000000Z") + Event("synthetic-until", "DTSTART;TZID=Synthetic/Until:20270402T093000\r\nSUMMARY:Synthetic until")), null),
            (Calendar(Event("synthetic-all-day", "DTSTART;VALUE=DATE:20270402\r\nDURATION:P2D\r\nSUMMARY:Synthetic all day")), null),
            (Calendar(Event("synthetic-span", "DTSTART;VALUE=DATE:20270402\r\nDTEND;VALUE=DATE:20270405\r\nSUMMARY:Synthetic span")), null),
            (Calendar(Event("synthetic-float", "DTSTART:20270402T093000\r\nDTEND:20270402T103000\r\nSUMMARY:Synthetic floating")), null),
            (Calendar(Event("synthetic-utc", "DTSTART:20270402T093000Z\r\nDURATION:PT90M\r\nSUMMARY:Synthetic utc")), null),
            (Calendar(Event("synthetic-open", "DTSTART:20270402T093000Z\r\nSUMMARY:")), null),
            (Calendar(Event("synthetic-period-ok", "DTSTART:20270402T090000Z\r\nRDATE;VALUE=PERIOD:20270403T100000Z/20270403T110000Z\r\nRDATE:20270404T100000/20270404T110000\r\nRDATE:20270405T100000Z/PT1H\r\nEXDATE:20270406T100000Z")), null),
            (Calendar(Event("synthetic-kinds", "DTSTART:20270402T093000Z\r\nSUMMARY:Synthetic hotel\r\nX-TRIPIT-TYPE:car\r\nSTATUS:TENTATIVE")), null),
            ("BEGIN:VCALENDAR\r\nX-WR-TIMEZONE:UTC\r\nMETHOD:CANCEL\r\nBEGIN:VEVENT\r\nUID:synthetic-cancel\r\nSTATUS:CONFIRMED\r\nEND:VEVENT\r\nEND:VCALENDAR", null)
        };
        foreach (var (content, code) in cases)
        {
            TripItCalendarParseException? error = null;
            try { TripItCalendarParser.Parse(content, Checked); }
            catch (TripItCalendarParseException exception) { error = exception; }
            Assert.AreEqual(code, error?.Code, content);
        }
        var parsed = TripItCalendarParser.Parse(Calendar(Event("synthetic-known", "DTSTART:20270402T093000Z\r\nSUMMARY:Synthetic known")), Checked);
        var again = TripItCalendarParser.Parse(Calendar(Event("synthetic-known", "DTSTART:20270402T093000Z\r\nSUMMARY:Synthetic known")), Checked, new HashSet<string>([parsed.Items[0].Key]));
        Assert.AreEqual(parsed.Items[0].Key, Assert.ContainsSingle(again.KnownDuplicates!));
    }

    private static async Task ForceRetry(Host host, string id, string? state, int? attempt, HttpStatusCode expected)
    {
        host.Gateway.Override = (sql, _) =>
        {
            if (!sql.Contains("state='failed'", StringComparison.Ordinal) || !sql.Contains("SET state='submitting'", StringComparison.Ordinal)) return null;
            if (state is not null)
                host.Gateway.Inner.Query("UPDATE m07_reminders SET state=?,attempts=?,last_failure=NULL,claimed_at=?,updated_at=? WHERE id=?",
                    [state, state == "failed" ? 9 : 2, "2026-12-21T12:00:00.0000000Z", "2026-12-21T12:00:00.0000000Z", id], default).GetAwaiter().GetResult();
            else
            {
                host.Gateway.Inner.Query("DELETE FROM m07_reminder_attempts WHERE reminder_id=?", [id], default).GetAwaiter().GetResult();
                host.Gateway.Inner.Query("DELETE FROM m07_reminders WHERE id=?", [id], default).GetAwaiter().GetResult();
            }
            return ScriptGateway.Empty;
        };
        var response = await host.Send("POST", $"/api/v1/trips/{host.OwnerTrip}/reminders/{id}/retry", host.Owner, attempt is null ? null : new { attempt });
        Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync());
        host.Gateway.Override = null;
        if (state is null)
            await host.Gateway.Inner.Query("INSERT INTO m07_reminders(id,trip_id,key,kind,message,due_at,idempotency_key,state,attempts,created_at,updated_at) VALUES(?,?,'retry','deadline','Synthetic retry','2026-12-21T12:00:00.0000000Z',?,'failed',1,'2026-12-21T12:00:00.0000000Z','2026-12-21T12:00:00.0000000Z')",
                [id, host.OwnerTrip, "travel-reminder:" + id], default);
        else
            await host.Gateway.Inner.Query("UPDATE m07_reminders SET state='failed',attempts=1,last_failure='provider_failure',updated_at=? WHERE id=?",
                ["2026-12-21T12:00:00.0000000Z", id], default);
    }

    private static TripImportReview.ReviewChange Entry(ImportItem item) => (TripImportReview.ReviewChange)typeof(TripImportReview).GetMethod("CalendarEntry", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, ["trip", item, "source", "reference", Guid.NewGuid().ToString(), 1])!;

    private static string Resolve(string payload, ImportSelection[] selected, TripImportReview.ReviewView view, IReadOnlyList<(string Key, long Revision)>? revisions = null) =>
        (string)typeof(TripImportReview).GetMethod("ResolvePayload", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [payload, selected, view, revisions])!;

    private static TripImportReview.ReviewView View(params TripImportReview.ReviewConflict[] conflicts) => new("draft", "trip", 1, "draft", null, false, 0, [], null, [], conflicts, [], [],
        new(0, 0, 0, 0, conflicts.Length, 0), [], null, true);

    private static TripImportReview.ReviewConflict Conflict(string id, string? owner = null) => new(id, "itinerary", "target", "source", "source", "Synthetic conflict", [], owner);

    private static ImportItem Item(ImportItemKind kind, string title, ImportTime? time, ImportFieldStatus status = ImportFieldStatus.Suggested, bool cancelled = false,
        string[]? unknowns = null, string? rule = null, string[]? dates = null, string[]? excluded = null) =>
        new("synthetic-key", kind, new(title, status), time, new(cancelled ? "cancelled" : "synthetic", status), new("Synthetic place", status),
            new("Synthetic description", status), new("synthetic-reference", status), null, cancelled, unknowns ?? [], rule, dates, excluded);

    private static ImportTime Time(string? date, DateTimeOffset? start, DateTimeOffset? end, string? zone, bool allDay = false, bool floating = false,
        string? localStart = null, string? localEnd = null) => new(date, start, end, zone, allDay, floating, localStart, localEnd);

    private static string Calendar(string body) => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Travel//Synthetic//EN\r\n" + body + "END:VCALENDAR\r\n";

    private static string Event(string uid, string properties) => $"BEGIN:VEVENT\r\nUID:{uid}\r\nDTSTAMP:20261221T120000Z\r\n{properties}\r\nEND:VEVENT\r\n";

    private static string Zone(string id, string from, string to, string? rule = null, string? dates = null) =>
        "BEGIN:VTIMEZONE\r\nTZID:" + id + "\r\nBEGIN:STANDARD\r\nDTSTART:20200101T000000\r\nTZOFFSETFROM:" + from + "\r\nTZOFFSETTO:" + to +
        (rule is null ? "" : "\r\nRRULE:" + rule) + (dates is null ? "" : "\r\n" + dates) + "\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n";

    private static string Payload(string key, string source, bool missingKey = false) => JsonSerializer.Serialize(new
    {
        sources = new[] { new { id = source, key = "icalendar", reference = "tripit-calendar", type = "TripItCalendar", status = "unverified" } },
        reservations = Array.Empty<object>(),
        itinerary = new[] { new { key, title = "Synthetic", status = "unverified", sourceId = source, sourceReference = "tripit-calendar" } },
        documents = Array.Empty<object>(),
        transportation = Array.Empty<object>(),
        conflicts = new object[]
        {
            missingKey
                ? new { id = "duplicate:" + key, targetId = "target", sourceId = source, otherSourceId = source, detail = "Synthetic duplicate" }
                : new { id = "duplicate:" + key, key, targetId = "target", sourceId = source, otherSourceId = source, detail = "Synthetic duplicate" },
            new { id = "manual:" + key, targetId = "target", sourceId = source, otherSourceId = source, detail = "Synthetic manual" }
        },
        candidates = new[] { new { key, title = "Synthetic", status = "unverified", sourceId = source, sourceReference = "tripit-calendar", candidateId = "candidate-1", reviewOnly = false } },
        warnings = Array.Empty<string>()
    });

    private static object RichKeys(Signer rsa, Signer ec)
    {
        var even = rsa.Jwk("even");
        even["e"] = Encode([1, 0, 0]);
        var ecGeneric = ec.Jwk("ec", algorithm: null);
        return new
        {
            keys = new object[]
            {
                1, rsa.Jwk("key"), even, ecGeneric, rsa.Jwk("enc", use: "enc"), rsa.Jwk("ops", operations: new[] { "sign" }),
                new { kty = "oct", kid = "oct" }, new { kty = "RSA", kid = "" }, new { kty = "RSA", kid = new string('k', 257) },
                new { kty = "RSA", kid = "bad\u0001" }, new { kty = "RSA", kid = "short", n = Encode(new byte[16]), e = Encode([1, 0, 1]) },
                new { kty = "EC", kid = "curve", crv = "P-384", x = Encode(new byte[32]), y = Encode(new byte[32]) }
            }
        };
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static HttpResponseMessage Ok(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        public ScriptGateway Gateway { get; }
        public TestClock Clock { get; }
        public FakeDelivery Delivery { get; }
        public TemplateBridge Adapter { get; }
        public Signer Signer { get; }
        public Func<HttpRequestMessage, HttpResponseMessage> Feedback { get; set; }
        public Session? Owner { get; private set; }
        public string OwnerTrip => Owner!.Trip;
        private Host(WebApplication app, ScriptGateway gateway, TestClock clock, FakeDelivery delivery, TemplateBridge adapter, Signer signer)
        {
            this.app = app; client = app.GetTestClient(); Gateway = gateway; Clock = clock; Delivery = delivery; Adapter = adapter; Signer = signer;
            Feedback = _ => new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(new { html_url = "https://github.com/Jamula/Travel/issues/1" }) };
        }

        public static async Task<Host> Start(bool adapter = false, bool mcp = false, bool oauth = false, bool feedback = false)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            var configuration = new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin };
            if (feedback) configuration["Travel:FeedbackGitHubToken"] = "synthetic-github-feedback-token";
            if (oauth)
            {
                configuration["Travel:McpPublicOrigin"] = Origin;
                configuration["Travel:McpOAuthAudience"] = Origin;
                configuration["Travel:McpAuthorizationServers:0"] = Issuer;
                configuration["Travel:McpOAuthIssuers:0:Issuer"] = Issuer;
                configuration["Travel:McpOAuthIssuers:0:JwksUri"] = Keys;
            }
            builder.Configuration.AddInMemoryCollection(configuration);
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            var gateway = new ScriptGateway(new TestGateway());
            var clock = new TestClock();
            var delivery = new FakeDelivery();
            var bridge = new TemplateBridge();
            var signer = new Signer("RS256");
            var clients = new RoutingClients();
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.RemoveAll<ITravelNotificationDelivery>();
            builder.Services.AddSingleton<ITravelNotificationDelivery>(delivery);
            if (adapter) builder.Services.AddSingleton<ITripTemplateItinerary>(bridge);
            if (mcp)
            {
                builder.Services.AddMcp();
                builder.Services.RemoveAll<IHttpClientFactory>();
                builder.Services.AddSingleton<IHttpClientFactory>(clients);
            }
            var app = builder.Build();
            app.UseTravelApi();
            if (mcp) app.MapMcp();
            await app.StartAsync();
            var host = new Host(app, gateway, clock, delivery, bridge, signer);
            clients.Respond = name => name == "feedback" ? host.Feedback : (request => Ok(new { keys = new[] { signer.Jwk("key") } }));
            return host;
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic owner", tripSlug = "owner", tripTitle = "Owner trip" }, bootstrap: true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            Owner = SessionFrom(await Json(response), response);
            return Owner;
        }

        public async Task<Session> Member(Session owner, string role)
        {
            var invite = await Json(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", body: new { token = invite.GetProperty("token").GetString(), displayName = "Synthetic " + role });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Json(response), response);
        }

        public async Task Import(Session owner) => Assert.AreEqual(HttpStatusCode.Created, (await Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);

        public async Task<JsonElement[]> Dispatch(Session owner)
        {
            var response = await Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/dispatch", owner);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await Json(response)).GetProperty("reminders").EnumerateArray().ToArray();
        }

        public async Task<RpcResponse> Rpc(Session? session, string method, object parameters, string? accept = null, string? raw = null, string? protocol = null, bool origin = true, bool notification = false)
        {
            object request = notification ? new { jsonrpc = "2.0", method, @params = parameters } : new { jsonrpc = "2.0", id = 1, method, @params = parameters };
            using var message = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(raw ?? JsonSerializer.Serialize(request), Encoding.UTF8, "application/json") };
            if (accept is not null) message.Headers.TryAddWithoutValidation("Accept", accept);
            if (protocol is not null) message.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocol);
            if (origin) message.Headers.TryAddWithoutValidation("Origin", Origin);
            if (session is not null)
            {
                message.Headers.TryAddWithoutValidation("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                message.Headers.TryAddWithoutValidation(Http.CsrfHeader, session.Csrf);
            }
            var response = await client.SendAsync(message);
            if (response.StatusCode == HttpStatusCode.Accepted) return new(response.StatusCode, default);
            return new(response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, bool bootstrap = false, string? raw = null, bool origin = true, string? originValue = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (raw is not null) request.Content = new StringContent(raw, Encoding.UTF8, "application/json");
            else if (body is not null) request.Content = JsonContent.Create(body);
            if (origin) request.Headers.TryAddWithoutValidation("Origin", originValue ?? Origin);
            if (session is not null)
            {
                request.Headers.TryAddWithoutValidation("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.TryAddWithoutValidation(Http.CsrfHeader, session.Csrf);
            }
            if (bootstrap) request.Headers.TryAddWithoutValidation(Http.BootstrapHeader, Secret);
            return await client.SendAsync(request);
        }

        public async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("tripId").GetString()!, body.GetProperty("userId").GetString()!, cookie.Split(';')[0].Split('=', 2)[1], body.GetProperty("csrfToken").GetString()!);
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            Gateway.Inner.Dispose();
            Signer.Dispose();
        }
    }

    private sealed record Session(string Trip, string UserId, string Token, string Csrf);
    private sealed record RpcResponse(HttpStatusCode Status, JsonElement Body);

    private sealed class ScriptGateway(TestGateway inner) : IWorkerGateway
    {
        public static QueryResult Empty { get; } = new([]);
        public TestGateway Inner => inner;
        public Func<string, object?[]?, QueryResult?>? Override { get; set; }
        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
        {
            var forced = Override?.Invoke(sql, parameters);
            return forced is null ? inner.Query(sql, parameters, cancellationToken) : Task.FromResult(forced);
        }
        public Task<bool> Health(CancellationToken cancellationToken) => inner.Health(cancellationToken);
        public Task<bool> DocumentExists(string key, CancellationToken cancellationToken) => inner.DocumentExists(key, cancellationToken);
        public Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken) => inner.GetDocument(key, cancellationToken);
        public Task PutDocument(string key, byte[] content, CancellationToken cancellationToken) => inner.PutDocument(key, content, cancellationToken);
    }

    private sealed class TemplateBridge : ITripTemplateItinerary
    {
        public IReadOnlyList<TemplateEntry>? Entries { get; set; } = [];
        public Exception? CopyError { get; set; }
        public Task<IReadOnlyList<TemplateEntry>> ReadAsync(string tripId, CancellationToken token) => Task.FromResult(Entries!);
        public Task CopyAsync(string targetTripId, IReadOnlyList<TemplateEntry> entries, CancellationToken token) => CopyError is null ? Task.CompletedTask : Task.FromException(CopyError);
    }

    private sealed class FakeDelivery : ITravelNotificationDelivery
    {
        public TravelNotificationStatus Next { get; set; } = TravelNotificationStatus.Accepted;
        public Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token) => Task.FromResult(new TravelNotificationResult(Next));
    }

    private sealed class RoutingClients : IHttpClientFactory
    {
        public Func<string, Func<HttpRequestMessage, HttpResponseMessage>> Respond { get; set; } = _ => _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public HttpClient CreateClient(string name) => new(new Handler(request => Task.FromResult(Respond(name)(request))), false) { Timeout = Timeout.InfiniteTimeSpan };
        private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
        }
    }

    private sealed class Fixture : IHttpClientFactory
    {
        private readonly Func<string, CancellationToken, Task<HttpResponseMessage>> handler;
        private readonly TravelOptions options = new() { McpPublicOrigin = Origin, McpOAuthAudience = Origin, McpAuthorizationServers = [Issuer], McpOAuthIssuers = [new() { Issuer = Issuer, JwksUri = Keys }] };
        private McpJwtValidator? validator;
        public TestClock Clock { get; } = new();
        public Fixture(Signer signer, Func<string, CancellationToken, Task<HttpResponseMessage>> handler) { this.handler = handler; }
        public async Task<Token> Validate(string value, string issuer = Issuer, string keys = Keys)
        {
            options.McpAuthorizationServers = [issuer];
            options.McpOAuthIssuers = [new() { Issuer = issuer, JwksUri = keys }];
            validator ??= new McpJwtValidator(Options.Create(options), this, Clock, new Development());
            var task = (Task)typeof(McpJwtValidator).GetMethod("Validate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(validator, [value, "/mcp", CancellationToken.None])!;
            await task;
            var result = task.GetType().GetProperty("Result")!.GetValue(task);
            return result is null ? null! : new("read", (string)result.GetType().GetProperty("Scope")!.GetValue(result)!);
        }
        public HttpClient CreateClient(string name) => new(new Handler((request, token) => handler(request.RequestUri!.AbsoluteUri, token)), false) { Timeout = Timeout.InfiniteTimeSpan };
        private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
        }
        private sealed class Development : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = "Development";
            public string ApplicationName { get; set; } = "Travel.Api.Tests";
            public string ContentRootPath { get; set; } = "";
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }
    }

    private sealed record Token(string Kind, string Scope);

    private sealed class Signer : IDisposable
    {
        private readonly RSA rsa = RSA.Create(2048);
        private readonly ECDsa ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly string algorithm;
        public Signer(string algorithm) => this.algorithm = algorithm;
        public Dictionary<string, object?> Jwk(string kid, string? algorithm = "default", string? use = "sig", object? operations = null)
        {
            var result = new Dictionary<string, object?> { ["kid"] = kid, ["kty"] = this.algorithm == "ES256" ? "EC" : "RSA" };
            if (algorithm == "default") algorithm = this.algorithm;
            if (algorithm is not null) result["alg"] = algorithm;
            if (use is not null) result["use"] = use;
            if (operations is not null) result["key_ops"] = operations;
            if (this.algorithm != "ES256")
            {
                var parameters = rsa.ExportParameters(false);
                result["n"] = Encode(parameters.Modulus!);
                result["e"] = Encode(parameters.Exponent!);
            }
            else
            {
                var parameters = ec.ExportParameters(false);
                result["crv"] = "P-256";
                result["x"] = Encode(parameters.Q.X!);
                result["y"] = Encode(parameters.Q.Y!);
            }
            return result;
        }
        public string Token(string kid, string? scope, string issuer = Issuer, string? subject = null)
        {
            var header = new Dictionary<string, object?> { ["alg"] = algorithm, ["kid"] = kid };
            var body = new Dictionary<string, object?> { ["iss"] = issuer, ["sub"] = subject ?? "subject", ["aud"] = Origin, ["exp"] = new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds() };
            if (scope is not null) body["scope"] = scope;
            var data = Encode(JsonSerializer.SerializeToUtf8Bytes(header)) + "." + Encode(JsonSerializer.SerializeToUtf8Bytes(body));
            var signature = algorithm == "ES256"
                ? ec.SignData(Encoding.ASCII.GetBytes(data), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                : rsa.SignData(Encoding.ASCII.GetBytes(data), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return data + "." + Encode(signature);
        }
        public void Dispose() { rsa.Dispose(); ec.Dispose(); }
    }
}
