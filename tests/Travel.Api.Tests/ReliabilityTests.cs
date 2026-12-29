using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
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
public sealed class ReliabilityTests
{
    [TestMethod]
    public async Task Scheduler_dispatches_due_reminders_without_an_http_request()
    {
        await using var host = await Host.Start(seconds: 1);
        var owner = await host.Bootstrap();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Delivery.Completion = completion;
        var scheduled = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "scheduler", kind = "deadline", message = "Synthetic scheduler", dueAt = "2026-12-21T12:00:05Z" }));
        var id = scheduled.GetProperty("id").GetString();
        host.Clock.Advance(TimeSpan.FromSeconds(5));
        await host.Delivery.Submitted.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(id, host.Delivery.Calls.Single().ReminderId);
        var current = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
        Assert.AreEqual("submitting", current.GetProperty("state").GetString());
        completion.SetResult();
        var timeout = Stopwatch.StartNew();
        while (current.GetProperty("state").GetString() != "accepted" && timeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(25);
            current = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
        }
        Assert.AreEqual("accepted", current.GetProperty("state").GetString());
        Assert.HasCount(0, await host.Dispatch(owner));
    }

    [TestMethod]
    public async Task M07_U01_FixedClock_DueExactlyAtInstantAcrossDayBoundariesAndDeduplicates()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var due = new DateTimeOffset(2026, 12, 21, 12, 0, 1, TimeSpan.Zero);
        var local = due.ToOffset(TimeSpan.FromHours(8));
        var response = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "departure", kind = "departure", message = "Synthetic departure", dueAt = local.ToString("O") });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var scheduled = await host.Body(response);
        var id = scheduled.GetProperty("id").GetString()!;
        var deliveryKey = scheduled.GetProperty("idempotencyKey").GetString()!;
        Assert.AreEqual("pending", scheduled.GetProperty("state").GetString());
        Assert.AreEqual("2026-12-21T12:00:01.0000000Z", scheduled.GetProperty("dueAt").GetString());
        var replay = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "departure", kind = "departure", message = "Synthetic departure", dueAt = due.ToString("O") }));
        Assert.AreEqual(id, replay.GetProperty("id").GetString());
        Assert.AreEqual(deliveryKey, replay.GetProperty("idempotencyKey").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "departure", kind = "departure", message = "Different", dueAt = due.ToString("O") })).StatusCode);
        Assert.AreEqual(0, (await host.Dispatch(owner)).Length);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var exact = await host.Dispatch(owner);
        Assert.HasCount(1, exact);
        Assert.AreEqual("accepted", exact[0].GetProperty("state").GetString());
        Assert.AreEqual("travel-reminder:" + id, deliveryKey);
        Assert.HasCount(1, host.Delivery.Calls);
        Assert.AreEqual(due, host.Delivery.Calls[0].DueAt);
        Assert.AreEqual(deliveryKey, host.Delivery.Calls[0].IdempotencyKey);
        Assert.HasCount(0, await host.Dispatch(owner));
        host.Clock.Advance(TimeSpan.FromDays(1));
        Assert.HasCount(0, await host.Dispatch(owner));
        var rollover = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "rollover", kind = "deadline", message = "Synthetic rollover", dueAt = "2026-12-23T01:00:00+08:00" }));
        Assert.AreEqual("2026-12-22T17:00:00.0000000Z", rollover.GetProperty("dueAt").GetString());
        Assert.HasCount(0, await host.Dispatch(owner));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "bad", kind = "deadline", message = "Synthetic", dueAt = "2026-12-23T00:00:00" })).StatusCode);
    }

    [TestMethod]
    public async Task M07_U02_SourceFreshness_ShowsStaleUnverifiedAndConfirmedWithoutLosingVerification()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        await host.Import(owner);
        var sources = (await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/freshness", owner))).GetProperty("sources");
        var hotel = sources.EnumerateArray().Single(item => item.GetProperty("key").GetString() == "hotel");
        var flight = sources.EnumerateArray().Single(item => item.GetProperty("key").GetString() == "flight");
        Assert.AreEqual("confirmed", hotel.GetProperty("status").GetString());
        Assert.IsTrue(hotel.GetProperty("confirmed").GetBoolean());
        Assert.AreEqual("unverified", flight.GetProperty("status").GetString());
        var stale = await host.Body(await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/freshness/hotel", owner, new { stale = true }));
        Assert.AreEqual("stale", stale.GetProperty("status").GetString());
        Assert.AreEqual("stale", stale.GetProperty("freshness").GetString());
        Assert.IsFalse(stale.GetProperty("confirmed").GetBoolean());
        Assert.AreEqual("2026-12-21T00:00:00Z", stale.GetProperty("lastVerifiedAt").GetString());
        Assert.AreEqual("2026-12-21T00:00:00Z", stale.GetProperty("checkedAt").GetString());
        var legacy = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/sources/hotel", owner));
        Assert.AreEqual("stale", legacy.GetProperty("status").GetString());
        Assert.IsFalse(legacy.GetProperty("confirmed").GetBoolean());
        var reservations = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reservations", owner));
        Assert.AreEqual("stale", reservations.GetProperty("reservations")[1].GetProperty("sourceStatus").GetString());
        var itinerary = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/itinerary", owner));
        Assert.AreEqual("stale", itinerary.GetProperty("itinerary")[0].GetProperty("sourceStatus").GetString());
        var listed = (await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/freshness", owner))).GetProperty("sources");
        Assert.AreEqual("stale", listed.EnumerateArray().Single(item => item.GetProperty("key").GetString() == "hotel").GetProperty("status").GetString());
        Assert.AreEqual("unverified", listed.EnumerateArray().Single(item => item.GetProperty("key").GetString() == "flight").GetProperty("status").GetString());
        var verified = await host.Body(await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/freshness/hotel", owner,
            new { checkedAt = "2026-12-21T12:00:00Z", maxAgeSeconds = 60 }));
        Assert.AreEqual("confirmed", verified.GetProperty("status").GetString());
        host.Clock.Advance(TimeSpan.FromSeconds(59));
        Assert.AreEqual("confirmed", (await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/freshness/hotel", owner))).GetProperty("status").GetString());
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var expired = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/freshness/hotel", owner));
        Assert.AreEqual("stale", expired.GetProperty("status").GetString());
        Assert.AreEqual("2026-12-21T12:00:00.0000000Z", expired.GetProperty("lastVerifiedAt").GetString());
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/freshness/hotel", viewer, new { stale = true })).StatusCode);
    }

    [TestMethod]
    public async Task M07_I01_FailedHandoff_IsVisibleAndRetryUsesSameKeyUntilAccepted()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var due = "2026-12-21T12:00:00Z";
        var created = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "retry", kind = "deadline", message = "Synthetic retry", dueAt = due }));
        var id = created.GetProperty("id").GetString()!;
        var key = created.GetProperty("idempotencyKey").GetString();
        host.Delivery.Next = TravelNotificationStatus.Unavailable;
        var failed = (await host.Dispatch(owner))[0];
        Assert.AreEqual("failed", failed.GetProperty("state").GetString());
        Assert.AreEqual("unavailable", failed.GetProperty("failure").GetString());
        Assert.IsTrue(failed.GetProperty("retryable").GetBoolean());
        Assert.HasCount(0, await host.Dispatch(owner));
        var visible = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
        Assert.AreEqual("failed", visible.GetProperty("state").GetString());
        host.Delivery.Next = TravelNotificationStatus.Accepted;
        var retried = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("accepted", retried.GetProperty("state").GetString());
        Assert.AreEqual(2L, retried.GetProperty("attempts").GetInt64());
        Assert.IsFalse(retried.GetProperty("retryable").GetBoolean());
        var duplicate = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("accepted", duplicate.GetProperty("state").GetString());
        Assert.HasCount(2, host.Delivery.Calls);
        Assert.IsTrue(host.Delivery.Calls.All(call => call.IdempotencyKey == key));
        var attempts = await host.Gateway.Query("SELECT attempt,state,failure,idempotency_key FROM m07_reminder_attempts WHERE reminder_id=? ORDER BY attempt", [id], default);
        Assert.HasCount(2, attempts.Rows);
        Assert.AreEqual("failed", attempts.Rows[0].GetProperty("state").GetString());
        Assert.AreEqual("accepted", attempts.Rows[1].GetProperty("state").GetString());
        Assert.IsTrue(attempts.Rows.All(row => row.GetProperty("idempotency_key").GetString() == key));
    }

    [TestMethod]
    public async Task M07_I01_InterruptedHandoff_BecomesVisibleAfterLeaseAndRetriesWithSameKey()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var created = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "interrupted", kind = "deadline", message = "Synthetic interrupted", dueAt = "2026-12-21T12:00:00Z" }));
        var id = created.GetProperty("id").GetString()!;
        var key = created.GetProperty("idempotencyKey").GetString();
        await host.Gateway.Query("UPDATE m07_reminders SET state='submitting',attempts=1,claimed_at=?,last_attempt_at=? WHERE id=?",
            ["2026-12-21T12:00:00.0000000Z", "2026-12-21T12:00:00.0000000Z", id], default);
        Assert.HasCount(0, await host.Dispatch(owner));
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.HasCount(0, await host.Dispatch(owner));
        var failed = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
        Assert.AreEqual("interrupted", failed.GetProperty("failure").GetString());
        var retry = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("accepted", retry.GetProperty("state").GetString());
        Assert.AreEqual(key, host.Delivery.Calls[0].IdempotencyKey);
    }

    [TestMethod]
    public async Task M07_I01_DefaultNotificationBoundary_IsUnavailableAndConcurrentDispatchClaimsOnlyOnce()
    {
        await using var host = await Host.Start(false);
        var owner = await host.Bootstrap();
        var scheduled = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "default", kind = "deadline", message = "Synthetic boundary", dueAt = "2026-12-21T12:00:00Z" }));
        var id = scheduled.GetProperty("id").GetString()!;
        var dispatches = await Task.WhenAll(host.Dispatch(owner), host.Dispatch(owner), host.Dispatch(owner));
        Assert.AreEqual(1, dispatches.Sum(items => items.Length));
        var failed = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reminders/{id}", owner));
        Assert.AreEqual("failed", failed.GetProperty("state").GetString());
        Assert.AreEqual("unavailable", failed.GetProperty("failure").GetString());
        Assert.AreEqual(1L, failed.GetProperty("attempts").GetInt64());
        Assert.HasCount(0, host.Delivery.Calls);
        var attempts = await host.Gateway.Query("SELECT attempt,state FROM m07_reminder_attempts WHERE reminder_id=?", [id], default);
        Assert.HasCount(1, attempts.Rows);
    }

    [TestMethod]
    public async Task M07_E01_ArchiveExportAndRestore_AreOwnerSafeAndExcludeSecretsAndOtherTrips()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other-trip");
        var viewer = await host.User("Other traveler", "viewer", owner, other);
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        await host.Import(owner);
        await host.Gateway.PutDocument(owner.Trip + ".private", [1, 2, 3], default);
        await host.Gateway.Query("INSERT INTO documents(trip_id,key,object_key,created_by,created_at) VALUES(?,?,?,?,?)",
            [owner.Trip, "private", owner.Trip + ".private", owner.UserId, "2026-12-21T12:00:00Z"], default);
        await host.Gateway.Query("UPDATE reservations SET reference=? WHERE trip_id=?", ["PRIVATE-BOOKING-SENTINEL", owner.Trip], default);
        await host.Gateway.Query("UPDATE itinerary_entries SET title=? WHERE trip_id=? AND key=?", ["private token: SECRET-SENTINEL", owner.Trip, "arrival"], default);
        await host.Gateway.Query("UPDATE sources SET url=? WHERE trip_id=?", ["https://user:SECRET-SENTINEL@example.test", owner.Trip], default);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/export", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive", viewer)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/export", viewer)).StatusCode);
        var archived = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive", owner);
        Assert.AreEqual(HttpStatusCode.OK, archived.StatusCode);
        var archive = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive", editor));
        Assert.AreEqual(owner.Trip, archive.GetProperty("tripId").GetString());
        Assert.HasCount(3, archive.GetProperty("itinerary").EnumerateArray().ToArray());
        Assert.HasCount(2, archive.GetProperty("reservations").EnumerateArray().ToArray());
        var exported = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/export", owner));
        var raw = exported.GetRawText();
        Assert.AreEqual("travel-trip-archive", exported.GetProperty("format").GetString());
        Assert.AreEqual(1, exported.GetProperty("version").GetInt32());
        Assert.AreEqual(owner.Trip, exported.GetProperty("tripId").GetString());
        Assert.IsFalse(raw.Contains("PRIVATE-BOOKING-SENTINEL", StringComparison.Ordinal));
        Assert.IsFalse(raw.Contains("SECRET-SENTINEL", StringComparison.Ordinal));
        Assert.AreEqual("[redacted]", exported.GetProperty("itinerary")[0].GetProperty("title").GetString());
        Assert.IsFalse(raw.Contains("objectKey", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(raw.Contains("private", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(raw.Contains(other, StringComparison.Ordinal));
        Assert.IsFalse(raw.Contains("sessionHash", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(exported.TryGetProperty("token", out _));
        Assert.IsFalse(exported.GetProperty("reservations")[0].TryGetProperty("reference", out _));
        var otherExport = await host.Send("POST", $"/api/v1/trips/{other}/archive", owner);
        Assert.AreEqual(HttpStatusCode.OK, otherExport.StatusCode);
        var otherData = await host.Body(await host.Send("GET", $"/api/v1/trips/{other}/archive/export", owner));
        Assert.IsFalse(otherData.GetRawText().Contains(owner.Trip, StringComparison.Ordinal));
        var deniedRestore = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive/restore", editor);
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedRestore.StatusCode, await deniedRestore.Content.ReadAsStringAsync());
        var restored = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive/restore", owner, new { revision = 2 });
        Assert.AreEqual(HttpStatusCode.OK, restored.StatusCode, await restored.Content.ReadAsStringAsync());
        var state = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", owner));
        Assert.AreEqual("unscheduled", state.GetProperty("state").GetString());
        Assert.HasCount(3, (await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/itinerary", owner))).GetProperty("itinerary").EnumerateArray().ToArray());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive/restore", owner)).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task M03_Archive_RevokedViewerCannotReadExportArchiveOrRestore(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var viewer = await host.User("Revoked viewer", "viewer", owner, owner.Trip);
        var path = $"/api/v1/trips/{owner.Trip}/archive";
        var ownerOnly = new[] { ("POST", path), ("GET", path + "/export"), ("POST", path + "/restore") };

        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("GET", path, viewer)).StatusCode);
        var archived = await host.Send("POST", path, owner);
        Assert.AreEqual(HttpStatusCode.OK, archived.StatusCode, await archived.Content.ReadAsStringAsync());
        var visible = await host.Body(await host.Send("GET", path, viewer));
        Assert.AreEqual(owner.Trip, visible.GetProperty("tripId").GetString());
        foreach (var (method, endpoint) in ownerOnly)
        {
            var denied = await host.Send(method, endpoint, viewer);
            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode, $"{method} {endpoint}: {await denied.Content.ReadAsStringAsync()}");
        }
        var removed = await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{viewer.UserId}", owner);
        Assert.AreEqual(HttpStatusCode.OK, removed.StatusCode, await removed.Content.ReadAsStringAsync());

        var hidden = await host.Send("GET", path, viewer);
        Assert.AreEqual(HttpStatusCode.NotFound, hidden.StatusCode, await hidden.Content.ReadAsStringAsync());
        foreach (var (method, endpoint) in ownerOnly)
        {
            var denied = await host.Send(method, endpoint, viewer);
            Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode, $"{method} {endpoint}: {await denied.Content.ReadAsStringAsync()}");
            Assert.IsFalse((await denied.Content.ReadAsStringAsync()).Contains(owner.Trip, StringComparison.Ordinal));
        }
        var stillArchived = await host.Body(await host.Send("GET", path, owner));
        Assert.AreEqual(owner.Trip, stillArchived.GetProperty("tripId").GetString());
        var restored = await host.Send("POST", path + "/restore", owner);
        Assert.AreEqual(HttpStatusCode.OK, restored.StatusCode, await restored.Content.ReadAsStringAsync());
        Assert.AreEqual("unscheduled", (await host.Body(restored)).GetProperty("state").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task M03_Archive_ExportIsScopedToEachDistinctTripOwner(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var ownerA = await host.Bootstrap();
        var tripB = await host.Create(ownerA, "archive-trip-b");
        var ownerB = await host.User("Archive owner B", "owner", ownerA, tripB);
        var removed = await host.Send("DELETE", $"/api/v1/trips/{tripB}/members/{ownerA.UserId}", ownerA);
        Assert.AreEqual(HttpStatusCode.OK, removed.StatusCode, await removed.Content.ReadAsStringAsync());
        Assert.AreNotEqual(ownerA.UserId, ownerB.UserId);
        Assert.AreEqual("owner", (await host.Body(await host.Send("GET", $"/api/v1/trips/{ownerA.Trip}", ownerA))).GetProperty("role").GetString());
        Assert.AreEqual("owner", (await host.Body(await host.Send("GET", $"/api/v1/trips/{tripB}", ownerB))).GetProperty("role").GetString());
        await host.Import(ownerA);
        await host.Import(ownerB);
        await host.SetImportField(ownerA.Trip, "itinerary", "arrival", "title", "Synthetic owner A arrival");
        await host.SetImportField(tripB, "itinerary", "arrival", "title", "Synthetic owner B arrival");
        var pathA = $"/api/v1/trips/{ownerA.Trip}/archive";
        var pathB = $"/api/v1/trips/{tripB}/archive";

        foreach (var (path, actor) in new[] { (pathA, ownerB), (pathB, ownerA) })
        {
            foreach (var (method, endpoint) in new[] { ("GET", path), ("GET", path + "/export"), ("POST", path), ("POST", path + "/restore") })
            {
                var denied = await host.Send(method, endpoint, actor);
                Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode, $"{method} {endpoint}: {await denied.Content.ReadAsStringAsync()}");
            }
        }
        var archiveA = await host.Send("POST", pathA, ownerA);
        var archiveB = await host.Send("POST", pathB, ownerB);
        Assert.AreEqual(HttpStatusCode.OK, archiveA.StatusCode, await archiveA.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, archiveB.StatusCode, await archiveB.Content.ReadAsStringAsync());
        var exportA = await host.Body(await host.Send("GET", pathA + "/export", ownerA));
        var exportB = await host.Body(await host.Send("GET", pathB + "/export", ownerB));
        Assert.AreEqual(ownerA.Trip, exportA.GetProperty("tripId").GetString());
        Assert.AreEqual(tripB, exportB.GetProperty("tripId").GetString());
        Assert.AreEqual("owner", exportA.GetProperty("slug").GetString());
        Assert.AreEqual("archive-trip-b", exportB.GetProperty("slug").GetString());
        Assert.AreEqual("Synthetic owner A arrival", exportA.GetProperty("itinerary")[0].GetProperty("title").GetString());
        Assert.AreEqual("Synthetic owner B arrival", exportB.GetProperty("itinerary")[0].GetProperty("title").GetString());
        var recordsA = exportA.GetProperty("itinerary").EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray();
        var recordsB = exportB.GetProperty("itinerary").EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray();
        Assert.IsTrue(recordsA.All(id => !exportB.GetRawText().Contains(id!, StringComparison.Ordinal)));
        Assert.IsTrue(recordsB.All(id => !exportA.GetRawText().Contains(id!, StringComparison.Ordinal)));
        Assert.IsFalse(exportA.GetRawText().Contains(tripB, StringComparison.Ordinal));
        Assert.IsFalse(exportA.GetRawText().Contains("archive-trip-b", StringComparison.Ordinal));
        Assert.IsFalse(exportA.GetRawText().Contains("Synthetic owner B", StringComparison.Ordinal));
        Assert.IsFalse(exportB.GetRawText().Contains(ownerA.Trip, StringComparison.Ordinal));
        Assert.IsFalse(exportB.GetRawText().Contains("Synthetic owner A", StringComparison.Ordinal));

        foreach (var (path, actor) in new[] { (pathA, ownerB), (pathB, ownerA) })
        {
            foreach (var (method, endpoint) in new[] { ("GET", path), ("GET", path + "/export"), ("POST", path + "/restore") })
            {
                var denied = await host.Send(method, endpoint, actor);
                Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode, $"{method} {endpoint}: {await denied.Content.ReadAsStringAsync()}");
            }
        }
        var restoredA = await host.Send("POST", pathA + "/restore", ownerA);
        Assert.AreEqual(HttpStatusCode.OK, restoredA.StatusCode, await restoredA.Content.ReadAsStringAsync());
        Assert.AreEqual("archived", (await host.Body(await host.Send("GET", $"/api/v1/trips/{tripB}", ownerB))).GetProperty("state").GetString());
        var restoredB = await host.Send("POST", pathB + "/restore", ownerB);
        Assert.AreEqual(HttpStatusCode.OK, restoredB.StatusCode, await restoredB.Content.ReadAsStringAsync());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task M03_Archive_RestoreRetainsRecordsAndSnapshotsExcludePrivateFields(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}";
        var viewer = await host.User("Archive viewer", "viewer", owner, owner.Trip);
        await host.Import(owner);
        var settings = await host.Send("PATCH", path + "/settings", owner, new { revision = 1, budget = 125.50m, currency = "USD",
            timeZone = "America/New_York", preferences = new { dietary = "PRIVATE-PREFERENCES-SENTINEL" } });
        Assert.AreEqual(HttpStatusCode.OK, settings.StatusCode, await settings.Content.ReadAsStringAsync());
        var privateResponse = await host.Send("PUT", path + "/documents/private", owner, new byte[] { 1, 2, 3 });
        Assert.AreEqual(HttpStatusCode.OK, privateResponse.StatusCode, await privateResponse.Content.ReadAsStringAsync());
        await host.SetImportField(owner.Trip, "reservations", "hotel", "reference", "PRIVATE-BOOKING-SENTINEL");
        await host.SetImportField(owner.Trip, "sources", "hotel", "url", "https://user:SECRET-SENTINEL@example.test");
        var memory = await host.Send("POST", path + "/memories", owner, new { title = "Synthetic archive memory", body = "Synthetic retained memory" });
        var lesson = await host.Send("POST", path + "/lessons", owner, new { title = "Synthetic archive lesson", body = "Synthetic retained lesson" });
        Assert.AreEqual(HttpStatusCode.Created, memory.StatusCode, await memory.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Created, lesson.StatusCode, await lesson.Content.ReadAsStringAsync());
        var memoryId = (await host.Body(memory)).GetProperty("id").GetString();
        var lessonId = (await host.Body(lesson)).GetProperty("id").GetString();
        var itineraryBefore = (await host.Body(await host.Send("GET", path + "/itinerary", owner))).GetProperty("itinerary");
        var reservationsBefore = (await host.Body(await host.Send("GET", path + "/reservations", owner))).GetProperty("reservations");
        var sourcesBefore = (await host.Body(await host.Send("GET", path + "/sources", owner))).GetProperty("sources");
        var documentsBefore = (await host.Body(await host.Send("GET", path + "/documents", owner))).GetProperty("documents");
        Assert.HasCount(3, itineraryBefore.EnumerateArray().ToArray());
        Assert.HasCount(2, reservationsBefore.EnumerateArray().ToArray());
        Assert.HasCount(7, sourcesBefore.EnumerateArray().ToArray());
        Assert.HasCount(2, documentsBefore.EnumerateArray().ToArray());
        var documents = documentsBefore.EnumerateArray().ToArray();
        CollectionAssert.AreEquivalent(new[] { "private", "sg-test-itinerary" }, documents.Select(row => row.GetProperty("key").GetString()).ToArray());
        var privateMetadata = documents.Single(row => row.GetProperty("key").GetString() == "private");
        Assert.AreEqual("unverified", privateMetadata.GetProperty("status").GetString());
        Assert.IsTrue(privateMetadata.GetProperty("contentAvailable").GetBoolean());
        Assert.IsFalse(privateMetadata.TryGetProperty("objectKey", out _));
        var fixtureMetadata = documents.Single(row => row.GetProperty("key").GetString() == "sg-test-itinerary");
        Assert.IsFalse(fixtureMetadata.GetProperty("contentAvailable").GetBoolean());
        CollectionAssert.AreEquivalent(new[] { "private", "sg-test-itinerary" },
            documentsBefore.EnumerateArray().Select(row => row.GetProperty("key").GetString()).ToArray());
        Assert.IsTrue(documentsBefore.EnumerateArray().Any(row => row.GetProperty("key").GetString() == "private"));
        CollectionAssert.AreEquivalent(new[] { "sg-test-itinerary", "private" },
            documentsBefore.EnumerateArray().Select(row => row.Get("key")).ToArray());
        var hotel = reservationsBefore.EnumerateArray().Single(row => row.GetProperty("key").GetString() == "hotel");
        var arrival = itineraryBefore.EnumerateArray().Single(row => row.GetProperty("key").GetString() == "arrival");
        Assert.AreEqual(hotel.GetProperty("id").GetString(), arrival.GetProperty("reservationId").GetString());
        Assert.AreEqual("PRIVATE-BOOKING-SENTINEL", hotel.GetProperty("reference").GetString());
        Assert.AreEqual(JsonValueKind.Null, sourcesBefore.EnumerateArray()
            .Single(row => row.GetProperty("key").GetString() == "hotel").GetProperty("url").ValueKind);

        var archived = await host.Send("POST", path + "/archive", owner, new { revision = 2 });
        Assert.AreEqual(HttpStatusCode.OK, archived.StatusCode, await archived.Content.ReadAsStringAsync());
        var archive = await host.Body(await host.Send("GET", path + "/archive", owner));
        var viewerArchive = await host.Body(await host.Send("GET", path + "/archive", viewer));
        var exported = await host.Body(await host.Send("GET", path + "/archive/export", owner));
        Assert.AreEqual(owner.Trip, archive.GetProperty("tripId").GetString());
        Assert.AreEqual(owner.Trip, viewerArchive.GetProperty("tripId").GetString());
        Assert.AreEqual(owner.Trip, exported.GetProperty("tripId").GetString());
        Assert.AreEqual("travel-trip-archive", exported.GetProperty("format").GetString());
        Assert.AreEqual(1, exported.GetProperty("version").GetInt32());
        foreach (var snapshot in new[] { archive, viewerArchive, exported })
        {
            var raw = snapshot.GetRawText();
            foreach (var field in new[] { "budget", "currency", "timeZone", "preferences", "travelerPreferences", "documents", "private", "objectKey" })
            {
                Assert.IsFalse(snapshot.TryGetProperty(field, out _), field);
            }
            foreach (var sentinel in new[] { "PRIVATE-PREFERENCES-SENTINEL", "PRIVATE-BOOKING-SENTINEL", "SG-TEST-R2", "SECRET-SENTINEL", owner.Trip + ".private" })
            {
                Assert.IsFalse(raw.Contains(sentinel, StringComparison.Ordinal), sentinel);
            }
            Assert.IsTrue(snapshot.GetProperty("itinerary").EnumerateArray().Any(row => row.GetProperty("timeZone").ValueKind == JsonValueKind.String));
            Assert.IsTrue(snapshot.GetProperty("reservations").EnumerateArray().All(row => !row.TryGetProperty("reference", out _)));
            Assert.IsTrue(snapshot.GetProperty("sources").EnumerateArray().All(row => !row.TryGetProperty("url", out _)));
            Assert.AreEqual("SG-TEST:hotel", snapshot.GetProperty("sources").EnumerateArray()
                .Single(row => row.GetProperty("key").GetString() == "hotel").GetProperty("reference").GetString());
            CollectionAssert.AreEqual(itineraryBefore.EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray(),
                snapshot.GetProperty("itinerary").EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray());
            CollectionAssert.AreEqual(reservationsBefore.EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray(),
                snapshot.GetProperty("reservations").EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray());
            CollectionAssert.AreEqual(sourcesBefore.EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray(),
                snapshot.GetProperty("sources").EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray());
            Assert.AreEqual(memoryId, snapshot.GetProperty("memories")[0].GetProperty("id").GetString());
            Assert.AreEqual(lessonId, snapshot.GetProperty("lessons")[0].GetProperty("id").GetString());
        }

        var restored = await host.Send("POST", path + "/archive/restore", owner, new { revision = 3 });
        Assert.AreEqual(HttpStatusCode.OK, restored.StatusCode, await restored.Content.ReadAsStringAsync());
        var trip = await host.Body(restored);
        Assert.AreEqual("unscheduled", trip.GetProperty("state").GetString());
        Assert.AreEqual(4L, trip.GetProperty("revision").GetInt64());
        Assert.AreEqual(125.50m, trip.GetProperty("budget").GetDecimal());
        Assert.AreEqual("USD", trip.GetProperty("currency").GetString());
        Assert.AreEqual("America/New_York", trip.GetProperty("timeZone").GetString());
        Assert.AreEqual("PRIVATE-PREFERENCES-SENTINEL", trip.GetProperty("preferences").GetProperty("dietary").GetString());
        var itineraryAfter = (await host.Body(await host.Send("GET", path + "/itinerary", owner))).GetProperty("itinerary");
        var reservationsAfter = (await host.Body(await host.Send("GET", path + "/reservations", owner))).GetProperty("reservations");
        var sourcesAfter = (await host.Body(await host.Send("GET", path + "/sources", owner))).GetProperty("sources");
        var documentsAfter = (await host.Body(await host.Send("GET", path + "/documents", owner))).GetProperty("documents");
        foreach (var (before, after, hasTitle) in new[] { (itineraryBefore, itineraryAfter, true), (reservationsBefore, reservationsAfter, true),
            (sourcesBefore, sourcesAfter, false), (documentsBefore, documentsAfter, true) })
        {
            CollectionAssert.AreEqual(before.EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray(),
                after.EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray());
            if (hasTitle)
            {
                CollectionAssert.AreEqual(before.EnumerateArray().Select(row => row.GetProperty("title").GetString()).ToArray(),
                    after.EnumerateArray().Select(row => row.GetProperty("title").GetString()).ToArray());
            }
        }
        Assert.AreEqual(hotel.GetProperty("id").GetString(), itineraryAfter.EnumerateArray().Single(row => row.GetProperty("key").GetString() == "arrival")
            .GetProperty("reservationId").GetString());
        Assert.AreEqual("PRIVATE-BOOKING-SENTINEL", reservationsAfter.EnumerateArray().Single(row => row.GetProperty("key").GetString() == "hotel")
            .GetProperty("reference").GetString());
        var privateDocument = await host.Send("GET", path + "/documents/private", owner);
        Assert.AreEqual(HttpStatusCode.OK, privateDocument.StatusCode);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await privateDocument.Content.ReadAsByteArrayAsync());
        var storedDocument = (await host.Data.Query(Sql.Document, [owner.Trip, "private"], default)).First;
        Assert.IsTrue(storedDocument.HasValue);
        Assert.AreEqual(owner.Trip + ".private", storedDocument.Value.GetProperty("object_key").GetString());
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await host.Data.GetDocument(owner.Trip + ".private", default));
        Assert.AreEqual(memoryId, (await host.Body(await host.Send("GET", path + "/memories", owner))).GetProperty("memories")[0].GetProperty("id").GetString());
        Assert.AreEqual(lessonId, (await host.Body(await host.Send("GET", path + "/lessons", owner))).GetProperty("lessons")[0].GetProperty("id").GetString());
        var unavailable = await host.Send("GET", path + "/archive/export", owner);
        Assert.AreEqual(HttpStatusCode.Conflict, unavailable.StatusCode, await unavailable.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task M07_E02_ArchivedMemoriesAndLessons_AreVisibleOnlyToTripMembers()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other");
        var member = await host.User("Trip viewer", "viewer", owner, owner.Trip);
        var outsider = await host.User("Other viewer", "viewer", owner, other);
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var memory = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/memories", editor, new { title = "Synthetic memory", body = "Synthetic shared memory" });
        Assert.AreEqual(HttpStatusCode.Created, memory.StatusCode, await memory.Content.ReadAsStringAsync());
        var lesson = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/lessons", owner, new { title = "Synthetic lesson", body = "Synthetic lesson learned" });
        Assert.AreEqual(HttpStatusCode.Created, lesson.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/lessons", member, new { title = "Denied", body = "Denied" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/lessons", owner, new { title = "Denied", body = "private token: SECRET-SENTINEL" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/lessons", owner, new { title = "Denied", body = "Synthetic", secret = "SECRET-SENTINEL" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive", owner)).StatusCode);
        var memories = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/memories", member));
        Assert.AreEqual("Synthetic shared memory", memories.GetProperty("memories")[0].GetProperty("body").GetString());
        var lessons = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/lessons", member));
        Assert.AreEqual("Synthetic lesson learned", lessons.GetProperty("lessons")[0].GetProperty("body").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/memories", outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/lessons", outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/export", outsider)).StatusCode);
        var exported = await host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/export", owner));
        Assert.AreEqual("Synthetic shared memory", exported.GetProperty("memories")[0].GetProperty("body").GetString());
        Assert.AreEqual("Synthetic lesson learned", exported.GetProperty("lessons")[0].GetProperty("body").GetString());
        Assert.IsFalse(exported.GetRawText().Contains("SECRET-SENTINEL", StringComparison.Ordinal));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{member.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/memories", member)).StatusCode);
    }

    [TestMethod]
    public async Task M07_O01_Operations_RecordOutcomesWithoutPrivateTags()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var metrics = new List<(string Name, string? Operation, string? Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == Observability.Source) meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var labels = tags.ToArray();
            if (instrument.Name.StartsWith("travel.reminder", StringComparison.Ordinal) || instrument.Name.StartsWith("travel.archive", StringComparison.Ordinal))
                metrics.Add((instrument.Name, labels.SingleOrDefault(tag => tag.Key == "operation").Value?.ToString(),
                    labels.SingleOrDefault(tag => tag.Key == "outcome").Value?.ToString()));
            if (labels.Any(tag => tag.Key is "tripId" or "message" or "idempotencyKey")) Assert.Fail("Private metric tag");
        });
        listener.Start();
        var activities = new List<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => { if (activity.OperationName == "reliability.operation") activities.Add(activity); }
        };
        ActivitySource.AddActivityListener(activityListener);
        host.Delivery.Next = TravelNotificationStatus.Rejected;
        var scheduled = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "observability", kind = "deadline", message = "PRIVATE-NOTIFICATION-SENTINEL", dueAt = "2026-12-21T12:00:00Z" }));
        var id = scheduled.GetProperty("id").GetString()!;
        await host.Dispatch(owner);
        host.Delivery.Next = TravelNotificationStatus.Accepted;
        await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner);
        await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive", owner);
        await host.Send("GET", $"/api/v1/trips/{owner.Trip}/archive/export", owner);
        await host.Send("POST", $"/api/v1/trips/{owner.Trip}/archive/restore", owner);
        Assert.IsTrue(metrics.Any(item => item.Name == "travel.reminder.count" && item.Operation == "delivery" && item.Outcome == "rejected"));
        Assert.IsTrue(metrics.Any(item => item.Name == "travel.reminder.count" && item.Operation == "failure" && item.Outcome == "rejected"));
        Assert.IsTrue(metrics.Any(item => item.Name == "travel.reminder.count" && item.Operation == "retry" && item.Outcome == "attempted"));
        Assert.IsTrue(metrics.Any(item => item.Name == "travel.archive.count" && item.Operation == "export" && item.Outcome == "ok"));
        Assert.IsTrue(metrics.Any(item => item.Name == "travel.archive.count" && item.Operation == "restore" && item.Outcome == "ok"));
        Assert.IsTrue(activities.Any(activity => activity.GetTagItem("operation") as string == "delivery" && activity.GetTagItem("outcome") as string == "rejected"));
        Assert.IsTrue(activities.All(activity => activity.TagObjects.All(tag => tag.Key is "operation" or "outcome")));
        Assert.IsFalse(activities.Any(activity => activity.TagObjects.Any(tag => tag.Value?.ToString()?.Contains("PRIVATE-NOTIFICATION-SENTINEL", StringComparison.Ordinal) == true)));
    }

    private sealed class FakeDelivery : ITravelNotificationDelivery
    {
        private readonly TaskCompletionSource submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TravelNotificationStatus Next { get; set; } = TravelNotificationStatus.Accepted;
        public TaskCompletionSource? Completion { get; set; }
        public List<TravelNotificationRequest> Calls { get; } = [];
        public Task Submitted => submitted.Task;
        public async Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token)
        {
            Calls.Add(request);
            submitted.TrySetResult();
            if (Completion is { } completion) await completion.Task.WaitAsync(token);
            return new TravelNotificationResult(Next);
        }
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        public TestGateway Gateway { get; }
        public IWorkerGateway Data => cosmos is null ? Gateway : new CosmosGateway(cosmos);
        private readonly CosmosGatewayTests.FakeCosmosStore? cosmos;
        public TestClock Clock { get; }
        public FakeDelivery Delivery { get; }
        private Host(WebApplication app, TestGateway gateway, CosmosGatewayTests.FakeCosmosStore? cosmos, TestClock clock, FakeDelivery delivery)
        { this.app = app; client = app.GetTestClient(); Gateway = gateway; this.cosmos = cosmos; Clock = clock; Delivery = delivery; }
        public static async Task<Host> Start(bool fake = true, int seconds = 0, bool cosmos = false)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
                ["Travel:AllowedOrigins:0"] = "https://travel.test", ["Travel:ReminderSchedulingSeconds"] = seconds.ToString() });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            var gateway = new TestGateway();
            await gateway.Query(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "migrations", "0007_m07.sql")), [], default);
            CosmosGatewayTests.FakeCosmosStore? store = cosmos ? new() : null;
            var clock = new TestClock();
            var delivery = new FakeDelivery();
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton<IWorkerGateway>(store is null ? gateway : new CosmosGateway(store));
            builder.Services.RemoveAll<TimeProvider>(); builder.Services.AddSingleton<TimeProvider>(clock);
            if (fake) builder.Services.AddSingleton<ITravelNotificationDelivery>(delivery);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, gateway, store, clock, delivery);
        }
        public async Task SetImportField(string trip, string section, string key, string field, string value)
        {
            if (cosmos is null)
            {
                var table = section == "itinerary" ? "itinerary_entries" : section;
                await Gateway.Query($"UPDATE {table} SET {field}=? WHERE trip_id=? AND key=?", [value, trip, key], default);
                return;
            }
            var item = cosmos.Snapshot().Single(item => item.Type == "import" && item.TripId == trip);
            var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(item.Data)!;
            var rows = JsonSerializer.Deserialize<Dictionary<string, JsonElement>[]>(data[section])!;
            var row = rows.Single(value => value["key"].GetString() == key);
            row[field] = JsonSerializer.SerializeToElement(value);
            data[section] = JsonSerializer.SerializeToElement(rows);
            Assert.IsTrue(await cosmos.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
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
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            return (await Body(response)).GetProperty("id").GetString()!;
        }
        public async Task<Session> User(string name, string role, Session owner, string trip)
        {
            var invite = await Body(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = trip, role }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", null, new { token = invite.GetProperty("token").GetString(), displayName = name });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }
        public async Task Import(Session owner) => Assert.AreEqual(HttpStatusCode.Created,
            (await Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);
        public async Task<JsonElement[]> Dispatch(Session owner)
        {
            var response = await Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/dispatch", owner);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await Body(response)).GetProperty("reminders").EnumerateArray().ToArray();
        }
        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, bool bootstrap = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is byte[] bytes) request.Content = new ByteArrayContent(bytes);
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
        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("userId").GetString()!, body.GetProperty("csrfToken").GetString()!,
                cookie.Split(';')[0].Split('=', 2)[1], body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }
        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); Gateway.Dispose(); }
    }
    private sealed record Session(string UserId, string Csrf, string Token, string Trip);
}
