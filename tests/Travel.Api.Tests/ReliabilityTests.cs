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
        public TestClock Clock { get; }
        public FakeDelivery Delivery { get; }
        private Host(WebApplication app, TestGateway gateway, TestClock clock, FakeDelivery delivery)
        { this.app = app; client = app.GetTestClient(); Gateway = gateway; Clock = clock; Delivery = delivery; }
        public static async Task<Host> Start(bool fake = true, int seconds = 0)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
                ["Travel:AllowedOrigins:0"] = "https://travel.test", ["Travel:ReminderSchedulingSeconds"] = seconds.ToString() });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            var gateway = new TestGateway();
            await gateway.Query(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "migrations", "0007_m07.sql")), [], default);
            var clock = new TestClock();
            var delivery = new FakeDelivery();
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.RemoveAll<TimeProvider>(); builder.Services.AddSingleton<TimeProvider>(clock);
            if (fake) builder.Services.AddSingleton<ITravelNotificationDelivery>(delivery);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, gateway, clock, delivery);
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
            if (body is not null) request.Content = JsonContent.Create(body);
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
