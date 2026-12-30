using System.Net;
using System.Net.Http.Json;
using System.Text;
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
public sealed class ExistingTripImportE2ETests
{
    private const string Calendar = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Synthetic Travel E2E//EN
        BEGIN:VEVENT
        UID:synthetic-e2e-arrival
        DTSTAMP:20270401T120000Z
        DTSTART;TZID=Asia/Singapore:20270402T093000
        DTEND;TZID=Asia/Singapore:20270402T103000
        SUMMARY:Synthetic E2E arrival
        X-TRIPIT-TYPE:activity
        END:VEVENT
        END:VCALENDAR
        """;

    [TestMethod]
    public async Task Checked_in_mixed_calendar_blocks_unsupported_candidates_and_commits_its_supported_subset_without_duplicates()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var basePath = $"/api/v1/trips/{owner.Trip}/imports";
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TripIt", "tripit-style-mixed.ics"));
        var response = await host.Send("POST", $"{basePath}/preview", owner, new { source = "icalendar", content = fixture });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var preview = await Body(response);
        var candidates = preview.GetProperty("candidates").EnumerateArray().ToArray();
        Assert.AreEqual(4, candidates.Length);
        Assert.AreEqual(2, preview.GetProperty("changes").GetArrayLength());
        var flight = candidates.Single(item => item.Get("title") == "Synthetic flight: AAA to BBB");
        var lodging = candidates.Single(item => item.Get("title") == "Synthetic lodging");
        Assert.IsFalse(flight.GetProperty("reviewOnly").GetBoolean());
        Assert.AreEqual("itinerary", flight.Get("kind"));
        Assert.AreEqual("flight", flight.Get("itemKind"));
        Assert.AreEqual("2027-04-02T09:30:00Z", flight.Get("startsAtUtc"));
        Assert.AreEqual("opaque-field", flight.GetProperty("unknownValues").GetProperty("X-TRAVEL-SYNTHETIC-EXTRA")[0].GetString());
        Assert.IsFalse(lodging.GetProperty("reviewOnly").GetBoolean());
        Assert.AreEqual("itinerary", lodging.Get("kind"));
        Assert.AreEqual("lodging", lodging.Get("itemKind"));
        var allDay = candidates.Single(item => item.Get("title") == "Synthetic all-day activity");
        Assert.IsTrue(allDay.GetProperty("reviewOnly").GetBoolean());
        Assert.IsTrue(allDay.GetProperty("allDay").GetBoolean());
        Assert.AreEqual("2027-04-04", allDay.Get("localEnd"));
        Assert.AreEqual(JsonValueKind.Null, allDay.GetProperty("startsAtUtc").ValueKind);
        var floating = candidates.Single(item => item.Get("title") == "Synthetic walk");
        Assert.IsTrue(floating.GetProperty("reviewOnly").GetBoolean());
        Assert.IsTrue(floating.GetProperty("floating").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, floating.GetProperty("startsAtUtc").ValueKind);
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));
        var draft = preview.Get("draftId");
        var confirmation = await host.Send("POST", $"{basePath}/{draft}/confirm", owner, new { revision = 1 });
        Assert.AreEqual(HttpStatusCode.OK, confirmation.StatusCode, await confirmation.Content.ReadAsStringAsync());
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));
        var unsupported = await host.Send("POST", $"{basePath}/{draft}/commit", owner, new { revision = 2 });
        Assert.AreEqual(HttpStatusCode.Conflict, unsupported.StatusCode);
        Assert.AreEqual("import_unsupported", (await Body(unsupported)).GetProperty("error").Get("code"));
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));

        const string eventStart = "BEGIN:VEVENT\r\n";
        const string eventEnd = "END:VEVENT\r\n";
        var parts = fixture.Split(eventStart, StringSplitOptions.None);
        var supported = parts[0] + string.Concat(parts.Skip(1)
            .Where(part => part.StartsWith("UID:synthetic-flight@", StringComparison.Ordinal) || part.StartsWith("UID:synthetic-lodging@", StringComparison.Ordinal))
            .Select(part => eventStart + part.Split(eventEnd, 2)[0] + eventEnd)) + "END:VCALENDAR\r\n";
        var supportedResponse = await host.Send("POST", $"{basePath}/preview", owner, new { source = "icalendar", content = supported });
        Assert.AreEqual(HttpStatusCode.Created, supportedResponse.StatusCode, await supportedResponse.Content.ReadAsStringAsync());
        var supportedPreview = await Body(supportedResponse);
        Assert.IsTrue(supportedPreview.GetProperty("canCommit").GetBoolean());
        CollectionAssert.AreEquivalent(new[] { flight.Get("key"), lodging.Get("key") },
            supportedPreview.GetProperty("candidates").EnumerateArray().Select(item => item.Get("key")).ToArray());
        draft = supportedPreview.Get("draftId");
        confirmation = await host.Send("POST", $"{basePath}/{draft}/confirm", owner, new { revision = 1 });
        Assert.AreEqual(HttpStatusCode.OK, confirmation.StatusCode, await confirmation.Content.ReadAsStringAsync());
        var commit = await host.Send("POST", $"{basePath}/{draft}/commit", owner, new { revision = 2 });
        Assert.AreEqual(HttpStatusCode.OK, commit.StatusCode, await commit.Content.ReadAsStringAsync());
        var result = await Body(commit);
        Assert.IsTrue(result.GetProperty("imported").GetBoolean());
        Assert.AreEqual(2, result.GetProperty("counts").GetProperty("itinerary").GetInt32());
        var itinerary = (await Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/itinerary", owner))).GetProperty("itinerary").EnumerateArray().ToArray();
        CollectionAssert.AreEquivalent(new[] { flight.Get("key"), lodging.Get("key") }, itinerary.Select(item => item.Get("key")).ToArray());
        Assert.AreEqual("2027-04-02T09:30:00Z", itinerary.Single(item => item.Get("key") == flight.Get("key")).Get("startsAtUtc"));
        var replayCommit = await host.Send("POST", $"{basePath}/{draft}/commit", owner, new { revision = 3 });
        Assert.AreEqual(HttpStatusCode.OK, replayCommit.StatusCode, await replayCommit.Content.ReadAsStringAsync());
        Assert.IsFalse((await Body(replayCommit)).GetProperty("imported").GetBoolean());

        var replay = await host.Send("POST", $"{basePath}/preview", owner, new { source = "icalendar", content = supported });
        Assert.AreEqual(HttpStatusCode.Created, replay.StatusCode, await replay.Content.ReadAsStringAsync());
        var repeated = await Body(replay);
        Assert.AreEqual(2, repeated.GetProperty("duplicates").GetInt32());
        CollectionAssert.AreEquivalent(new[] { flight.Get("key"), lodging.Get("key") },
            repeated.GetProperty("conflicts").EnumerateArray().Select(item => item.Get("id")["duplicate:".Length..]).ToArray());
        Assert.AreEqual(2, await host.Count("itinerary_entries", owner.Trip));
        var rollback = await host.Send("POST", $"{basePath}/{draft}/rollback", owner, new { revision = 3 });
        Assert.AreEqual(HttpStatusCode.OK, rollback.StatusCode, await rollback.Content.ReadAsStringAsync());
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));
        Assert.AreEqual(0, await host.Count("m08_import_records", owner.Trip));
    }

    [TestMethod]
    public async Task Calendar_source_requires_owner_approval_and_replays_without_duplicate_records()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var viewer = await host.Member(owner, "viewer");
        var editor = await host.Member(owner, "editor");
        var basePath = $"/api/v1/trips/{owner.Trip}/imports";

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("POST", $"{basePath}/icalendar/preview",
            body: Calendar, mediaType: "text/calendar")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"{basePath}/icalendar/preview", viewer,
            Calendar, "text/calendar")).StatusCode);
        const string sentinel = "synthetic-private-data-sentinel";
        var malformed = await host.Send("POST", $"{basePath}/preview", owner, new { source = "icalendar", content = "not a calendar\n" + sentinel });
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode, await malformed.Content.ReadAsStringAsync());
        Assert.AreEqual("malformed_calendar", (await Body(malformed)).GetProperty("error").Get("code"));
        Assert.IsFalse((await malformed.Content.ReadAsStringAsync()).Contains(sentinel, StringComparison.Ordinal));
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));

        var parsed = await host.Send("POST", $"{basePath}/icalendar/preview", owner, Calendar, "text/calendar");
        Assert.AreEqual(HttpStatusCode.OK, parsed.StatusCode, await parsed.Content.ReadAsStringAsync());
        var parsedBody = await Body(parsed);
        var source = parsedBody.GetProperty("source");
        Assert.AreEqual("TripItCalendar", source.Get("type"));
        Assert.AreEqual(1, parsedBody.GetProperty("items").GetArrayLength());
        var eventKey = parsedBody.GetProperty("items")[0].Get("key");
        Assert.IsFalse(string.IsNullOrWhiteSpace(eventKey));
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));

        var denied = await host.Send("POST", $"{basePath}/preview", editor, new { source = "icalendar", content = Calendar });
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode, await denied.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"{basePath}/preview", viewer,
            new { source = "icalendar", content = Calendar })).StatusCode);
        var draftResponse = await host.Send("POST", $"{basePath}/preview", owner, new { source = "icalendar", content = Calendar });
        Assert.IsTrue(draftResponse.IsSuccessStatusCode, await draftResponse.Content.ReadAsStringAsync());
        var draft = await Body(draftResponse);
        var draftId = draft.Get("draftId");
        var revision = draft.GetProperty("revision").GetInt64();
        Assert.IsFalse(string.IsNullOrWhiteSpace(draftId));
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("GET", $"{basePath}/{draftId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", $"{basePath}/{draftId}", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", $"{basePath}/{draftId}", viewer)).StatusCode);
        var ownerDraft = await host.Send("GET", $"{basePath}/{draftId}", owner);
        Assert.AreEqual(HttpStatusCode.OK, ownerDraft.StatusCode, await ownerDraft.Content.ReadAsStringAsync());
        Assert.AreEqual(draftId, (await Body(ownerDraft)).Get("draftId"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"{basePath}/{draftId}/confirm", viewer,
            new { revision })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"{basePath}/{draftId}/commit", editor,
            new { revision })).StatusCode);
        var unconfirmed = await host.Send("POST", $"{basePath}/{draftId}/commit", owner, new { revision });
        Assert.AreEqual(HttpStatusCode.Conflict, unconfirmed.StatusCode, await unconfirmed.Content.ReadAsStringAsync());
        Assert.AreEqual("import_not_confirmed", (await Body(unconfirmed)).GetProperty("error").Get("code"));
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));

        var confirmedResponse = await host.Send("POST", $"{basePath}/{draftId}/confirm", owner, new { revision });
        Assert.IsTrue(confirmedResponse.IsSuccessStatusCode, await confirmedResponse.Content.ReadAsStringAsync());
        var confirmed = await Body(confirmedResponse);
        Assert.AreEqual(draftId, confirmed.Get("draftId"));
        Assert.AreEqual("confirmed", confirmed.Get("state"));
        revision = confirmed.GetProperty("revision").GetInt64();
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));

        var commit = await host.Send("POST", $"{basePath}/{draftId}/commit", owner, new { revision });
        Assert.IsTrue(commit.IsSuccessStatusCode, await commit.Content.ReadAsStringAsync());
        var committed = await Body(commit);
        Assert.IsTrue(committed.GetProperty("imported").GetBoolean());
        Assert.AreEqual(0, committed.GetProperty("duplicates").GetInt32());
        Assert.AreEqual("committed", committed.Get("state"));
        var importId = committed.Get("importId");
        Assert.IsFalse(string.IsNullOrWhiteSpace(importId));
        revision = committed.GetProperty("revision").GetInt64();
        var itinerary = await Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/itinerary", owner));
        Assert.AreEqual(1, itinerary.GetProperty("itinerary").GetArrayLength());
        var stored = itinerary.GetProperty("itinerary")[0];
        Assert.AreEqual("Synthetic E2E arrival", stored.Get("title"));
        Assert.AreEqual("2027-04-02T01:30:00Z", stored.Get("startsAtUtc"));
        Assert.AreEqual("Asia/Singapore", stored.Get("timeZone"));
        var storedId = stored.Get("id");

        var replay = await host.Send("POST", $"{basePath}/{draftId}/commit", owner, new { revision });
        Assert.IsTrue(replay.IsSuccessStatusCode, await replay.Content.ReadAsStringAsync());
        var replayed = await Body(replay);
        Assert.IsFalse(replayed.GetProperty("imported").GetBoolean());
        Assert.AreEqual(1, replayed.GetProperty("duplicates").GetInt32());
        Assert.AreEqual(importId, replayed.Get("importId"));
        var replayDraft = await host.Send("POST", $"{basePath}/preview", owner, new { source = "icalendar", content = Calendar });
        Assert.IsTrue(replayDraft.IsSuccessStatusCode, await replayDraft.Content.ReadAsStringAsync());
        var repeated = await Body(replayDraft);
        Assert.IsTrue(repeated.GetProperty("duplicateKeys").EnumerateArray().Any(item => item.GetString() == eventKey));
        Assert.IsTrue(repeated.GetProperty("conflicts").EnumerateArray().Any(item => item.Get("id") == $"duplicate:{eventKey}"));
        var repeatedId = repeated.Get("draftId");
        Assert.AreNotEqual(draftId, repeatedId);
        var repeatedRevision = repeated.GetProperty("revision").GetInt64();
        var repeatConfirmed = await host.Send("POST", $"{basePath}/{repeatedId}/confirm", owner, new
        {
            revision = repeatedRevision,
            selections = new[] { new { conflictId = $"duplicate:{eventKey}", choice = "keep-existing" } }
        });
        Assert.IsTrue(repeatConfirmed.IsSuccessStatusCode, await repeatConfirmed.Content.ReadAsStringAsync());
        repeatedRevision = (await Body(repeatConfirmed)).GetProperty("revision").GetInt64();
        var repeatCommit = await host.Send("POST", $"{basePath}/{repeatedId}/commit", owner, new { revision = repeatedRevision });
        Assert.IsTrue(repeatCommit.IsSuccessStatusCode, await repeatCommit.Content.ReadAsStringAsync());
        var repeatCommitted = await Body(repeatCommit);
        Assert.IsFalse(repeatCommitted.GetProperty("imported").GetBoolean());
        Assert.AreEqual(1, repeatCommitted.GetProperty("duplicates").GetInt32());
        var replayItinerary = await Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/itinerary", owner));
        Assert.AreEqual(1, replayItinerary.GetProperty("itinerary").GetArrayLength());
        Assert.AreEqual(storedId, replayItinerary.GetProperty("itinerary")[0].Get("id"));
        Assert.AreEqual(1, await host.Count("m08_import_records", owner.Trip));

        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"{basePath}/{draftId}/rollback", editor,
            new { revision })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"{basePath}/{draftId}/rollback", viewer,
            new { revision })).StatusCode);
        Assert.AreEqual(1, await host.Count("itinerary_entries", owner.Trip));
        var rollback = await host.Send("POST", $"{basePath}/{draftId}/rollback", owner, new { revision });
        Assert.IsTrue(rollback.IsSuccessStatusCode, await rollback.Content.ReadAsStringAsync());
        Assert.AreEqual("rolled_back", (await Body(rollback)).Get("state"));
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));
        Assert.AreEqual(0, await host.Count("m08_import_records", owner.Trip));
    }

    [TestMethod]
    public async Task Calendar_preview_and_commit_never_cross_trip_boundaries()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var otherTrip = await host.Trip(owner, "other");
        var other = await host.Member(owner, "owner", otherTrip);
        var basePath = $"/api/v1/trips/{owner.Trip}/imports";
        var preview = await host.Send("POST", $"{basePath}/preview", owner, new { source = "icalendar", content = Calendar });
        Assert.IsTrue(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        var draft = await Body(preview);
        var draftId = draft.Get("draftId");
        var revision = draft.GetProperty("revision").GetInt64();
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"{basePath}/preview", other,
            new { source = "icalendar", content = Calendar })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"{basePath}/{draftId}", other)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"{basePath}/{draftId}/confirm", other,
            new { revision })).StatusCode);
        var otherPath = $"/api/v1/trips/{other.Trip}/imports/{draftId}";
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"{otherPath}/confirm", other,
            new { revision })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"{otherPath}/commit", other,
            new { revision })).StatusCode);
        var confirmed = await host.Send("POST", $"{basePath}/{draftId}/confirm", owner, new { revision });
        Assert.IsTrue(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());
        revision = (await Body(confirmed)).GetProperty("revision").GetInt64();
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"{basePath}/{draftId}/commit", other,
            new { revision })).StatusCode);
        var committed = await host.Send("POST", $"{basePath}/{draftId}/commit", owner, new { revision });
        Assert.IsTrue(committed.IsSuccessStatusCode, await committed.Content.ReadAsStringAsync());
        revision = (await Body(committed)).GetProperty("revision").GetInt64();
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"{basePath}/{draftId}/rollback", other,
            new { revision })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"{otherPath}/rollback", other,
            new { revision })).StatusCode);
        Assert.AreEqual(1, await host.Count("itinerary_entries", owner.Trip));
        Assert.AreEqual(0, await host.Count("itinerary_entries", other.Trip));
        var rollback = await host.Send("POST", $"{basePath}/{draftId}/rollback", owner, new { revision });
        Assert.IsTrue(rollback.IsSuccessStatusCode, await rollback.Content.ReadAsStringAsync());
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));
        Assert.AreEqual(0, await host.Count("itinerary_entries", other.Trip));
    }

    [TestMethod]
    public async Task Conflicts_require_owner_selection_and_prewrite_failure_is_rejected()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var basePath = $"/api/v1/trips/{owner.Trip}/imports";
        var preview = await host.Send("POST", $"{basePath}/preview", owner, new { fixture = "SG-TEST" });
        Assert.IsTrue(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        var draft = await Body(preview);
        var draftId = draft.Get("draftId");
        var revision = draft.GetProperty("revision").GetInt64();
        var conflicts = draft.GetProperty("conflicts");
        Assert.AreEqual(1, conflicts.GetArrayLength());
        var conflictId = conflicts[0].Get("id");
        var missingSelection = await host.Send("POST", $"{basePath}/{draftId}/confirm", owner, new { revision });
        Assert.AreEqual(HttpStatusCode.BadRequest, missingSelection.StatusCode, await missingSelection.Content.ReadAsStringAsync());
        Assert.AreEqual("import_selection", (await Body(missingSelection)).GetProperty("error").Get("code"));
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));

        var confirmedResponse = await host.Send("POST", $"{basePath}/{draftId}/confirm", owner,
            new { revision, selections = new[] { new { conflictId, choice = "keep-existing" } } });
        Assert.IsTrue(confirmedResponse.IsSuccessStatusCode, await confirmedResponse.Content.ReadAsStringAsync());
        var confirmed = await Body(confirmedResponse);
        revision = confirmed.GetProperty("revision").GetInt64();
        Assert.AreEqual("confirmed", confirmed.Get("state"));
        var failed = await host.Send("POST", $"{basePath}/{draftId}/commit", owner, new { revision, scenario = "rollback" });
        Assert.AreEqual(HttpStatusCode.Conflict, failed.StatusCode, await failed.Content.ReadAsStringAsync());
        Assert.AreEqual("import_rollback", (await Body(failed)).GetProperty("error").Get("code"));
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));
        Assert.AreEqual(0, await host.Count("reservations", owner.Trip));
        Assert.AreEqual(0, await host.Count("sources", owner.Trip));

        var commit = await host.Send("POST", $"{basePath}/{draftId}/commit", owner, new { revision });
        Assert.IsTrue(commit.IsSuccessStatusCode, await commit.Content.ReadAsStringAsync());
        Assert.IsTrue((await Body(commit)).GetProperty("imported").GetBoolean());
        Assert.AreEqual(3, await host.Count("itinerary_entries", owner.Trip));
        Assert.AreEqual(2, await host.Count("reservations", owner.Trip));
    }

    [TestMethod]
    public async Task Persistence_failure_after_partial_writes_rolls_back_and_allows_retry()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var basePath = $"/api/v1/trips/{owner.Trip}/imports";
        var preview = await host.Send("POST", $"{basePath}/preview", owner, new { source = "icalendar", content = Calendar });
        Assert.IsTrue(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        var draft = await Body(preview);
        var draftId = draft.Get("draftId");
        var revision = draft.GetProperty("revision").GetInt64();
        var confirmed = await host.Send("POST", $"{basePath}/{draftId}/confirm", owner, new { revision });
        Assert.IsTrue(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());
        revision = (await Body(confirmed)).GetProperty("revision").GetInt64();
        await host.Query("""
            CREATE TRIGGER e2e_partial_failure AFTER INSERT ON itinerary_entries
            WHEN EXISTS(SELECT 1 FROM sources WHERE trip_id=NEW.trip_id AND key='icalendar')
              AND EXISTS(SELECT 1 FROM m08_import_records WHERE trip_id=NEW.trip_id AND record_key=NEW.key)
            BEGIN SELECT RAISE(ABORT,'synthetic failure after source and record writes'); END
            """);

        var failed = await host.Send("POST", $"{basePath}/{draftId}/commit", owner, new { revision });
        Assert.AreEqual(HttpStatusCode.InternalServerError, failed.StatusCode, await failed.Content.ReadAsStringAsync());
        Assert.AreEqual("internal_error", (await Body(failed)).GetProperty("error").Get("code"));
        var failureText = await failed.Content.ReadAsStringAsync();
        Assert.IsFalse(failureText.Contains("synthetic failure after source and record writes", StringComparison.Ordinal));
        Assert.IsFalse(failureText.Contains("e2e_partial_failure", StringComparison.Ordinal));
        Assert.AreEqual(0, await host.Count("m08_import_commands", owner.Trip));
        Assert.AreEqual(0, await host.Count("m08_import_records", owner.Trip));
        Assert.AreEqual(0, await host.Count("sources", owner.Trip));
        Assert.AreEqual(0, await host.Count("itinerary_entries", owner.Trip));
        var unchanged = (await host.Query("SELECT state,revision FROM m08_import_drafts WHERE id=?", [draftId])).First!.Value;
        Assert.AreEqual("confirmed", unchanged.Text("state"));
        Assert.AreEqual(revision, unchanged.Number("revision"));

        await host.Query("DROP TRIGGER e2e_partial_failure");
        var retry = await host.Send("POST", $"{basePath}/{draftId}/commit", owner, new { revision });
        Assert.IsTrue(retry.IsSuccessStatusCode, await retry.Content.ReadAsStringAsync());
        var committed = await Body(retry);
        Assert.IsTrue(committed.GetProperty("imported").GetBoolean());
        Assert.AreEqual("committed", committed.Get("state"));
        Assert.AreEqual(revision + 1, committed.GetProperty("revision").GetInt64());
        Assert.AreEqual(1, await host.Count("m08_import_commands", owner.Trip));
        Assert.AreEqual(1, await host.Count("m08_import_records", owner.Trip));
        Assert.AreEqual(1, await host.Count("sources", owner.Trip));
        Assert.AreEqual(1, await host.Count("itinerary_entries", owner.Trip));
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed record Session(string Trip, string Token, string Csrf);

    private sealed class Host(WebApplication app, TestGateway gateway, HttpClient client) : IAsyncDisposable
    {
        private const string Origin = "https://travel.test";
        private const string Secret = "synthetic-m08-e2e-bootstrap-test-only";

        public static async Task<Host> Start()
        {
            var gateway = new TestGateway();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(new TestClock());
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, gateway, app.GetTestClient());
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic E2E owner", tripTitle = "Synthetic E2E trip", tripSlug = "synthetic" }, secret: Secret);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Auth(response);
        }

        public async Task<string> Trip(Session owner, string slug)
        {
            var response = await Send("POST", "/api/v1/trips", owner, new { title = "Synthetic other E2E trip", slug });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await Body(response)).Get("id");
        }

        public async Task<Session> Member(Session owner, string role, string? trip = null)
        {
            var invite = await Send("POST", "/api/v1/auth/invites", owner, new { tripId = trip ?? owner.Trip, role });
            Assert.AreEqual(HttpStatusCode.Created, invite.StatusCode);
            var inviteBody = await Body(invite);
            var redeemed = await Send("POST", "/api/v1/auth/accept-invite", body: new { token = inviteBody.Get("token"), displayName = "Synthetic " + role });
            Assert.AreEqual(HttpStatusCode.OK, redeemed.StatusCode, await redeemed.Content.ReadAsStringAsync());
            return await Auth(redeemed);
        }

        public async Task<int> Count(string table, string trip) =>
            (int)(await gateway.Query($"SELECT COUNT(*) AS count FROM {table} WHERE trip_id=?", [trip], default)).First!.Value.Number("count");

        public Task<QueryResult> Query(string sql, object?[]? parameters = null) => gateway.Query(sql, parameters ?? [], default);

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null,
            string? mediaType = null, string? secret = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null)
                request.Content = mediaType is null ? JsonContent.Create(body) : new StringContent((string)body, Encoding.UTF8, mediaType);
            request.Headers.Add("Origin", Origin);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
            return await client.SendAsync(request);
        }

        private static async Task<Session> Auth(HttpResponseMessage response)
        {
            var body = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.Get("tripId"), cookie.Split(';')[0].Split('=', 2)[1], body.Get("csrfToken"));
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
            gateway.Dispose();
        }
    }
}
