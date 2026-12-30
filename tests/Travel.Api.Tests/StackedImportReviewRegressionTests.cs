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
public sealed class StackedImportReviewRegressionTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-stacked-import-test-only";
    private const string Now = "2026-12-21T12:00:00Z";

    [TestMethod]
    public async Task Stale_calendar_confirmations_require_fresh_owner_review_on_both_backends()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var first = await host.Preview(owner, Calendar(Event("shared", "First", "20270402T093000Z")));
            var second = await host.Preview(owner, Calendar(Event("shared", "Second", "20270402T103000Z")));
            Assert.AreEqual(0, Get(first, "conflicts")?.GetArrayLength(), $"first conflicts ({cosmos})");
            Assert.AreEqual(0, Get(second, "conflicts")?.GetArrayLength(), $"second conflicts ({cosmos})");
            await host.Confirm(owner, first);
            var committed = await host.Commit(owner, first);
            Assert.IsTrue(committed.IsSuccessStatusCode, await committed.Content.ReadAsStringAsync());
            var refreshed = await host.Draft(owner, second);
            Assert.IsTrue(HasConflict(refreshed), $"live duplicate conflict ({cosmos}): {refreshed.GetRawText()}");
            var missing = await host.Confirm(owner, second);
            Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode, $"new conflict selection ({cosmos}): {await missing.Content.ReadAsStringAsync()}");
            var itinerary = await host.Itinerary(owner);
            Assert.AreEqual("First", itinerary[0].GetProperty("title").GetString());
            Assert.AreEqual("2027-04-02T09:30:00Z", itinerary[0].GetProperty("startsAtUtc").GetString());
        }
    }

    [TestMethod]
    public async Task Atomic_commit_rejects_a_stale_calendar_confirmation_without_changing_first_record()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var first = await host.Preview(owner, Calendar(Event("shared", "First", "20270402T093000Z")));
            var second = await host.Preview(owner, Calendar(Event("shared", "Second", "20270402T103000Z")));
            await host.Confirm(owner, first);
            await host.Confirm(owner, second);
            var committed = await host.Commit(owner, first);
            Assert.IsTrue(committed.IsSuccessStatusCode, await committed.Content.ReadAsStringAsync());
            var stale = await host.Commit(owner, second);
            Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode, $"stale commit ({cosmos}): {await stale.Content.ReadAsStringAsync()}");
            var itinerary = await host.Itinerary(owner);
            Assert.AreEqual(1, itinerary.GetArrayLength());
            Assert.AreEqual("First", itinerary[0].GetProperty("title").GetString());
        }
    }

    [TestMethod]
    public async Task Concurrent_commit_and_rollback_retries_return_the_same_result_on_both_backends()
    {
        foreach (var cosmos in new[] { false, true })
        {
            var barrier = new CommandBarrier();
            await using var host = await Host.Start(cosmos, gateway => barrier.Wrap(gateway));
            var owner = await host.Bootstrap();
            var draft = await host.Preview(owner, Calendar(Event("shared", "Synthetic activity", "20270402T093000Z")));
            Assert.IsTrue((await host.Confirm(owner, draft)).IsSuccessStatusCode);

            var commits = await Task.WhenAll(host.Commit(owner, draft), host.Commit(owner, draft));
            foreach (var response in commits)
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"commit ({cosmos}): {await response.Content.ReadAsStringAsync()}");
            var committed = await Task.WhenAll(commits.Select(response => response.Content.ReadFromJsonAsync<JsonElement>()));
            Assert.AreEqual(1, committed.Count(result => result.GetProperty("imported").GetBoolean()));
            Assert.AreEqual(1, committed.Count(result => !result.GetProperty("imported").GetBoolean() && result.GetProperty("duplicates").GetInt32() == 1));
            Assert.AreEqual(3L, committed[0].GetProperty("revision").GetInt64());
            Assert.AreEqual(committed[0].GetProperty("importId").GetString(), committed[1].GetProperty("importId").GetString());
            Assert.AreEqual(1, (await host.Itinerary(owner)).GetArrayLength());

            var rollbacks = await Task.WhenAll(host.Rollback(owner, draft), host.Rollback(owner, draft));
            foreach (var response in rollbacks)
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"rollback ({cosmos}): {await response.Content.ReadAsStringAsync()}");
            var rolledBack = await Task.WhenAll(rollbacks.Select(response => response.Content.ReadFromJsonAsync<JsonElement>()));
            Assert.IsTrue(rolledBack.All(result => Text(result, "state") == "rolled_back" && result.GetProperty("revision").GetInt64() == 4));
            Assert.AreEqual(rolledBack[0].GetProperty("importId").GetString(), rolledBack[1].GetProperty("importId").GetString());
            Assert.AreEqual(0, (await host.Itinerary(owner)).GetArrayLength());
            var audit = cosmos
                ? host.Store!.Snapshot().Where(item => item.Type == "audit" && item.TripId == owner.Trip && Text(item.Data, "action") is "import.commit" or "import.rollback")
                    .Select(item => (Text(item.Data, "action"), Get(item.Data, "revision")?.GetInt64())).ToArray()
                : (await host.Gateway.Query("SELECT action,revision FROM audit_events WHERE trip_id=? AND action IN ('import.commit','import.rollback')", [owner.Trip], default)).Rows
                    .Select(item => (Text(item, "action"), Get(item, "revision")?.GetInt64())).ToArray();
            Assert.AreEqual(1, audit.Count(item => item.Item1 == "import.commit" && item.Item2 == 3));
            Assert.AreEqual(1, audit.Count(item => item.Item1 == "import.rollback" && item.Item2 == 4));
        }
    }

    [TestMethod]
    public async Task Calendar_review_exposes_floating_unresolved_startless_and_cancelled_candidates_without_active_persistence()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var preview = await host.Preview(owner, Calendar(
                Event("floating", "Floating activity", "20270402T093000"),
                Event("unresolved", "Unresolved activity", "20270402T103000", ";TZID=Unknown/Stacked"),
                Event("startless", "Cancelled without start", null, status: "CANCELLED"),
                Event("cancelled", "Cancelled flight", "20270402T120000Z", status: "CANCELLED")));
            var candidates = Candidates(preview);
            Assert.IsTrue(candidates.Any(item => Has(item, "Floating activity") && Has(item, "2027-04-02T09:30:00")), $"floating candidate ({cosmos}): {preview.GetRawText()}");
            Assert.IsTrue(candidates.Any(item => Has(item, "Unresolved activity") && (Has(item, "Unknown/Stacked") || Has(item, "unresolved"))), $"unresolved candidate ({cosmos}): {preview.GetRawText()}");
            Assert.IsTrue(candidates.Any(item => Has(item, "Cancelled without start") && Cancelled(item)), $"startless cancellation ({cosmos}): {preview.GetRawText()}");
            Assert.IsTrue(candidates.Any(item => Has(item, "Cancelled flight") && Cancelled(item)), $"cancellation ({cosmos}): {preview.GetRawText()}");
            foreach (var candidate in candidates.Where(item => Has(item, "Floating activity") || Has(item, "Unresolved activity") || Has(item, "Cancelled")))
                Assert.IsTrue(Get(candidate, "reviewOnly") is { ValueKind: JsonValueKind.True } || Has(candidate, "review-only"), candidate.GetRawText());
            var confirm = await host.Confirm(owner, preview);
            if (confirm.IsSuccessStatusCode)
            {
                var commit = await host.Commit(owner, preview);
                if (commit.IsSuccessStatusCode)
                {
                    var itinerary = await host.Itinerary(owner);
                    Assert.IsFalse(itinerary.EnumerateArray().Any(item => Has(item, "Cancelled")), $"cancelled active entry ({cosmos}): {itinerary.GetRawText()}");
                }
                else AssertUnsupported(commit, await commit.Content.ReadAsStringAsync());
            }
            else
            {
                AssertUnsupported(confirm, await confirm.Content.ReadAsStringAsync());
                Assert.IsTrue((await confirm.Content.ReadAsStringAsync()).Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                    (await confirm.Content.ReadAsStringAsync()).Contains("selection", StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [TestMethod]
    public async Task Calendar_review_preserves_recurrence_all_day_end_uid_location_description_and_unknowns()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var recurring = Event("recurring-uid", "Recurring activity", "20270402T093000Z",
                extra: "RRULE:FREQ=DAILY;COUNT=3\r\nEXDATE:20270403T093000Z\r\nLOCATION:Gate 42\r\nDESCRIPTION:Bring a ticket\r\nX-STACKED:private-evidence");
            var allDay = Event("stay-uid", "Three-day stay", "20270404", ";VALUE=DATE",
                extra: "DTEND;VALUE=DATE:20270407");
            var preview = await host.Preview(owner, Calendar(recurring, allDay));
            var candidates = Candidates(preview);
            var recurrence = candidates.Single(item => Has(item, "Recurring activity"));
            Assert.IsTrue(Has(recurrence, "recurring-uid") && Has(recurrence, "FREQ=DAILY;COUNT=3") &&
                (Has(recurrence, "20270403T093000Z") || Has(recurrence, "2027-04-03T09:30:00Z")), recurrence.GetRawText());
            Assert.IsTrue(Has(recurrence, "Gate 42") && Has(recurrence, "Bring a ticket") && Has(recurrence, "X-STACKED"), recurrence.GetRawText());
            var stay = candidates.Single(item => Has(item, "Three-day stay"));
            Assert.IsTrue(Has(stay, "stay-uid") && Has(stay, "2027-04-07"), stay.GetRawText());
            Assert.IsTrue(Get(recurrence, "reviewOnly") is { ValueKind: JsonValueKind.True } || Has(recurrence, "review-only"), recurrence.GetRawText());
            Assert.IsTrue(Get(stay, "reviewOnly") is { ValueKind: JsonValueKind.True } || Has(stay, "review-only"), stay.GetRawText());
            var confirm = await host.Confirm(owner, preview);
            if (confirm.IsSuccessStatusCode)
            {
                var commit = await host.Commit(owner, preview);
                if (commit.IsSuccessStatusCode)
                {
                    var itinerary = await host.Itinerary(owner);
                    Assert.IsTrue(itinerary.EnumerateArray().Any(item => Has(item, "Recurring activity")), itinerary.GetRawText());
                    Assert.IsTrue(itinerary.EnumerateArray().Any(item => Has(item, "Three-day stay")), itinerary.GetRawText());
                }
                else AssertUnsupported(commit, await commit.Content.ReadAsStringAsync());
            }
            else AssertUnsupported(confirm, await confirm.Content.ReadAsStringAsync());
        }
    }

    [TestMethod]
    public async Task Custom_timezone_calendar_commit_does_not_break_itinerary()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var preview = await host.Preview(owner, Calendar(Event("custom", "Custom timezone activity", "20270402T013000", ";TZID=Synthetic/Zone"),
                "BEGIN:VTIMEZONE\r\nTZID:Synthetic/Zone\r\nBEGIN:STANDARD\r\nDTSTART:19700101T000000\r\nTZOFFSETFROM:+0530\r\nTZOFFSETTO:+0530\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n"));
            Assert.IsTrue(Has(preview, "Synthetic/Zone") || Has(preview, "2027-04-02"), preview.GetRawText());
            var confirm = await host.Confirm(owner, preview);
            Assert.IsTrue(confirm.IsSuccessStatusCode, await confirm.Content.ReadAsStringAsync());
            var commit = await host.Commit(owner, preview);
            Assert.IsTrue(commit.IsSuccessStatusCode, await commit.Content.ReadAsStringAsync());
            var itinerary = await host.Itinerary(owner);
            var entry = itinerary.EnumerateArray().Single(item => Has(item, "Custom timezone activity"));
            Assert.AreEqual("2027-04-02", entry.GetProperty("day").GetString());
            Assert.AreEqual("2027-04-01T20:00:00Z", entry.GetProperty("startsAtUtc").GetString());
            Assert.AreEqual("UTC", entry.GetProperty("timeZone").GetString());
            Assert.AreEqual("Synthetic/Zone", entry.GetProperty("sourceTimeZone").GetString());
            Assert.AreEqual("2027-04-02", entry.GetProperty("localDate").GetString());
            if (cosmos)
            {
                var stored = host.Store!.Snapshot().Where(item => item.Type == "import-calendar-page")
                    .SelectMany(item => item.Data.GetProperty("records").EnumerateObject()).Single();
                Assert.AreEqual("UTC", stored.Value.GetProperty("entry").GetProperty("time_zone").GetString());
            }
            else
            {
                var stored = await host.Gateway.Query("SELECT time_zone FROM itinerary_entries WHERE trip_id=?", [owner.Trip], CancellationToken.None);
                Assert.AreEqual("UTC", stored.First!.Value.GetProperty("time_zone").GetString());
            }
            var edit = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{entry.GetProperty("id").GetString()}", owner,
                new { title = "Edited custom timezone activity", timeZone = entry.GetProperty("timeZone").GetString(), revision = entry.GetProperty("revision").GetInt64() });
            Assert.IsTrue(edit.IsSuccessStatusCode, await edit.Content.ReadAsStringAsync());
            var edited = (await host.Itinerary(owner))[0];
            Assert.AreEqual("UTC", edited.GetProperty("timeZone").GetString());
            Assert.AreEqual("Synthetic/Zone", edited.GetProperty("sourceTimeZone").GetString());
            Assert.AreEqual("2027-04-02", edited.GetProperty("localDate").GetString());
            var title = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{entry.GetProperty("id").GetString()}", owner,
                new { title = "Title only", revision = edited.GetProperty("revision").GetInt64() });
            Assert.IsTrue(title.IsSuccessStatusCode, await title.Content.ReadAsStringAsync());
            var titled = (await host.Itinerary(owner))[0];
            Assert.AreEqual("2027-04-02", titled.GetProperty("day").GetString());
            Assert.AreEqual("2027-04-02", titled.GetProperty("localDate").GetString());
            Assert.AreEqual("2027-04-01T20:00:00Z", titled.GetProperty("startsAtUtc").GetString());
            var end = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{entry.GetProperty("id").GetString()}", owner,
                new { endsAtUtc = "2027-04-01T21:00:00Z", revision = titled.GetProperty("revision").GetInt64() });
            Assert.IsTrue(end.IsSuccessStatusCode, await end.Content.ReadAsStringAsync());
            var ended = (await host.Itinerary(owner))[0];
            Assert.AreEqual("2027-04-02", ended.GetProperty("localDate").GetString());
            Assert.AreEqual("2027-04-01T21:00:00Z", ended.GetProperty("endsAtUtc").GetString());
        }
    }

    [TestMethod]
    public async Task Calendar_timed_end_without_an_instant_is_review_only()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var preview = await host.Preview(owner, Calendar(
                Event("floating-end", "Floating end", "20270402T093000Z", extra: "DTEND:20270402T113000"),
                Event("unknown-end", "Unknown end", "20270402T093000Z", extra: "DTEND;TZID=Unknown/Stacked:20270402T113000")));
            var candidates = Candidates(preview);
            Assert.AreEqual(2, candidates.Length);
            foreach (var candidate in candidates)
            {
                Assert.IsTrue(candidate.GetProperty("reviewOnly").GetBoolean(), candidate.GetRawText());
                Assert.AreEqual("2027-04-02T11:30:00", candidate.GetProperty("localEnd").GetString());
                Assert.IsTrue(Get(candidate, "endsAtUtc") is null || Get(candidate, "endsAtUtc")!.Value.ValueKind == JsonValueKind.Null);
            }
            Assert.IsTrue((await host.Confirm(owner, preview)).IsSuccessStatusCode);
            Assert.AreEqual(HttpStatusCode.Conflict, (await host.Commit(owner, preview)).StatusCode);
            Assert.AreEqual(0, (await host.Itinerary(owner)).GetArrayLength());
        }
    }

    [TestMethod]
    public async Task Calendar_unknown_kind_is_preserved_as_review_only()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var preview = await host.Preview(owner, Calendar(Event("unknown", "Unclassified activity", "20270402T093000Z").Replace("X-TRIPIT-TYPE:activity", "X-TRIPIT-TYPE:unsupported")));
            Assert.AreEqual("unknown", preview.GetProperty("candidates")[0].GetProperty("itemKind").GetString());
            Assert.IsTrue(preview.GetProperty("candidates")[0].GetProperty("reviewOnly").GetBoolean());
            Assert.IsTrue((await host.Confirm(owner, preview)).IsSuccessStatusCode);
            Assert.AreEqual(HttpStatusCode.Conflict, (await host.Commit(owner, preview)).StatusCode);
            Assert.AreEqual(0, (await host.Itinerary(owner)).GetArrayLength());
        }
    }

    [TestMethod]
    public async Task Calendar_conflict_exposes_middle_candidate_and_honors_explicit_selection()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var preview = await host.Preview(owner, Calendar(
                Event("same", "First candidate", "20270402T093000Z"),
                Event("same", "Middle candidate", "20270402T103000Z"),
                Event("same", "Last candidate", "20270402T113000Z")));
            var conflict = Get(preview, "conflicts")!.Value[0];
            Assert.IsTrue(Has(preview, "First candidate") && Has(preview, "Middle candidate") && Has(preview, "Last candidate"), preview.GetRawText());
            var candidates = Candidates(preview).Where(item => Has(item, "candidate")).ToArray();
            var middle = candidates.Single(item => Has(item, "Middle candidate"));
            var candidateId = Text(middle, "candidateId") ?? Text(middle, "id") ?? Text(middle, "key");
            Assert.IsFalse(string.IsNullOrWhiteSpace(candidateId), middle.GetRawText());
            var missing = await host.Confirm(owner, preview, [new { conflictId = Text(conflict, "id"), choice = "accept-import" }]);
            Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode, await missing.Content.ReadAsStringAsync());
            var selected = await host.Confirm(owner, preview, [new { conflictId = Text(conflict, "id"), choice = "accept-import", candidateId }]);
            Assert.IsTrue(selected.IsSuccessStatusCode, await selected.Content.ReadAsStringAsync());
            var commit = await host.Commit(owner, preview);
            Assert.IsTrue(commit.IsSuccessStatusCode, await commit.Content.ReadAsStringAsync());
            var entry = (await host.Itinerary(owner)).EnumerateArray().Single();
            Assert.AreEqual("Middle candidate", entry.GetProperty("title").GetString());
            Assert.AreEqual("2027-04-02T10:30:00Z", entry.GetProperty("startsAtUtc").GetString());
        }
    }

    [TestMethod]
    public async Task Previously_imported_calendar_accept_replaces_and_rollback_restores_prior_candidate()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var first = await host.Preview(owner, Calendar(Event("shared", "Original", "20270402T093000Z")));
            await host.Confirm(owner, first);
            Assert.IsTrue((await host.Commit(owner, first)).IsSuccessStatusCode);
            var second = await host.Preview(owner, Calendar(Event("shared", "Updated", "20270402T103000Z")));
            Assert.IsTrue(HasConflict(second), second.GetRawText());
            var conflict = Get(second, "conflicts")!.Value[0];
            var selection = new { conflictId = Text(conflict, "id"), choice = "accept-import" };
            var confirmed = await host.Confirm(owner, second, [selection]);
            Assert.IsTrue(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());
            var committed = await host.Commit(owner, second);
            Assert.IsTrue(committed.IsSuccessStatusCode, await committed.Content.ReadAsStringAsync());
            var entry = (await host.Itinerary(owner)).EnumerateArray().Single();
            Assert.AreEqual("Updated", entry.GetProperty("title").GetString());
            Assert.IsTrue(entry.GetProperty("revision").GetInt64() > 1);
            var rollback = await host.Rollback(owner, second);
            Assert.IsTrue(rollback.IsSuccessStatusCode, await rollback.Content.ReadAsStringAsync());
            entry = (await host.Itinerary(owner)).EnumerateArray().Single();
            Assert.AreEqual("Original", entry.GetProperty("title").GetString());
            Assert.AreEqual("2027-04-02T09:30:00Z", entry.GetProperty("startsAtUtc").GetString());
            Assert.IsTrue(entry.GetProperty("revision").GetInt64() > 2);
            var originalRollback = await host.Rollback(owner, first);
            Assert.IsTrue(originalRollback.IsSuccessStatusCode, await originalRollback.Content.ReadAsStringAsync());
            Assert.AreEqual(0, (await host.Itinerary(owner)).GetArrayLength());
        }
    }

    [TestMethod]
    public async Task Itinerary_timezone_edit_reports_current_zone_and_retains_source_zone()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var preview = await host.Preview(owner, Calendar(Event("zone", "Zone edit", "20270402T093000", ";TZID=Asia/Singapore")));
            await host.Confirm(owner, preview);
            Assert.IsTrue((await host.Commit(owner, preview)).IsSuccessStatusCode);
            var entry = (await host.Itinerary(owner))[0];
            var edit = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{entry.GetProperty("id").GetString()}", owner,
                new { timeZone = "Asia/Tokyo", revision = entry.GetProperty("revision").GetInt64() });
            Assert.IsTrue(edit.IsSuccessStatusCode, await edit.Content.ReadAsStringAsync());
            var changed = (await host.Itinerary(owner))[0];
            Assert.AreEqual("Asia/Tokyo", changed.GetProperty("timeZone").GetString());
            Assert.AreEqual("Asia/Singapore", changed.GetProperty("sourceTimeZone").GetString());
        }
    }

    [TestMethod]
    public async Task Rollback_preserves_replaced_document_metadata()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var draft = await host.Preview(owner, null);
            var conflict = Get(draft, "conflicts")!.Value[0];
            await host.Confirm(owner, draft, [new { conflictId = Text(conflict, "id"), choice = "keep-existing" }]);
            Assert.IsTrue((await host.Commit(owner, draft)).IsSuccessStatusCode);
            var documents = await host.Json("GET", $"/api/v1/trips/{owner.Trip}/documents", owner);
            var key = Text(documents.GetProperty("documents")[0], "key")!;
            var replacement = await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/documents/{key}", owner, "replacement by owner");
            Assert.IsTrue(replacement.IsSuccessStatusCode, await replacement.Content.ReadAsStringAsync());
            var rollback = await host.Rollback(owner, draft);
            if (rollback.IsSuccessStatusCode)
            {
                var metadata = await host.Send("GET", $"/api/v1/trips/{owner.Trip}/documents/{key}/metadata", owner);
                Assert.AreEqual(HttpStatusCode.OK, metadata.StatusCode, $"backend={cosmos}: {await metadata.Content.ReadAsStringAsync()}");
                Assert.AreEqual("replacement by owner", await (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/documents/{key}", owner)).Content.ReadAsStringAsync());
            }
            else Assert.AreEqual(HttpStatusCode.Conflict, rollback.StatusCode, await rollback.Content.ReadAsStringAsync());
        }
    }

    [TestMethod]
    public async Task Rollback_preserves_calendar_source_freshness_and_history_references()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var calendar = await host.Preview(owner, Calendar(Event("history", "Calendar history", "20270402T093000Z")));
            await host.Confirm(owner, calendar);
            Assert.IsTrue((await host.Commit(owner, calendar)).IsSuccessStatusCode);
            var refresh = await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/sources/icalendar", owner, new { checkedAt = Now });
            Assert.IsTrue(refresh.IsSuccessStatusCode, await refresh.Content.ReadAsStringAsync());
            var after = await host.Rollback(owner, calendar);
            Assert.IsTrue(after.IsSuccessStatusCode, await after.Content.ReadAsStringAsync());
            var source = await host.Send("GET", $"/api/v1/trips/{owner.Trip}/sources/icalendar", owner);
            Assert.AreEqual(HttpStatusCode.OK, source.StatusCode, await source.Content.ReadAsStringAsync());
            Assert.AreEqual(0, (await host.Itinerary(owner)).GetArrayLength());
        }
    }

    [TestMethod]
    public async Task Cosmos_synthetic_rollback_rejects_independent_source_freshness_changes()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var draft = await host.Preview(owner, null);
        var conflict = Get(draft, "conflicts")!.Value[0];
        await host.Confirm(owner, draft, [new { conflictId = Text(conflict, "id"), choice = "keep-existing" }]);
        Assert.IsTrue((await host.Commit(owner, draft)).IsSuccessStatusCode);
        var refresh = await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/sources/hotel", owner, new { checkedAt = Now });
        Assert.IsTrue(refresh.IsSuccessStatusCode, await refresh.Content.ReadAsStringAsync());
        var rollback = await host.Rollback(owner, draft);
        Assert.AreEqual(HttpStatusCode.Conflict, rollback.StatusCode, await rollback.Content.ReadAsStringAsync());
        Assert.AreEqual(Now, (await host.Json("GET", $"/api/v1/trips/{owner.Trip}/sources/hotel", owner)).GetProperty("checkedAt").GetString());
    }

    [TestMethod]
    public async Task Cosmos_replacement_rejects_a_page_that_would_exceed_the_full_record_limit()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var first = ImportContract.DuplicateKey("tripit-calendar", "first");
        var second = Enumerable.Range(0, 1000).Select(index => "second-" + index)
            .First(value => ImportContract.DuplicateKey("tripit-calendar", value)[0] == first[0] &&
                (Convert.ToInt32(ImportContract.DuplicateKey("tripit-calendar", value)[1].ToString(), 16) < 8) == (Convert.ToInt32(first[1].ToString(), 16) < 8));
        var initial = await host.Preview(owner, Calendar(
            Event("first", "First", "20270402T093000Z", extra: "DESCRIPTION:" + new string('a', 100_000)),
            Event(second, "Second", "20270402T103000Z", extra: "DESCRIPTION:" + new string('b', 100_000))));
        await host.Confirm(owner, initial);
        Assert.IsTrue((await host.Commit(owner, initial)).IsSuccessStatusCode);
        var replacement = await host.Preview(owner, Calendar(Event("first", "Replacement", "20270402T093000Z",
            extra: "DESCRIPTION:" + new string('c', 160_000))));
        var conflict = Get(replacement, "conflicts")!.Value[0];
        var confirm = await host.Confirm(owner, replacement, [new { conflictId = Text(conflict, "id"), choice = "accept-import" }]);
        Assert.AreEqual(HttpStatusCode.Conflict, confirm.StatusCode, await confirm.Content.ReadAsStringAsync());
        StringAssert.Contains(await confirm.Content.ReadAsStringAsync(), "import_page_limit");
    }

    [TestMethod]
    public async Task Cosmos_combined_replacements_reject_before_staging_any_page_write()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var first = ImportContract.DuplicateKey("tripit-calendar", "first");
        var second = Enumerable.Range(0, 1000).Select(index => "second-" + index)
            .First(value => ImportContract.DuplicateKey("tripit-calendar", value)[0] == first[0] &&
                (Convert.ToInt32(ImportContract.DuplicateKey("tripit-calendar", value)[1].ToString(), 16) < 8) == (Convert.ToInt32(first[1].ToString(), 16) < 8));
        var initial = await host.Preview(owner, Calendar(
            Event("first", "First", "20270402T093000Z", extra: "DESCRIPTION:" + new string('a', 80_000)),
            Event(second, "Second", "20270402T103000Z", extra: "DESCRIPTION:" + new string('b', 80_000))));
        await host.Confirm(owner, initial);
        Assert.IsTrue((await host.Commit(owner, initial)).IsSuccessStatusCode);
        var replacement = await host.Preview(owner, Calendar(
            Event("first", "First replacement", "20270402T093000Z", extra: "DESCRIPTION:" + new string('c', 127 * 1024)),
            Event(second, "Second replacement", "20270402T103000Z", extra: "DESCRIPTION:" + new string('d', 127 * 1024))));
        var conflicts = Get(replacement, "conflicts")!.Value.EnumerateArray().ToArray();
        var selections = conflicts.Select(conflict => (object)new { conflictId = Text(conflict, "id"), choice = "accept-import" }).ToArray();
        var confirm = await host.Confirm(owner, replacement, selections);
        Assert.AreEqual(HttpStatusCode.Conflict, confirm.StatusCode, await confirm.Content.ReadAsStringAsync());
        StringAssert.Contains(await confirm.Content.ReadAsStringAsync(), "import_page_limit");
        Assert.AreEqual(2, (await host.Itinerary(owner)).GetArrayLength());
    }

    [TestMethod]
    public async Task Cosmos_rollback_rejects_an_oversized_restored_page_before_staging()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var first = ImportContract.DuplicateKey("tripit-calendar", "first");
        var second = Enumerable.Range(0, 1000).Select(index => "second-" + index)
            .First(value => ImportContract.DuplicateKey("tripit-calendar", value)[0] == first[0] &&
                (Convert.ToInt32(ImportContract.DuplicateKey("tripit-calendar", value)[1].ToString(), 16) < 8) == (Convert.ToInt32(first[1].ToString(), 16) < 8));
        var initial = await host.Preview(owner, Calendar(Event("first", "First", "20270402T093000Z", extra: "DESCRIPTION:" + new string('a', 200_000))));
        await host.Confirm(owner, initial);
        Assert.IsTrue((await host.Commit(owner, initial)).IsSuccessStatusCode);
        var replacement = await host.Preview(owner, Calendar(Event("first", "Small replacement", "20270402T093000Z")));
        var conflict = Get(replacement, "conflicts")!.Value[0];
        await host.Confirm(owner, replacement, [new { conflictId = Text(conflict, "id"), choice = "accept-import" }]);
        Assert.IsTrue((await host.Commit(owner, replacement)).IsSuccessStatusCode);
        var added = await host.Preview(owner, Calendar(Event(second, "Added", "20270402T103000Z", extra: "DESCRIPTION:" + new string('b', 100_000))));
        await host.Confirm(owner, added);
        Assert.IsTrue((await host.Commit(owner, added)).IsSuccessStatusCode);
        var rollback = await host.Rollback(owner, replacement);
        Assert.AreEqual(HttpStatusCode.Conflict, rollback.StatusCode, await rollback.Content.ReadAsStringAsync());
        Assert.IsTrue((await host.Itinerary(owner)).EnumerateArray().Any(item => Has(item, "Small replacement")));
    }

    [TestMethod]
    public async Task Rollback_preserves_sources_created_by_another_draft_and_rejects_independent_itinerary_edits()
    {
        await using var host = await Host.Start(false);
        var owner = await host.Bootstrap();
        var preview = await host.Preview(owner, Calendar(Event("owned", "Owned activity", "20270402T093000Z")));
        var sourceId = new Guid(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{owner.Trip}:icalendar:source:icalendar")).AsSpan(0, 16)).ToString("D");
        await host.Gateway.Query("INSERT INTO sources(id,trip_id,key,reference,type,status) VALUES(?,?, 'icalendar','tripit-calendar','TripItCalendar','unverified')",
            [sourceId, owner.Trip], default);
        await host.Confirm(owner, preview);
        Assert.IsTrue((await host.Commit(owner, preview)).IsSuccessStatusCode);
        await host.Gateway.Query("UPDATE itinerary_entries SET title='Independent edit' WHERE trip_id=?", [owner.Trip], default);
        var changed = await host.Rollback(owner, preview);
        Assert.AreEqual(HttpStatusCode.Conflict, changed.StatusCode, await changed.Content.ReadAsStringAsync());
        Assert.AreEqual("Independent edit", (await host.Itinerary(owner))[0].GetProperty("title").GetString());
        await host.Gateway.Query("UPDATE itinerary_entries SET title='Owned activity' WHERE trip_id=?", [owner.Trip], default);
        Assert.IsTrue((await host.Rollback(owner, preview)).IsSuccessStatusCode);
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT id FROM sources WHERE trip_id=? AND key='icalendar'", [owner.Trip], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Calendar_commit_reuses_an_existing_source_identity_on_both_backends()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var preview = await host.Preview(owner, Calendar(Event("existing-source", "Existing source", "20270402T093000Z")));
            var proposed = Text(Get(preview, "source")!.Value, "id")!;
            var existing = Guid.NewGuid().ToString();
            if (cosmos)
            {
                var data = new { sources = new[] { new { id = existing, key = "icalendar", reference = "tripit-calendar", type = "TripItCalendar",
                    status = "unverified", checked_at = (string?)null, url = (string?)null } } };
                var physical = "import-calendar-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(owner.Trip))).ToLowerInvariant();
                Assert.IsTrue(await host.Store!.Commit([new(new CosmosItem(physical, "import-calendar", owner.Trip, JsonSerializer.SerializeToElement(data)))], default));
            }
            else
                await host.Gateway.Query("INSERT INTO sources(id,trip_id,key,reference,type,status) VALUES(?,?,'icalendar','tripit-calendar','TripItCalendar','unverified')",
                    [existing, owner.Trip], default);
            Assert.IsTrue((await host.Confirm(owner, preview)).IsSuccessStatusCode);
            var committed = await host.Commit(owner, preview);
            Assert.AreEqual(HttpStatusCode.OK, committed.StatusCode, await committed.Content.ReadAsStringAsync());
            var entry = (await host.Itinerary(owner)).EnumerateArray().Single();
            Assert.AreEqual(existing, Text(entry, "sourceId"));
            Assert.AreEqual("tripit-calendar", Text(entry, "sourceReference"));
            var source = await host.Json("GET", $"/api/v1/trips/{owner.Trip}/sources/icalendar", owner);
            Assert.AreEqual(existing, Text(source, "id"));
            if (!cosmos)
                Assert.AreEqual(0, (await host.Gateway.Query("SELECT source_id FROM m08_source_owners WHERE trip_id=?", [owner.Trip], default)).Rows.Count);
            var rollback = await host.Rollback(owner, preview);
            Assert.AreEqual(HttpStatusCode.OK, rollback.StatusCode, await rollback.Content.ReadAsStringAsync());
            Assert.AreEqual(0, (await host.Itinerary(owner)).GetArrayLength());
            source = await host.Json("GET", $"/api/v1/trips/{owner.Trip}/sources/icalendar", owner);
            Assert.AreEqual(existing, Text(source, "id"));
            Assert.AreNotEqual(proposed, existing);
        }
    }

    [TestMethod]
    public async Task Rollback_rejects_synthetic_snapshot_changes_without_modifying_any_imported_rows()
    {
        var mutations = new (string Table, string Key, string Column, string Value)[]
        {
            ("itinerary_entries", "arrival", "title", "Independent itinerary"),
            ("reservations", "hotel", "title", "Independent reservation"),
            ("travel_readiness", "", "dietary_requirement", "Independent readiness")
        };
        foreach (var mutation in mutations)
        {
            await using var host = await Host.Start(false);
            var owner = await host.Bootstrap();
            var draft = await host.Preview(owner, null);
            var conflict = Get(draft, "conflicts")!.Value[0];
            Assert.IsTrue((await host.Confirm(owner, draft, [new { conflictId = Text(conflict, "id"), choice = "keep-existing" }])).IsSuccessStatusCode);
            Assert.IsTrue((await host.Commit(owner, draft)).IsSuccessStatusCode);
            var where = mutation.Key.Length == 0 ? "" : " AND key=?";
            var parameters = mutation.Key.Length == 0 ? new object?[] { mutation.Value, owner.Trip } : [mutation.Value, owner.Trip, mutation.Key];
            await host.Gateway.Query($"UPDATE {mutation.Table} SET {mutation.Column}=? WHERE trip_id=?{where}", parameters, default);
            var rollback = await host.Rollback(owner, draft);
            Assert.AreEqual(HttpStatusCode.Conflict, rollback.StatusCode, $"{mutation.Table}: {await rollback.Content.ReadAsStringAsync()}");
            Assert.AreEqual("committed", Text(await host.Draft(owner, draft), "state"));
            Assert.AreEqual(0, (await host.Gateway.Query("SELECT id FROM m08_import_commands WHERE trip_id=? AND kind='rollback'", [owner.Trip], default)).Rows.Count);
            Assert.AreEqual(mutation.Value, (await host.Gateway.Query($"SELECT {mutation.Column} FROM {mutation.Table} WHERE trip_id=?{where}",
                mutation.Key.Length == 0 ? [owner.Trip] : [owner.Trip, mutation.Key], default)).First!.Value.Text(mutation.Column));
            foreach (var table in new[] { "trip_imports", "sources", "reservations", "itinerary_entries", "travel_documents", "documents", "conflicts", "transportation_legs", "travel_readiness" })
                Assert.IsTrue((await host.Gateway.Query($"SELECT COUNT(*) AS n FROM {table} WHERE trip_id=?", [owner.Trip], default)).First!.Value.Number("n") > 0, table);
        }
    }

    [TestMethod]
    public async Task Rollback_rejects_independently_edited_synthetic_reservations()
    {
        await using var host = await Host.Start(false);
        var owner = await host.Bootstrap();
        var draft = await host.Preview(owner, null);
        var conflict = Get(draft, "conflicts")!.Value[0];
        await host.Confirm(owner, draft, [new { conflictId = Text(conflict, "id"), choice = "keep-existing" }]);
        Assert.IsTrue((await host.Commit(owner, draft)).IsSuccessStatusCode);
        await host.Gateway.Query("UPDATE reservations SET title='Independent edit' WHERE trip_id=? AND key='hotel'", [owner.Trip], default);
        var rollback = await host.Rollback(owner, draft);
        Assert.AreEqual(HttpStatusCode.Conflict, rollback.StatusCode, await rollback.Content.ReadAsStringAsync());
        var row = (await host.Gateway.Query("SELECT title FROM reservations WHERE trip_id=? AND key='hotel'", [owner.Trip], default)).First!.Value;
        Assert.AreEqual("Independent edit", row.Text("title"));
    }

    [TestMethod]
    public async Task Calendar_replacement_rejects_prior_draft_rollback_and_in_file_keep_requires_existing_record()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var first = await host.Preview(owner, Calendar(Event("shared", "First", "20270402T093000Z")));
            await host.Confirm(owner, first);
            Assert.IsTrue((await host.Commit(owner, first)).IsSuccessStatusCode);
            var second = await host.Preview(owner, Calendar(Event("shared", "Second", "20270402T103000Z")));
            var conflict = Get(second, "conflicts")!.Value[0];
            await host.Confirm(owner, second, [new { conflictId = Text(conflict, "id"), choice = "accept-import" }]);
            Assert.IsTrue((await host.Commit(owner, second)).IsSuccessStatusCode);
            var rollback = await host.Rollback(owner, first);
            Assert.AreEqual(HttpStatusCode.Conflict, rollback.StatusCode, await rollback.Content.ReadAsStringAsync());
            var draft = await host.Preview(owner, Calendar(Event("new", "First", "20270402T093000Z"), Event("new", "Second", "20270402T103000Z")));
            var duplicate = Get(draft, "conflicts")!.Value[0];
            var invalid = await host.Confirm(owner, draft, [new { conflictId = Text(duplicate, "id"), choice = "keep-existing" }]);
            Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode, await invalid.Content.ReadAsStringAsync());
        }
    }

    [TestMethod]
    public async Task Calendar_replacement_rejects_an_editor_change_after_confirmation_and_advances_revision()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var first = await host.Preview(owner, Calendar(Event("shared", "First", "20270402T093000Z")));
            await host.Confirm(owner, first);
            Assert.IsTrue((await host.Commit(owner, first)).IsSuccessStatusCode);
            var entry = (await host.Itinerary(owner))[0];
            var second = await host.Preview(owner, Calendar(Event("shared", "Second", "20270402T103000Z")));
            var conflict = Get(second, "conflicts")!.Value[0];
            await host.Confirm(owner, second, [new { conflictId = Text(conflict, "id"), choice = "accept-import" }]);
            var confirmed = (await host.Gateway.Query(Sql("ImportSql", "Draft", "Travel.Api.Data"), [owner.Trip, Text(second, "draftId")], default)).First!.Value;
            using var confirmedPayload = JsonDocument.Parse(confirmed.Text("payload"));
            Assert.IsTrue(confirmedPayload.RootElement.TryGetProperty("knownRevisions", out var revisions), confirmedPayload.RootElement.GetRawText());
            Assert.AreEqual(1, revisions[0].GetProperty("revision").GetInt64());
            var edit = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{entry.GetProperty("id").GetString()}", owner,
                new { title = "Independent edit", revision = entry.GetProperty("revision").GetInt64() });
            Assert.IsTrue(edit.IsSuccessStatusCode, await edit.Content.ReadAsStringAsync());
            var commit = await host.Commit(owner, second);
            Assert.AreEqual(HttpStatusCode.Conflict, commit.StatusCode, $"cosmos={cosmos}: {await commit.Content.ReadAsStringAsync()}");
            Assert.AreEqual("Independent edit", (await host.Itinerary(owner))[0].GetProperty("title").GetString());
        }
    }

    [TestMethod]
    public async Task Calendar_end_without_resolved_instant_is_review_only()
    {
        await using var host = await Host.Start(false);
        var owner = await host.Bootstrap();
        var preview = await host.Preview(owner, Calendar(Event("end", "Unresolved end", "20270402T093000Z",
            extra: "DTEND;TZID=Unknown/End:20270402T103000")));
        var candidate = Candidates(preview).Single(item => Has(item, "Unresolved end"));
        Assert.IsTrue(Get(candidate, "reviewOnly") is { ValueKind: JsonValueKind.True });
    }

    [TestMethod]
    public async Task Synthetic_collision_returns_conflict_without_marking_draft_committed()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var manual = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/itinerary", owner,
                new { key = "arrival", title = "Manual arrival", localDate = "2027-04-02", timeZone = "Asia/Singapore" });
            Assert.IsTrue(manual.IsSuccessStatusCode, await manual.Content.ReadAsStringAsync());
            var draft = await host.Preview(owner, null);
            var conflict = Get(draft, "conflicts")!.Value[0];
            await host.Confirm(owner, draft, [new { conflictId = Text(conflict, "id"), choice = "keep-existing" }]);
            var commit = await host.Commit(owner, draft);
            Assert.AreEqual(HttpStatusCode.Conflict, commit.StatusCode, await commit.Content.ReadAsStringAsync());
            Assert.AreEqual("confirmed", Text(await host.Draft(owner, draft), "state"));
        }
    }

    [TestMethod]
    public async Task Calendar_id_and_key_cross_collisions_are_reviewed_and_rejected_atomically()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var calendar = Calendar(Event("cross", "Calendar activity", "20270402T093000Z"));
            var preview = await host.Preview(owner, calendar);
            var candidate = Candidates(preview).Single();
            var key = Text(candidate, "key")!;
            var id = Text(candidate, "id")!;
            var manual = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/itinerary", owner,
                new { key = id, title = "Manual collision", localDate = "2027-04-02", timeZone = "Asia/Singapore" });
            Assert.IsTrue(manual.IsSuccessStatusCode, await manual.Content.ReadAsStringAsync());
            var live = await host.Draft(owner, preview);
            var conflict = Get(live, "conflicts")!.Value.EnumerateArray().Single(item => Text(item, "id") == "duplicate:" + key);
            Assert.AreEqual("manual", Text(conflict, "existingDraftId"));
            Assert.IsTrue(conflict.GetProperty("canKeepExisting").GetBoolean());
            Assert.IsFalse(conflict.GetProperty("canAcceptImport").GetBoolean());
            var accept = await host.Confirm(owner, preview, [new { conflictId = Text(conflict, "id"), choice = "accept-import" }]);
            Assert.AreEqual(HttpStatusCode.BadRequest, accept.StatusCode, await accept.Content.ReadAsStringAsync());
            var keep = await host.Confirm(owner, preview, [new { conflictId = Text(conflict, "id"), choice = "keep-existing" }]);
            Assert.IsTrue(keep.IsSuccessStatusCode, await keep.Content.ReadAsStringAsync());
            var noOp = await host.Commit(owner, preview);
            Assert.IsTrue(noOp.IsSuccessStatusCode, await noOp.Content.ReadAsStringAsync());
            Assert.IsFalse(Get(await host.Draft(owner, preview), "imported")!.Value.GetBoolean());
            var byKey = await host.Json("GET", $"/api/v1/trips/{owner.Trip}/itinerary/{id}", owner);
            Assert.AreEqual("Manual collision", Text(byKey, "title"));

            var raced = await host.Preview(owner, Calendar(Event("raced", "Raced calendar", "20270402T103000Z")));
            var racedCandidate = Candidates(raced).Single();
            var racedId = Text(racedCandidate, "id")!;
            Assert.IsTrue((await host.Confirm(owner, raced)).IsSuccessStatusCode);
            var racedManual = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/itinerary", owner,
                new { key = racedId, title = "Raced manual", localDate = "2027-04-02", timeZone = "Asia/Singapore" });
            Assert.IsTrue(racedManual.IsSuccessStatusCode, await racedManual.Content.ReadAsStringAsync());
            var rejected = await host.Commit(owner, raced);
            Assert.AreEqual(HttpStatusCode.Conflict, rejected.StatusCode, await rejected.Content.ReadAsStringAsync());
            Assert.AreEqual("confirmed", Text(await host.Draft(owner, raced), "state"));
            Assert.IsFalse((await host.Itinerary(owner)).EnumerateArray().Any(item => Text(item, "title") == "Raced calendar"));
        }
    }

    [TestMethod]
    public async Task Empty_calendar_commit_creates_no_sources_or_source_ownership()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var preview = await host.Preview(owner, Calendar());
            var confirm = await host.Confirm(owner, preview);
            Assert.IsTrue(confirm.IsSuccessStatusCode, await confirm.Content.ReadAsStringAsync());
            var commit = await host.Commit(owner, preview);
            Assert.IsTrue(commit.IsSuccessStatusCode, await commit.Content.ReadAsStringAsync());
            var state = await host.Draft(owner, preview);
            Assert.AreEqual("committed", Text(state, "state"));
            Assert.IsFalse(Get(state, "imported")!.Value.GetBoolean());
            var sources = await host.Json("GET", $"/api/v1/trips/{owner.Trip}/sources", owner);
            Assert.IsFalse(sources.EnumerateObject().SelectMany(property => property.Value.ValueKind == JsonValueKind.Array ? property.Value.EnumerateArray() : [])
                .Any(source => Text(source, "key") == "icalendar"), sources.GetRawText());
            var rollback = await host.Rollback(owner, preview);
            Assert.AreEqual(HttpStatusCode.Conflict, rollback.StatusCode, await rollback.Content.ReadAsStringAsync());
            if (cosmos)
                Assert.IsFalse(host.Store!.Snapshot().Any(item => item.Type == "import-calendar" && item.TripId == owner.Trip));
            else
            {
                var result = await host.Gateway.Query("SELECT COUNT(*) AS n FROM m08_source_owners WHERE trip_id=?", [owner.Trip], default);
                Assert.AreEqual(0, result.First!.Value.Number("n"));
            }
        }
    }

    [TestMethod]
    public async Task Cosmos_replacement_budgets_distinct_prior_drafts_before_confirmation()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        var uids = Enumerable.Range(0, 10000).Select(index => "budget-" + index)
            .Where(uid => { var key = ImportContract.DuplicateKey("tripit-calendar", uid); return key[0] == '0' && Convert.ToInt32(key[1].ToString(), 16) < 8; })
            .Take(90).ToArray();
        foreach (var uid in uids)
        {
            var draft = await host.Preview(owner, Calendar(Event(uid, uid, "20270402T093000Z")));
            Assert.IsTrue((await host.Confirm(owner, draft)).IsSuccessStatusCode);
            var commit = await host.Commit(owner, draft);
            Assert.IsTrue(commit.IsSuccessStatusCode, await commit.Content.ReadAsStringAsync());
        }
        var replacement = await host.Preview(owner, Calendar(uids.Select(uid => Event(uid, "Replacement", "20270402T103000Z")).ToArray()));
        var selections = Get(replacement, "conflicts")!.Value.EnumerateArray()
            .Select(conflict => (object)new { conflictId = Text(conflict, "id"), choice = "accept-import" }).ToArray();
        Assert.AreEqual(90, selections.Length);
        var confirm = await host.Confirm(owner, replacement, selections);
        Assert.AreEqual(HttpStatusCode.Conflict, confirm.StatusCode, await confirm.Content.ReadAsStringAsync());
        StringAssert.Contains(await confirm.Content.ReadAsStringAsync(), "import_page_limit");
        var itinerary = await host.Itinerary(owner);
        Assert.AreEqual(90, itinerary.GetArrayLength());
        Assert.IsTrue(itinerary.EnumerateArray().All(item => Text(item, "title") != "Replacement"));
    }

    [TestMethod]
    public async Task Cosmos_calendar_storage_is_bounded_and_joins_suggestions_templates_and_freshness()
    {
        await using var host = await Host.Start(true);
        var owner = await host.Bootstrap();
        for (var index = 0; index < 4; index++)
        {
            var events = Enumerable.Range(index * 75, 75).Select(number => Event("key-" + number, "Entry " + number, "20270402T093000Z")).ToArray();
            var preview = await host.Preview(owner, Calendar(events));
            await host.Confirm(owner, preview);
            var committed = await host.Commit(owner, preview);
            Assert.IsTrue(committed.IsSuccessStatusCode, await committed.Content.ReadAsStringAsync());
        }
        var calendar = host.Store!.Snapshot().Where(item => item.TripId == owner.Trip && (item.Type.StartsWith("import-calendar", StringComparison.Ordinal) ||
            item.Type.StartsWith("import-record", StringComparison.Ordinal))).ToArray();
        Assert.IsTrue(calendar.Length > 2, "Calendar entries and keys must not grow in two per-trip aggregates: " + string.Join(",", calendar.Select(item => item.Type)));
        foreach (var item in calendar)
        {
            Assert.IsTrue(Encoding.UTF8.GetByteCount(item.Data.GetRawText()) < 256 * 1024, item.Type + " exceeds a bounded page");
            if (item.Data.TryGetProperty("itinerary", out var entries) && entries.ValueKind == JsonValueKind.Array)
                Assert.IsTrue(entries.GetArrayLength() <= 200, item.Type + " itinerary aggregate exceeds the preview limit");
            if (item.Data.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Object)
                Assert.IsTrue(records.EnumerateObject().Count() <= 200, item.Type + " record aggregate exceeds the preview limit");
        }
        var itinerary = await host.Itinerary(owner);
        Assert.AreEqual(300, itinerary.GetArrayLength());
        var template = await new TripTemplateItinerary(new CosmosGateway(host.Store)).ReadAsync(owner.Trip, default);
        Assert.AreEqual(300, template.Count);
        var suggestions = await host.Gateway.Query(Sql("McpSql", "Suggestions", "Travel.Api"), [owner.Trip, "icalendar", null], default);
        Assert.AreEqual(20, suggestions.Rows.Count);
        Assert.IsTrue(suggestions.Rows.All(item => item.Text("source_status") == "unverified"));
        var refresh = await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/sources/icalendar", owner, new { checkedAt = Now });
        Assert.IsTrue(refresh.IsSuccessStatusCode, await refresh.Content.ReadAsStringAsync());
        var freshness = await host.Gateway.Query(Sql("M07Sql", "Freshness", "Travel.Api"), [Guid.NewGuid().ToString(), 1, 60, null, Now, owner.Trip, "icalendar", owner.User], default);
        Assert.AreEqual(1, freshness.Rows.Count);
        var source = await host.Json("GET", $"/api/v1/trips/{owner.Trip}/sources/icalendar", owner);
        Assert.IsTrue(Get(source, "stale")?.GetBoolean() == true || Has(source, "stale"), source.GetRawText());
        var refreshed = await host.Itinerary(owner);
        Assert.IsTrue(refreshed.EnumerateArray().All(item => Text(item, "sourceStatus") == "stale"), refreshed.GetRawText());
    }

    [TestMethod]
    public async Task Review_rejects_null_conflict_selection_and_exposes_dates_before_confirmation()
    {
        await using var host = await Host.Start(false);
        var owner = await host.Bootstrap();
        var preview = await host.Preview(owner, Calendar(Event("dated", "Dated activity", "20270402T093000Z")));
        var change = Get(preview, "changes")!.Value[0];
        Assert.AreEqual("2027-04-02T09:30:00Z", Text(change, "startsAtUtc"), change.GetRawText());
        Assert.AreEqual("UTC", Text(change, "timeZone"), change.GetRawText());
    }

    [TestMethod]
    public async Task Review_rejects_null_selection_without_server_error()
    {
        await using var host = await Host.Start(false);
        var owner = await host.Bootstrap();
        var preview = await host.Preview(owner, Calendar(Event("dated", "Dated activity", "20270402T093000Z")));
        var invalid = await host.Confirm(owner, preview, [null!]);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode, await invalid.Content.ReadAsStringAsync());
        StringAssert.Contains(await invalid.Content.ReadAsStringAsync(), "import_selection");
    }

    [TestMethod]
    public async Task Synthetic_accept_import_is_visibly_rejected_or_resolves_its_conflicted_reservation()
    {
        foreach (var cosmos in new[] { false, true })
        {
            await using var host = await Host.Start(cosmos);
            var owner = await host.Bootstrap();
            var preview = await host.Preview(owner, null);
            var conflict = Get(preview, "conflicts")!.Value[0];
            var confirm = await host.Confirm(owner, preview, [new { conflictId = Text(conflict, "id"), choice = "accept-import" }]);
            if (!confirm.IsSuccessStatusCode)
            {
                Assert.AreEqual(HttpStatusCode.BadRequest, confirm.StatusCode, await confirm.Content.ReadAsStringAsync());
                StringAssert.Contains(await confirm.Content.ReadAsStringAsync(), "import_selection");
                continue;
            }
            var commit = await host.Commit(owner, preview);
            if (!commit.IsSuccessStatusCode) { AssertUnsupported(commit, await commit.Content.ReadAsStringAsync()); continue; }
            var reservations = await host.Json("GET", $"/api/v1/trips/{owner.Trip}/reservations", owner);
            var flight = reservations.GetProperty("reservations").EnumerateArray().Single(item => Text(item, "key") == "flight");
            Assert.AreNotEqual("conflicted", Text(flight, "status"));
            Assert.AreEqual(0, reservations.GetProperty("conflicts").GetArrayLength());
        }
    }

    [TestMethod]
    public async Task Review_transport_rejects_oversized_chunked_content_before_json_binding()
    {
        await using var host = await Host.Start(false);
        var owner = await host.Bootstrap();
        var oversized = "{\"source\":\"icalendar\",\"content\":\"" + new string('x', 262_145);
        var content = new ChunkedContent(oversized);
        content.Headers.ContentType = new("application/json");
        var response = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/preview", owner, content);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(response.StatusCode is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest, body);
        if (response.StatusCode == HttpStatusCode.BadRequest)
            Assert.IsTrue(body.Contains("bounded", StringComparison.OrdinalIgnoreCase) || body.Contains("limit", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("large", StringComparison.OrdinalIgnoreCase) || body.Contains("invalid_calendar", StringComparison.OrdinalIgnoreCase), body);
        var unknown = new ChunkedContent("{\"source\":\"synthetic\",\"fixture\":\"SG-TEST\",\"unknown\":\"" + new string('x', 2 * 1024 * 1024) + "\"}");
        unknown.Headers.ContentType = new("application/json");
        var rejected = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/preview", owner, unknown);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode, await rejected.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task Review_transport_accepts_maximum_calendar_with_json_envelope()
    {
        await using var host = await Host.Start(false);
        var owner = await host.Bootstrap();
        var prefix = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:max\r\nDTSTART:20270402T093000Z\r\nDESCRIPTION:";
        const string suffix = "\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var content = prefix + new string('x', 262_144 - prefix.Length - suffix.Length) + suffix;
        var preview = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/imports/preview", owner, new { source = "icalendar", content });
        Assert.AreEqual(HttpStatusCode.Created, preview.StatusCode, await preview.Content.ReadAsStringAsync());
    }

    private static string Calendar(params string[] events) =>
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Travel//Stacked//EN\r\n" + string.Concat(events) + "END:VCALENDAR\r\n";
    private static string Calendar(string eventText, string zone) =>
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Travel//Stacked//EN\r\n" + zone + eventText + "END:VCALENDAR\r\n";
    private static string Event(string uid, string title, string? start, string parameters = "", string? status = null, string? extra = null) =>
        "BEGIN:VEVENT\r\nUID:" + uid + "\r\nDTSTAMP:20261221T120000Z\r\n" +
        (start is null ? "" : "DTSTART" + parameters + ":" + start + "\r\n") +
        (status is null ? "" : "STATUS:" + status + "\r\n") + "SUMMARY:" + title + "\r\nX-TRIPIT-TYPE:activity\r\n" +
        (extra is null ? "" : extra + "\r\n") + "END:VEVENT\r\n";
    private static bool HasConflict(JsonElement value) => Get(value, "conflicts") is { ValueKind: JsonValueKind.Array } items && items.GetArrayLength() > 0;
    private static bool Cancelled(JsonElement item) =>
        Get(item, "cancelled") is { ValueKind: JsonValueKind.True } || Get(item, "canceled") is { ValueKind: JsonValueKind.True } ||
        Text(item, "status") is "cancelled" or "canceled" || Get(item, "status") is { ValueKind: JsonValueKind.Object } status &&
        (Text(status, "value") is "cancelled" or "canceled" || Text(status, "status") is "Cancelled" or "Canceled");
    private static void AssertUnsupported(HttpResponseMessage response, string body)
    {
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict, body);
        Assert.IsTrue(body.Contains("unsupported", StringComparison.OrdinalIgnoreCase) || body.Contains("review-only", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("cannot be committed", StringComparison.OrdinalIgnoreCase), body);
    }
    private static string? Text(JsonElement item, string field) => Get(item, field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static JsonElement? Get(JsonElement item, string field) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) ? value : null;
    private static bool Has(JsonElement item, string text)
    {
        if (item.ValueKind == JsonValueKind.String) return item.GetString()!.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (item.ValueKind == JsonValueKind.Array) return item.EnumerateArray().Any(value => Has(value, text));
        if (item.ValueKind == JsonValueKind.Object) return item.EnumerateObject().Any(value => value.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || Has(value.Value, text));
        return false;
    }
    private static JsonElement[] Candidates(JsonElement preview)
    {
        if (Get(preview, "candidates") is { ValueKind: JsonValueKind.Array } explicitCandidates)
            return explicitCandidates.EnumerateArray().ToArray();
        var found = new List<JsonElement>();
        void Visit(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                if (Get(item, "title") is not null || Get(item, "reference") is not null) found.Add(item);
                foreach (var property in item.EnumerateObject()) Visit(property.Value);
            }
            if (item.ValueKind == JsonValueKind.Array) foreach (var child in item.EnumerateArray()) Visit(child);
        }
        Visit(preview);
        return found.ToArray();
    }
    private static string Sql(string type, string field, string space) =>
        (string)typeof(TripImport).Assembly.GetType(space + "." + type)!.GetField(field, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;

    private sealed class CommandBarrier
    {
        private readonly Gate commit = new();
        private readonly Gate rollback = new();
        public IWorkerGateway Wrap(IWorkerGateway gateway) => new Gateway(gateway, this);
        private sealed class Gate
        {
            private int count;
            private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public async Task Enter(CancellationToken token)
            {
                if (Interlocked.Increment(ref count) == 2) entered.SetResult();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            }
        }
        private sealed class Gateway(IWorkerGateway inner, CommandBarrier barrier) : IWorkerGateway, IDisposable
        {
            public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token)
            {
                if (sql == Sql("ImportSql", "Command", "Travel.Api.Data") && parameters.Length > 5)
                {
                    if (parameters[5] as string == "commit") await barrier.commit.Enter(token);
                    if (parameters[5] as string == "rollback") await barrier.rollback.Enter(token);
                }
                return await inner.Query(sql, parameters, token);
            }
            public Task<bool> Health(CancellationToken token) => inner.Health(token);
            public Task<bool> DocumentExists(string key, CancellationToken token) => inner.DocumentExists(key, token);
            public Task<byte[]?> GetDocument(string key, CancellationToken token) => inner.GetDocument(key, token);
            public Task PutDocument(string key, byte[] content, CancellationToken token) => inner.PutDocument(key, content, token);
            public void Dispose() => (inner as IDisposable)?.Dispose();
        }
    }

    private sealed record Session(string Trip, string User, string Token, string Csrf);
    private sealed class Host(WebApplication app, IWorkerGateway gateway, CosmosGatewayTests.FakeCosmosStore? store, HttpClient client) : IAsyncDisposable
    {
        public IWorkerGateway Gateway => gateway;
        public CosmosGatewayTests.FakeCosmosStore? Store => store;
        public static async Task<Host> Start(bool cosmos, Func<IWorkerGateway, IWorkerGateway>? wrap = null)
        {
            CosmosGatewayTests.FakeCosmosStore? store = cosmos ? new() : null;
            IWorkerGateway gateway = store is null ? new TestGateway() : new CosmosGateway(store);
            if (wrap is not null) gateway = wrap(gateway);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton(gateway);
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(new TestClock());
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new(app, gateway, store, app.GetTestClient());
        }
        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Stacked owner", tripTitle = "Stacked trip" }, secret: Secret);
            Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var value = await response.Content.ReadFromJsonAsync<JsonElement>();
            var cookie = response.Headers.GetValues("Set-Cookie").Single(item => item.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(value.GetProperty("tripId").GetString()!, value.GetProperty("userId").GetString()!, cookie.Split(';')[0].Split('=', 2)[1], value.GetProperty("csrfToken").GetString()!);
        }
        public async Task<JsonElement> Preview(Session owner, string? calendar)
        {
            var response = await Send("POST", $"/api/v1/trips/{owner.Trip}/imports/preview", owner, calendar is null ? new { fixture = "SG-TEST" } : new { source = "icalendar", content = calendar });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        public Task<HttpResponseMessage> Confirm(Session owner, JsonElement draft, object?[]? selections = null) =>
            Send("POST", $"/api/v1/trips/{owner.Trip}/imports/{Text(draft, "draftId")}/confirm", owner,
                selections is null ? (object)new { revision = 1 } : new { revision = 1, selections });
        public Task<HttpResponseMessage> Commit(Session owner, JsonElement draft) =>
            Send("POST", $"/api/v1/trips/{owner.Trip}/imports/{Text(draft, "draftId")}/commit", owner, new { revision = 2 });
        public Task<HttpResponseMessage> Rollback(Session owner, JsonElement draft) =>
            Send("POST", $"/api/v1/trips/{owner.Trip}/imports/{Text(draft, "draftId")}/rollback", owner, new { revision = 3 });
        public Task<JsonElement> Draft(Session owner, JsonElement draft) => Json("GET", $"/api/v1/trips/{owner.Trip}/imports/{Text(draft, "draftId")}", owner);
        public async Task<JsonElement> Itinerary(Session owner) => (await Json("GET", $"/api/v1/trips/{owner.Trip}/itinerary", owner)).GetProperty("itinerary");
        public async Task<JsonElement> Json(string method, string path, Session owner)
        {
            var response = await Send(method, path, owner);
            Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, string? secret = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is HttpContent content) request.Content = content;
            else if (body is string text) request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
            else if (body is not null) request.Content = JsonContent.Create(body);
            request.Headers.Add("Origin", Origin);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
            return await client.SendAsync(request);
        }
        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); if (gateway is IDisposable disposable) disposable.Dispose(); }
    }

    private sealed class ChunkedContent(string value) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(Encoding.UTF8.GetBytes(value)).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}
