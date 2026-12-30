using System.Net;
using System.Net.Http.Json;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
public sealed class TripImportReviewTests
{
    private const string Origin = "https://travel.test";
    private const string Calendar = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Travel//Synthetic//EN\r\nBEGIN:VEVENT\r\nUID:synthetic-event\r\nDTSTAMP:20261221T120000Z\r\nDTSTART:20270402T093000Z\r\nDTEND:20270402T103000Z\r\nSUMMARY:Synthetic calendar activity\r\nX-TRIPIT-TYPE:activity\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

    [TestMethod]
    public async Task Preview_is_owner_only_and_commit_requires_exact_confirmation_and_conflict_selection()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.Member(owner, "editor");
        var viewer = await host.Member(owner, "viewer");
        var path = $"/api/v1/trips/{owner.Trip}/imports";
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("POST", path + "/preview", body: new { fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", path + "/preview", editor, new { fixture = "SG-TEST" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", path + "/preview", viewer, new { fixture = "SG-TEST" })).StatusCode);
        var preview = await host.Send("POST", path + "/preview", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.Created, preview.StatusCode, await preview.Content.ReadAsStringAsync());
        var draft = await Body(preview);
        var id = draft.Get("draftId");
        Assert.AreEqual("draft", draft.Get("state"));
        Assert.AreEqual(1L, draft.GetProperty("revision").GetInt64());
        Assert.AreEqual(1, draft.GetProperty("conflicts").GetArrayLength());
        Assert.IsTrue(draft.GetProperty("conflicts")[0].GetProperty("canKeepExisting").GetBoolean());
        Assert.IsFalse(draft.GetProperty("conflicts")[0].GetProperty("canAcceptImport").GetBoolean());
        Assert.AreEqual("reservations", draft.GetProperty("changes")[0].Get("kind"));
        Assert.AreEqual("SG-TEST:hotel", draft.GetProperty("sources").EnumerateArray().First(source => source.Get("key") == "hotel").Get("reference"));
        Assert.AreEqual(0, await host.Count("trip_imports"));
        Assert.AreEqual(0, await host.Count("sources"));
        var commit = path + "/" + id + "/commit";
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", commit, owner, new { revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", path + "/" + id, editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", path + "/" + id + "/confirm", viewer, new { revision = 1 })).StatusCode);
        var missing = await host.Send("POST", path + "/" + id + "/confirm", owner, new { revision = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        StringAssert.Contains(await missing.Content.ReadAsStringAsync(), "import_selection");
        var conflict = draft.GetProperty("conflicts")[0].Get("id");
        var confirm = await host.Send("POST", path + "/" + id + "/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = conflict, choice = "accept-import" } } });
        Assert.AreEqual(HttpStatusCode.BadRequest, confirm.StatusCode, await confirm.Content.ReadAsStringAsync());
        confirm = await host.Send("POST", path + "/" + id + "/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = conflict, choice = "keep-existing" } } });
        Assert.AreEqual(HttpStatusCode.OK, confirm.StatusCode, await confirm.Content.ReadAsStringAsync());
        Assert.AreEqual(2L, (await Body(confirm)).GetProperty("revision").GetInt64());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", commit, owner, new { revision = 1 })).StatusCode);
        var failure = await host.Send("POST", commit, owner, new { revision = 2, scenario = "rollback" });
        Assert.AreEqual(HttpStatusCode.Conflict, failure.StatusCode);
        StringAssert.Contains(await failure.Content.ReadAsStringAsync(), "import_rollback");
        Assert.AreEqual(0, await host.Count("trip_imports"));
        var committed = await host.Send("POST", commit, owner, new { revision = 2 });
        Assert.AreEqual(HttpStatusCode.OK, committed.StatusCode, await committed.Content.ReadAsStringAsync());
        var result = await Body(committed);
        Assert.AreEqual("committed", result.Get("state"));
        Assert.AreEqual(3L, result.GetProperty("revision").GetInt64());
        Assert.IsTrue(result.GetProperty("imported").GetBoolean());
        Assert.AreEqual(0, result.GetProperty("duplicates").GetInt32());
        Assert.AreEqual(1, await host.Count("trip_imports"));
        var retry = await Body(await host.Send("POST", commit, owner, new { revision = 2 }));
        Assert.AreEqual(result.Get("importId"), retry.Get("importId"));
        Assert.IsFalse(retry.GetProperty("imported").GetBoolean());
        Assert.AreEqual(1, retry.GetProperty("duplicates").GetInt32());
        Assert.AreEqual(1, await host.Count("trip_imports"));
        Assert.AreEqual(3, await host.Count("itinerary_entries"));
    }

    [TestMethod]
    public async Task Rollback_is_atomic_and_preserves_membership_and_preexisting_imports()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.Member(owner, "editor");
        var path = $"/api/v1/trips/{owner.Trip}/imports";
        var draft = await Body(await host.Send("POST", path + "/preview", owner, new { fixture = "SG-TEST" }));
        var id = draft.Get("draftId");
        var conflict = draft.GetProperty("conflicts")[0].Get("id");
        await host.Send("POST", path + "/" + id + "/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = conflict, choice = "keep-existing" } } });
        await host.Send("POST", path + "/" + id + "/commit", owner, new { revision = 2 });
        Assert.AreEqual(1, await host.Count("travel_documents"));
        var rollback = await host.Send("POST", path + "/" + id + "/rollback", owner, new { revision = 3 });
        Assert.AreEqual(HttpStatusCode.OK, rollback.StatusCode, await rollback.Content.ReadAsStringAsync());
        var result = await Body(rollback);
        Assert.AreEqual("rolled_back", result.Get("state"));
        Assert.AreEqual(4L, result.GetProperty("revision").GetInt64());
        foreach (var table in new[] { "trip_imports", "sources", "reservations", "itinerary_entries", "travel_documents", "documents", "conflicts", "transportation_legs", "travel_readiness" })
            Assert.AreEqual(0, await host.Count(table), table);
        Assert.AreEqual(2, await host.Count("trip_members"));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}", editor)).StatusCode);
        var retry = await Body(await host.Send("POST", path + "/" + id + "/rollback", owner, new { revision = 3 }));
        Assert.AreEqual("rolled_back", retry.Get("state"));
        var legacy = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" });
        Assert.AreEqual(HttpStatusCode.Created, legacy.StatusCode);
        var second = await Body(await host.Send("POST", path + "/preview", owner, new { fixture = "SG-TEST" }));
        var secondId = second.Get("draftId");
        Assert.AreEqual(1, second.GetProperty("duplicates").GetInt32());
        await host.Send("POST", path + "/" + secondId + "/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = conflict, choice = "keep-existing" } } });
        var duplicate = await Body(await host.Send("POST", path + "/" + secondId + "/commit", owner, new { revision = 2 }));
        Assert.IsFalse(duplicate.GetProperty("imported").GetBoolean());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", path + "/" + secondId + "/rollback", owner, new { revision = 3 })).StatusCode);
        Assert.AreEqual(1, await host.Count("trip_imports"));
    }

    [TestMethod]
    public async Task Calendar_preview_is_bounded_redacted_and_replayed_without_duplicate_records()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/imports";
        var bad = await host.Send("POST", path + "/preview", owner, new { source = "icalendar", content = "private-data-sentinel" });
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.IsFalse((await bad.Content.ReadAsStringAsync()).Contains("private-data-sentinel", StringComparison.Ordinal));
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, (await host.Send("POST", path + "/preview", owner, new { source = "icalendar", content = new string('x', 262_145) })).StatusCode);
        var preview = await host.Send("POST", path + "/preview", owner, new { source = "icalendar", content = Calendar });
        Assert.AreEqual(HttpStatusCode.Created, preview.StatusCode, await preview.Content.ReadAsStringAsync());
        var draft = await Body(preview);
        var id = draft.Get("draftId");
        Assert.AreEqual("TripItCalendar", draft.GetProperty("source").Get("type"));
        Assert.AreEqual("tripit-calendar", draft.GetProperty("source").Get("reference"));
        Assert.AreEqual(1, draft.GetProperty("changes").GetArrayLength());
        Assert.AreEqual(0, await host.Count("itinerary_entries"));
        await host.Send("POST", path + "/" + id + "/confirm", owner, new { revision = 1 });
        var commit = await host.Send("POST", path + "/" + id + "/commit", owner, new { revision = 2 });
        Assert.AreEqual(HttpStatusCode.OK, commit.StatusCode, await commit.Content.ReadAsStringAsync());
        Assert.IsTrue((await Body(commit)).GetProperty("imported").GetBoolean());
        Assert.AreEqual(1, await host.Count("itinerary_entries"));
        var second = await Body(await host.Send("POST", path + "/preview", owner, new { source = "icalendar", content = Calendar }));
        Assert.AreEqual(1, second.GetProperty("duplicates").GetInt32());
        var secondId = second.Get("draftId");
        var duplicateConflict = second.GetProperty("conflicts")[0].Get("id");
        Assert.IsTrue(second.GetProperty("conflicts")[0].GetProperty("canKeepExisting").GetBoolean());
        Assert.IsTrue(second.GetProperty("conflicts")[0].GetProperty("canAcceptImport").GetBoolean());
        var confirmDuplicate = await host.Send("POST", path + "/" + secondId + "/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = duplicateConflict, choice = "keep-existing" } } });
        Assert.AreEqual(HttpStatusCode.OK, confirmDuplicate.StatusCode, await confirmDuplicate.Content.ReadAsStringAsync());
        var duplicate = await Body(await host.Send("POST", path + "/" + secondId + "/commit", owner, new { revision = 2 }));
        Assert.IsFalse(duplicate.GetProperty("imported").GetBoolean());
        Assert.AreEqual(1, await host.Count("itinerary_entries"));
        Assert.AreEqual(1, await host.Count("m08_import_records"));
    }

    [TestMethod]
    public async Task Data_failure_after_partial_inserts_rolls_back_the_entire_command()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var id = Guid.NewGuid().ToString();
        var source = Guid.NewGuid().ToString();
        var entry = Guid.NewGuid().ToString();
        var now = "2026-12-21T12:00:00Z";
        var payload = JsonSerializer.Serialize(new
        {
            sources = new[] { new { id = source, key = "icalendar", reference = "tripit-calendar", type = "TripItCalendar", status = "unverified" } },
            itinerary = new[] { new { id = entry, key = "invalid-reference", title = "Synthetic entry", kind = "activity", status = "unverified",
                sourceId = Guid.NewGuid().ToString(), sourceReference = "tripit-calendar", localDate = "2027-04-02", dateOnly = true, position = 1 } }
        });
        await host.Query("INSERT INTO m08_import_drafts(id,trip_id,actor_id,source,created_at,updated_at,revision,state,payload) VALUES(?,?,?,'icalendar',?,?,2,'confirmed',?)",
            [id, owner.Trip, owner.UserId, now, now, payload]);
        var command = (string)typeof(TripImport).Assembly.GetType("Travel.Api.Data.ImportSql")!.GetField("Command",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;
        await Assert.ThrowsExactlyAsync<SqliteException>(() => host.Query(command, [Guid.NewGuid().ToString(), owner.Trip, id, owner.UserId, 2, "commit",
            now, id, owner.Trip, 2, "confirmed", owner.Trip, owner.UserId, id, owner.Trip, id, owner.Trip, owner.Trip, id, owner.Trip, id]));
        Assert.AreEqual(0, await host.Count("m08_import_commands"));
        Assert.AreEqual(0, await host.Count("m08_import_records"));
        Assert.AreEqual(0, await host.Count("sources"));
        Assert.AreEqual(0, await host.Count("itinerary_entries"));
        Assert.AreEqual("confirmed", (await host.Query("SELECT state FROM m08_import_drafts WHERE id=?", [id])).First!.Value.Text("state"));
        Assert.AreEqual(1, await host.Count("trip_members"));
    }

    [TestMethod]
    public async Task In_file_duplicates_require_selection_and_accept_import_uses_the_selected_candidate()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/imports";
        var first = "BEGIN:VEVENT\r\nUID:synthetic-duplicate\r\nDTSTAMP:20261221T120000Z\r\nDTSTART:20270402T093000Z\r\nSUMMARY:First candidate\r\nX-TRIPIT-TYPE:activity\r\nEND:VEVENT\r\n";
        var second = "BEGIN:VEVENT\r\nUID:synthetic-duplicate\r\nDTSTAMP:20261221T120000Z\r\nDTSTART:20270402T093000Z\r\nSUMMARY:Selected candidate\r\nX-TRIPIT-TYPE:activity\r\nEND:VEVENT\r\n";
        var calendar = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + first + second + "END:VCALENDAR\r\n";
        var draft = await Body(await host.Send("POST", path + "/preview", owner, new { source = "icalendar", content = calendar }));
        var id = draft.Get("draftId");
        var conflict = draft.GetProperty("conflicts")[0].Get("id");
        Assert.IsFalse(draft.GetProperty("conflicts")[0].GetProperty("canKeepExisting").GetBoolean());
        Assert.IsTrue(draft.GetProperty("conflicts")[0].GetProperty("canAcceptImport").GetBoolean());
        Assert.AreEqual("First candidate", draft.GetProperty("changes")[0].Get("title"));
        var candidateId = draft.GetProperty("candidates")[1].Get("candidateId");
        var keep = await host.Send("POST", path + "/" + id + "/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = conflict, choice = "keep-existing" } } });
        Assert.AreEqual(HttpStatusCode.BadRequest, keep.StatusCode, await keep.Content.ReadAsStringAsync());
        var confirm = await host.Send("POST", path + "/" + id + "/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = conflict, choice = "accept-import", candidateId } } });
        Assert.AreEqual(HttpStatusCode.OK, confirm.StatusCode, await confirm.Content.ReadAsStringAsync());
        Assert.AreEqual("Selected candidate", (await Body(confirm)).GetProperty("changes")[0].Get("title"));
        var commit = await host.Send("POST", path + "/" + id + "/commit", owner, new { revision = 2 });
        Assert.AreEqual(HttpStatusCode.OK, commit.StatusCode, await commit.Content.ReadAsStringAsync());
        var itinerary = await Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/itinerary", owner));
        Assert.AreEqual("Selected candidate", itinerary.GetProperty("itinerary")[0].Get("title"));
        Assert.AreEqual(1, await host.Count("itinerary_entries"));
    }

    [TestMethod]
    public async Task Import_review_telemetry_records_only_sanitized_outcomes()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/imports";
        var measurements = new List<(string Name, long Value, string[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == Observability.Source && instrument.Name.StartsWith("travel.import.review.", StringComparison.Ordinal))
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            measurements.Add((instrument.Name, value, tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}").ToArray())));
        listener.Start();
        var preview = await Body(await host.Send("POST", path + "/preview", owner, new { fixture = "SG-TEST" }));
        var id = preview.Get("draftId");
        var conflict = preview.GetProperty("conflicts")[0].Get("id");
        await host.Send("GET", path + "/" + id, owner);
        await host.Send("GET", path + "/" + id, owner);
        await host.Send("POST", path + "/" + id + "/confirm", owner, new { revision = 1, selections = new[] { new { conflictId = conflict, choice = "keep-existing" } } });
        await host.Send("POST", path + "/" + id + "/commit", owner, new { revision = 2 });
        await host.Send("POST", path + "/" + id + "/commit", owner, new { revision = 2 });
        await host.Send("GET", path + "/" + id, owner);
        var duplicate = await Body(await host.Send("POST", path + "/preview", owner, new { fixture = "SG-TEST" }));
        await host.Send("GET", path + "/" + duplicate.Get("draftId"), owner);
        await host.Send("GET", path + "/" + duplicate.Get("draftId"), owner);
        Assert.IsTrue(measurements.Any(item => item.Name == "travel.import.review.count" && item.Tags.Contains("outcome=confirmed")));
        Assert.IsTrue(measurements.Any(item => item.Name == "travel.import.review.count" && item.Tags.Contains("outcome=committed")));
        Assert.AreEqual(1L, measurements.Where(item => item.Name == "travel.import.review.duplicates" && item.Tags.Contains("outcome=duplicate")).Sum(item => item.Value));
        Assert.AreEqual(1L, measurements.Where(item => item.Name == "travel.import.review.duplicates" && item.Tags.Contains("outcome=visible")).Sum(item => item.Value));
        Assert.AreEqual(2L, measurements.Where(item => item.Name == "travel.import.review.conflicts" && item.Tags.Contains("outcome=visible")).Sum(item => item.Value));
        Assert.IsTrue(measurements.All(item => item.Tags.All(tag => tag.StartsWith("outcome=", StringComparison.Ordinal))));
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
    private sealed record Session(string Trip, string UserId, string Token, string Csrf);

    private sealed class Host(WebApplication app, TestGateway gateway, HttpClient client) : IAsyncDisposable
    {
        public static async Task<Host> Start()
        {
            var gateway = new TestGateway();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = "synthetic-m08-bootstrap-test-only", ["Travel:AllowedOrigins:0"] = Origin });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(new TestClock());
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new(app, gateway, app.GetTestClient());
        }
        public async Task<int> Count(string table) => (int)(await gateway.Query($"SELECT COUNT(*) AS count FROM {table}", [], default)).First!.Value.Number("count");
        public Task<QueryResult> Query(string sql, object?[] parameters) => gateway.Query(sql, parameters, default);
        public async Task<Session> Bootstrap() => await Auth(await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic owner", tripTitle = "Synthetic trip" }, secret: "synthetic-m08-bootstrap-test-only"));
        public async Task<Session> Member(Session owner, string role)
        {
            var invite = await Body(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role }));
            return await Auth(await Send("POST", "/api/v1/auth/accept-invite", body: new { token = invite.Get("token"), displayName = "Synthetic " + role }));
        }
        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, string? secret = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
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
            Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var value = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(item => item.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(value.Get("tripId"), value.Get("userId"), cookie.Split(';')[0].Split('=', 2)[1], value.Get("csrfToken"));
        }
        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); gateway.Dispose(); }
    }
}
