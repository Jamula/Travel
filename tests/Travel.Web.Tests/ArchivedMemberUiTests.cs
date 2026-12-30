using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Web;
using Travel.Web.Pages;

namespace Travel.Web.Tests;

[TestClass]
public sealed class ArchivedMemberUiTests
{
    [TestMethod]
    [DataRow("viewer")]
    [DataRow("editor")]
    public async Task Archived_members_see_memories_and_lessons_without_owner_actions(string role)
    {
        var fixture = new Fixture
        {
            Role = role, Archived = true,
            Memories = """[{"id":"memory","kind":"memory","title":"Shared memory","body":"Synthetic memory text"}]""",
            Lessons = """[{"id":"lesson","kind":"lesson","title":"Shared lesson","body":"Synthetic lesson text"}]"""
        };
        var html = await Render(fixture);
        StringAssert.Contains(html, "Memories and lessons");
        StringAssert.Contains(html, "This trip is archived.");
        StringAssert.Contains(html, "Shared memory");
        StringAssert.Contains(html, "Synthetic memory text");
        StringAssert.Contains(html, "Shared lesson");
        StringAssert.Contains(html, "Synthetic lesson text");
        Assert.IsFalse(html.Contains("Archive trip", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("Restore trip", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("Export", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/archive/memories", "/api/v1/trips/trip/archive/lessons" }, fixture.ArchiveRequests);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.saveItinerary" or "Travel.enqueue"));
    }

    [TestMethod]
    public async Task Active_trip_uses_member_entry_routes_and_shows_empty_states()
    {
        var fixture = new Fixture();
        var html = await Render(fixture);
        StringAssert.Contains(html, "No memories yet.");
        StringAssert.Contains(html, "No lessons yet.");
        Assert.IsFalse(html.Contains("This trip is archived.", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/memories", "/api/v1/trips/trip/lessons" }, fixture.ArchiveRequests);
    }

    [TestMethod]
    [DataRow("viewer")]
    [DataRow("editor")]
    public async Task Archived_members_see_empty_states_without_owner_actions_or_offline_caching(string role)
    {
        var fixture = new Fixture { Role = role, Archived = true };
        var html = await Render(fixture);
        StringAssert.Contains(html, "This trip is archived.");
        StringAssert.Contains(html, "No memories yet.");
        StringAssert.Contains(html, "No lessons yet.");
        Assert.IsFalse(html.Contains("Memories and lessons could not be loaded", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("Archive trip", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("Restore trip", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("Export", StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/archive/memories", "/api/v1/trips/trip/archive/lessons" }, fixture.ArchiveRequests);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.saveItinerary" or "Travel.enqueue"));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(404)]
    public async Task Denied_lesson_request_never_renders_successful_memory_data(int status)
    {
        var fixture = new Fixture
        {
            Archived = true, LessonStatus = status, SessionStatus = status == 401 ? 401 : 200,
            Memories = """[{"id":"memory","kind":"memory","title":"Do not display","body":"Synthetic private fixture"}]"""
        };
        var html = await Render(fixture);
        StringAssert.Contains(html, status == 401 ? "You need to sign in to view this trip." : "Memories and lessons are unavailable for this trip.");
        Assert.IsFalse(html.Contains("Do not display", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("Synthetic private fixture", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("No memories yet.", StringComparison.Ordinal));
        if (status == 401) Assert.IsTrue(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Offline_or_conflicting_archive_does_not_render_or_cache_entries()
    {
        var fixture = new Fixture { Archived = true, MemoryStatus = 0, Lessons = """[{"id":"lesson","kind":"lesson","title":"Do not display","body":"Synthetic private fixture"}]""" };
        var html = await Render(fixture);
        StringAssert.Contains(html, "Memories and lessons could not be loaded. Please try again.");
        Assert.IsFalse(html.Contains("Do not display", StringComparison.Ordinal));
        Assert.IsFalse(html.Contains("No memories yet.", StringComparison.Ordinal));
        fixture = new Fixture { Archived = true, LessonStatus = 409 };
        html = await Render(fixture);
        StringAssert.Contains(html, "Memories and lessons could not be loaded. Please try again.");
        Assert.AreEqual(2, fixture.TripRequests);
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/archive/memories", "/api/v1/trips/trip/archive/lessons" }, fixture.ArchiveRequests);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.saveItinerary" or "Travel.enqueue"));
    }

    [TestMethod]
    public async Task Restored_archive_conflict_reloads_parent_and_retries_active_routes_once()
    {
        var fixture = new Fixture
        {
            Archived = true, RestoreAfterArchiveRead = true,
            Memories = """[{"id":"memory","kind":"memory","title":"Shared memory","body":"Synthetic memory text"}]""",
            Lessons = """[{"id":"lesson","kind":"lesson","title":"Shared lesson","body":"Synthetic lesson text"}]"""
        };
        var html = await Render(fixture);
        StringAssert.Contains(html, "Synthetic memory text");
        StringAssert.Contains(html, "Synthetic lesson text");
        Assert.IsFalse(html.Contains("This trip is archived.", StringComparison.Ordinal));
        Assert.AreEqual(2, fixture.TripRequests);
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/archive/memories", "/api/v1/trips/trip/archive/lessons",
            "/api/v1/trips/trip/memories", "/api/v1/trips/trip/lessons" }, fixture.ArchiveRequests);
    }

    [TestMethod]
    public async Task Archive_client_escapes_trip_ids_and_does_not_invent_a_success_when_denied()
    {
        var fixture = new Fixture { MemoryStatus = 404, LessonStatus = 401 };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        var memories = await api.ArchiveMemoriesAsync("trip/with space", true);
        var lessons = await api.ArchiveLessonsAsync("trip/with space", false);
        Assert.AreEqual(404, memories.Status);
        Assert.IsNull(memories.Value);
        Assert.AreEqual(401, lessons.Status);
        Assert.IsNull(lessons.Value);
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip%2Fwith%20space/archive/memories", "/api/v1/trips/trip%2Fwith%20space/lessons" }, fixture.ArchiveRequests);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Archive_client_leaves_session_cleanup_to_the_current_page_for_both_entry_types()
    {
        var fixture = new Fixture { MemoryStatus = 401, LessonStatus = 401 };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        Assert.AreEqual(401, (await api.ArchiveMemoriesAsync("trip", true)).Status);
        Assert.AreEqual(401, (await api.ArchiveLessonsAsync("trip", true)).Status);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Archive_entry_not_found_does_not_clear_trip_offline_data_but_parent_not_found_does()
    {
        var fixture = new Fixture { MemoryStatus = 404, LessonStatus = 404, TripStatus = 404 };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        Assert.AreEqual(404, (await api.ArchiveMemoriesAsync("trip", true)).Status);
        Assert.AreEqual(404, (await api.ArchiveLessonsAsync("trip", true)).Status);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
        Assert.AreEqual(404, (await api.TripAsync("trip")).Status);
        Assert.IsTrue(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && (string)call.Arguments[0]! == "trip"));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(404)]
    [DataRow(503)]
    public async Task Offline_opt_in_preserves_itinerary_denial_status_without_saving(int status)
    {
        var fixture = new Fixture { ItineraryStatus = status };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        var result = await api.OptInAsync("synthetic-user", "trip");
        Assert.AreEqual(status, result.Status);
        Assert.IsFalse(result.Value);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary"));
        if (status == 401) Assert.IsTrue(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        if (status == 404) Assert.IsTrue(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip" && (string)call.Arguments[0]! == "trip"));
        if (status == 503) Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Offline_opt_in_reports_success_only_when_the_safe_itinerary_was_saved()
    {
        var fixture = new Fixture();
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        var result = await api.OptInAsync("synthetic-user", "trip");
        Assert.AreEqual(200, result.Status);
        Assert.IsTrue(result.Value);
        Assert.IsTrue(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary" && (string)call.Arguments[1]! == "trip"));
        fixture.Runtime.StoreItinerary = false;
        fixture.Runtime.Calls.Clear();
        result = await api.OptInAsync("synthetic-user", "trip");
        Assert.AreEqual(200, result.Status);
        Assert.IsFalse(result.Value);
    }

    [TestMethod]
    public async Task Session_revalidation_can_preserve_private_state_until_authorization_is_confirmed()
    {
        var fixture = new Fixture { SessionStatus = 401 };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        var result = await api.SessionAsync(false);
        Assert.AreEqual(401, result.Status);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        result = await api.SessionAsync();
        Assert.AreEqual(401, result.Status);
        Assert.IsTrue(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Page_owned_reads_defer_unauthorized_cleanup_until_session_revalidation()
    {
        var fixture = new Fixture { TripStatus = 401, ItineraryStatus = 401, CollaborationStatus = 401 };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        Assert.AreEqual(401, (await api.TripAsync("trip", false)).Status);
        Assert.AreEqual(401, (await api.ItineraryAsync("trip", false)).Status);
        Assert.AreEqual(401, (await api.MessagesAsync("trip", false)).Status);
        Assert.AreEqual(401, (await api.HistoryAsync("trip", false)).Status);
        Assert.AreEqual(401, (await api.ConflictsAsync("trip", false)).Status);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Global_revocation_rejects_a_pending_offline_write_from_the_previous_authorization_generation()
    {
        var fixture = new Fixture { HoldItinerary = true };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        var pending = api.OptInAsync("synthetic-user", "trip", false);
        await fixture.ItineraryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await api.ClearPrivateAsync();
        fixture.ReleaseItinerary.SetResult();
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(401, result.Status);
        Assert.IsFalse(result.Value);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary"));
    }

    [TestMethod]
    public async Task Account_transition_invalidates_pending_opt_in_before_switching_storage_user()
    {
        var fixture = new Fixture { HoldItinerary = true };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await api.SessionAsync(false);
        var generation = api.AuthorizationGeneration;
        var pending = api.OptInAsync("synthetic-user", "trip", false);
        await fixture.ItineraryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.SessionUser = "renewed-user";
        await api.SessionAsync(false);
        Assert.AreEqual(generation + 1, api.AuthorizationGeneration);
        fixture.ReleaseItinerary.SetResult();
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(401, result.Status);
        Assert.IsFalse(result.Value);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary"));
        var userCalls = fixture.Runtime.Calls.Where(call => call.Identifier == "Travel.setUser").Select(call => (string)call.Arguments[0]!).ToArray();
        CollectionAssert.AreEqual(new[] { "synthetic-user", "renewed-user" }, userCalls);
    }

    [TestMethod]
    public async Task Opt_in_rejects_an_old_supplied_user_even_if_generation_was_captured_after_account_switch()
    {
        var fixture = new Fixture { SessionUser = "renewed-user" };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await api.SessionAsync(false);
        var result = await api.OptInAsync("synthetic-user", "trip", false);
        Assert.AreEqual(401, result.Status);
        Assert.IsFalse(result.Value);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary"));
    }

    [TestMethod]
    public async Task Newer_session_503_during_account_switch_fences_old_account_opt_ins()
    {
        var fixture = new Fixture { HoldItinerary = true };
        var newerResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SessionResponse = (index, _) =>
        {
            if (index == 3)
            {
                newerResponse.TrySetResult();
                return Task.FromResult(Fixture.Response(503, "{}"));
            }
            return Task.FromResult(Fixture.Response(200, index == 1
                ? """{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""
                : """{"userId":"renewed-user","csrfToken":"renewed-csrf"}"""));
        };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await api.SessionAsync(false);
        var generation = api.AuthorizationGeneration;
        var pending = api.OptInAsync("synthetic-user", "trip", false, generation);
        await fixture.ItineraryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Runtime.HoldSetUser = "renewed-user";
        var switching = api.SessionAsync(false);
        await fixture.Runtime.SetUserStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var newer = api.SessionAsync(false);
        await newerResponse.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var duringSwitch = api.OptInAsync("synthetic-user", "trip", false);
        fixture.Runtime.ReleaseSetUser.SetResult();
        fixture.ReleaseItinerary.SetResult();
        Assert.AreEqual(503, (await newer.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.AreEqual(0, (await switching.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        var pendingResult = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(401, pendingResult.Status);
        Assert.IsFalse(pendingResult.Value);
        var duringResult = await duringSwitch.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(401, duringResult.Status);
        Assert.IsFalse(duringResult.Value);
        var after = await api.OptInAsync("synthetic-user", "trip", false);
        Assert.AreEqual(401, after.Status);
        Assert.IsFalse(after.Value);
        Assert.AreEqual(1, fixture.ItineraryRequests);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary"));
    }

    [TestMethod]
    public async Task Replay_can_defer_unauthorized_cleanup_for_the_current_page()
    {
        var fixture = new Fixture { MutationStatus = 401 };
        fixture.Runtime.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "synthetic" }), false)];
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        Assert.AreEqual(401, await api.ReplayAsync("synthetic-user", "trip", false));
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(200)]
    [DataRow(401)]
    [DataRow(409)]
    public async Task Replay_account_switch_does_not_dequeue_or_clear_new_user_when_old_request_finishes(int status)
    {
        var fixture = new Fixture { HoldMutation = true, HeldMutationStatus = status };
        fixture.Runtime.Queue = [new("first", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "synthetic" }), false),
            new("second", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "second" }), false)];
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await api.SessionAsync(false);
        var pending = api.ReplayAsync("synthetic-user", "trip");
        await fixture.MutationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.SessionUser = "renewed-user";
        await api.SessionAsync(false);
        fixture.Runtime.SeedItinerary("renewed-user", "trip");
        fixture.ReleaseMutation.SetResult();
        Assert.AreEqual(401, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(1, fixture.Mutations.Count);
        Assert.AreEqual("synthetic-csrf", fixture.Mutations[0].Csrf);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.dequeue" or "Travel.markConflict" or "Travel.clearQueue" or "Travel.clearPrivate"));
        Assert.IsTrue((await api.OfflineStateAsync("trip")).Enabled);
        Assert.AreEqual("renewed-user", fixture.Runtime.ActiveUser);
    }

    [TestMethod]
    public async Task Queue_writes_are_serialized_with_global_revocation()
    {
        var fixture = new Fixture();
        fixture.Runtime.HoldEnqueue = true;
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await api.SessionAsync(false);
        var queued = api.QueueMessageAsync("synthetic-user", "trip", "message", "synthetic", "key");
        await fixture.Runtime.EnqueueStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var revoked = api.ClearPrivateAsync();
        Assert.IsFalse(revoked.IsCompleted);
        fixture.Runtime.ReleaseEnqueue.SetResult();
        Assert.IsTrue(await queued.WaitAsync(TimeSpan.FromSeconds(5)));
        await revoked.WaitAsync(TimeSpan.FromSeconds(5));
        var identifiers = fixture.Runtime.Calls.Select(call => call.Identifier).ToArray();
        Assert.IsTrue(Array.IndexOf(identifiers, "Travel.enqueue") < Array.IndexOf(identifiers, "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow("message")]
    [DataRow("trip.edit")]
    [DataRow("message.edit")]
    public async Task Queue_writes_finish_before_revocation_and_stale_calls_cannot_repopulate_storage(string operation)
    {
        var fixture = new Fixture();
        fixture.Runtime.HoldEnqueue = true;
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await api.SessionAsync(false);
        var generation = api.AuthorizationGeneration;
        var queued = Queue(api, operation, generation);
        await fixture.Runtime.EnqueueStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var revoked = api.ClearPrivateAsync();
        Assert.IsFalse(revoked.IsCompleted);
        fixture.Runtime.ReleaseEnqueue.SetResult();
        Assert.IsTrue(await queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(await revoked.WaitAsync(TimeSpan.FromSeconds(5)));
        fixture.Runtime.HoldEnqueue = false;
        Assert.IsFalse(await Queue(api, operation));
        Assert.IsFalse(await Queue(api, operation, generation));
        fixture.SessionUser = "renewed-user";
        await api.SessionAsync(false);
        Assert.IsFalse(await Queue(api, operation, generation));
        Assert.AreEqual(1, fixture.Runtime.Enqueued.Count);
        CollectionAssert.AreEqual(new[] { "Travel.enqueue", "Travel.clearPrivate" },
            fixture.Runtime.Calls.Where(call => call.Identifier is "Travel.enqueue" or "Travel.clearPrivate").Select(call => call.Identifier).ToArray());
    }

    [TestMethod]
    public async Task Opt_in_rejects_explicit_stale_authorization_before_fetch_and_after_pending_itinerary()
    {
        var fixture = new Fixture { HoldItinerary = true };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await api.SessionAsync(false);
        var generation = api.AuthorizationGeneration;
        var pending = api.OptInAsync("synthetic-user", "trip", false, generation);
        await fixture.ItineraryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.SessionUser = "renewed-user";
        await api.SessionAsync(false);
        fixture.ReleaseItinerary.SetResult();
        var stale = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(401, stale.Status);
        Assert.IsFalse(stale.Value);
        var rejected = await api.OptInAsync("renewed-user", "trip", false, generation);
        Assert.AreEqual(401, rejected.Status);
        Assert.IsFalse(rejected.Value);
        Assert.AreEqual(1, fixture.ItineraryRequests);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.saveItinerary" or "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Disposed_page_opt_in_cannot_recreate_itinerary_removed_by_reopened_page()
    {
        var fixture = new Fixture { HoldItinerary = true, HoldItineraryOnRequest = 2 };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(fixture.Runtime).AddSingleton(api).BuildServiceProvider();
        await using var renderer = new PageRenderer(services);
        var oldPage = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = renderer.Mount();
            await renderer.Render(page);
            return page;
        });
        Task oldOptIn = Task.CompletedTask;
        await renderer.Dispatcher.InvokeAsync(() => { oldOptIn = renderer.Event(oldPage, "Save approved itinerary for offline use"); });
        await fixture.ItineraryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Remove(oldPage));
        await fixture.Runtime.StopReconnect.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reopened = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = renderer.Mount();
            await renderer.Render(page);
            return page;
        });
        await renderer.Dispatcher.InvokeAsync(() => renderer.Event(reopened, "Save approved itinerary for offline use"));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Event(reopened, "Remove offline data and queued changes"));
        Assert.IsTrue(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.saveItinerary"));
        Assert.IsTrue(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        fixture.ReleaseItinerary.SetResult();
        await oldOptIn.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse((await api.OfflineStateAsync("trip")).Enabled);
        Assert.AreEqual(1, fixture.Runtime.Calls.Count(call => call.Identifier == "Travel.saveItinerary"));
        Assert.AreEqual(1, fixture.Runtime.Calls.Count(call => call.Identifier == "Travel.forgetTrip"));
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(404)]
    public async Task Stale_page_opt_in_denial_does_not_clear_new_account_storage(int status)
    {
        var fixture = new Fixture { HoldItinerary = true, HoldItineraryOnRequest = 2, HeldItineraryStatus = status };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(fixture.Runtime).AddSingleton(api).BuildServiceProvider();
        await using var renderer = new PageRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root);
            return root;
        });
        Task pending = Task.CompletedTask;
        await renderer.Dispatcher.InvokeAsync(() => { pending = renderer.Event(page, "Save approved itinerary for offline use"); });
        await fixture.ItineraryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.SessionUser = "renewed-user";
        await api.SessionAsync(false);
        await renderer.Dispatcher.InvokeAsync(() => { });
        fixture.Runtime.SeedItinerary("renewed-user", "trip");
        fixture.ReleaseItinerary.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
        Assert.IsTrue((await api.OfflineStateAsync("trip")).Enabled);
        Assert.AreEqual("trip", (await api.ItineraryAsync("trip", false)).Value?.Trip);
    }

    [TestMethod]
    public async Task Disposed_page_stale_401_does_not_clear_or_notify_after_account_renewal()
    {
        var fixture = new Fixture { HoldItinerary = true, HoldItineraryOnRequest = 2, HeldItineraryStatus = 401 };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        var notifications = 0;
        api.SessionRevoked += () => notifications++;
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(fixture.Runtime).AddSingleton(api).BuildServiceProvider();
        await using var renderer = new PageRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root);
            return root;
        });
        Task pending = Task.CompletedTask;
        await renderer.Dispatcher.InvokeAsync(() => { pending = renderer.Event(page, "Save approved itinerary for offline use"); });
        await fixture.ItineraryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await renderer.Dispatcher.InvokeAsync(() => renderer.Remove(page));
        fixture.SessionUser = "renewed-user";
        await api.SessionAsync(false);
        fixture.Runtime.SeedItinerary("renewed-user", "trip");
        fixture.ReleaseItinerary.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, notifications);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.IsTrue((await api.OfflineStateAsync("trip")).Enabled);
    }

    [TestMethod]
    public async Task Confirmed_page_401_cleans_private_state_and_later_session_503_does_not_restore_it()
    {
        var fixture = new Fixture { HoldItinerary = true, HoldItineraryOnRequest = 2, HeldItineraryStatus = 401 };
        fixture.Runtime.SeedItinerary("synthetic-user", "trip");
        fixture.Runtime.OfflineEnabled = false;
        fixture.SessionResponse = (index, _) => Task.FromResult(Fixture.Response(index == 1 ? 200 : index == 2 ? 401 : 503,
            """{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(fixture.Runtime).AddSingleton(api).BuildServiceProvider();
        await using var renderer = new PageRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root);
            return root;
        });
        Task pending = Task.CompletedTask;
        await renderer.Dispatcher.InvokeAsync(() => { pending = renderer.Event(page, "Save approved itinerary for offline use"); });
        await fixture.ItineraryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.ReleaseItinerary.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(503, (await api.SessionAsync(false)).Status);
        Assert.AreEqual(1, fixture.Runtime.Calls.Count(call => call.Identifier == "Travel.clearPrivate"));
        Assert.IsNull(fixture.Runtime.ActiveUser);
        fixture.Runtime.OfflineEnabled = null;
        Assert.IsFalse((await api.OfflineStateAsync("trip")).Enabled);
        await renderer.Dispatcher.InvokeAsync(() => Assert.IsTrue(renderer.HasText(page, "You need to sign in to view this trip.")));
    }

    [TestMethod]
    public async Task Parent_401_with_same_user_session_200_is_retryable_without_stuck_loading()
    {
        var fixture = new Fixture { TripStatus = 401 };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(fixture.Runtime).AddSingleton(api).BuildServiceProvider();
        await using var renderer = new PageRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root);
            return root;
        });
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.IsTrue(renderer.HasText(page, "Travel could not load this trip. Please try again."));
            Assert.IsFalse(renderer.HasText(page, "Loading trip…"));
            Assert.IsTrue(renderer.HasText(page, "Retry dietary and transfer options"));
        });
        fixture.TripStatus = 200;
        await renderer.Dispatcher.InvokeAsync(() => renderer.Event(page, "Retry dietary and transfer options"));
        await renderer.Dispatcher.InvokeAsync(() => Assert.IsTrue(renderer.HasText(page, "Memories and lessons")));
        Assert.AreEqual(2, fixture.TripRequests);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Opt_out_from_old_account_cannot_forget_new_account_storage_after_switch()
    {
        var fixture = new Fixture();
        fixture.Runtime.SeedItinerary("synthetic-user", "trip");
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(fixture.Runtime).AddSingleton(api).BuildServiceProvider();
        await using var renderer = new PageRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root);
            return root;
        });
        fixture.Runtime.HoldSetUser = "renewed-user";
        fixture.SessionUser = "renewed-user";
        var switching = api.SessionAsync(false);
        await fixture.Runtime.SetUserStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Runtime.SeedItinerary("renewed-user", "trip");
        Task optOut = Task.CompletedTask;
        await renderer.Dispatcher.InvokeAsync(() => { optOut = renderer.Event(page, "Remove offline data and queued changes"); });
        Assert.IsFalse(optOut.IsCompleted);
        fixture.Runtime.ReleaseSetUser.SetResult();
        await switching.WaitAsync(TimeSpan.FromSeconds(5));
        await optOut.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.AreEqual("trip", (await api.ItineraryAsync("trip", false)).Value?.Trip);
        Assert.IsTrue((await api.OfflineStateAsync("trip")).Enabled);
    }

    [TestMethod]
    [DataRow(200, 410)]
    [DataRow(401, 401)]
    [DataRow(403, 403)]
    [DataRow(404, 404)]
    [DataRow(503, 503)]
    [DataRow(0, 0)]
    public async Task Replayed_message_edit_missing_is_distinct_from_parent_access(int parentStatus, int expected)
    {
        var fixture = new Fixture { MutationStatus = 404, TripStatus = parentStatus };
        fixture.Runtime.Queue = [new("edit-key", "message.edit", JsonSerializer.SerializeToElement(new { message = "missing", body = "synthetic", revision = 2 }), false)];
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await api.SessionAsync(false);
        Assert.AreEqual(expected, await api.ReplayAsync("synthetic-user", "trip"));
        var identifiers = fixture.Runtime.Calls.Select(call => call.Identifier).ToArray();
        Assert.AreEqual(1, fixture.TripRequests);
        Assert.AreEqual(parentStatus == 200, identifiers.Contains("Travel.dequeue"));
        Assert.AreEqual(parentStatus == 401, identifiers.Contains("Travel.clearPrivate"));
        Assert.AreEqual(parentStatus == 404, identifiers.Contains("Travel.forgetTrip"));
        if (parentStatus == 200) Assert.AreEqual("edit-key", fixture.Runtime.Calls.Single(call => call.Identifier == "Travel.dequeue").Arguments[2]);
        Assert.IsFalse(identifiers.Contains("Travel.markConflict"));
    }

    [TestMethod]
    [DataRow(200, "A queued message edit is no longer available and was discarded.")]
    [DataRow(404, "This trip is unavailable or could not be found.")]
    [DataRow(503, "No changes were replayed; reconnect and try again.")]
    public async Task Page_replayed_message_edit_missing_preserves_or_hides_trip_based_on_parent(int parentStatus, string notice)
    {
        var fixture = new Fixture { Archived = true, MutationStatus = 404 };
        fixture.Runtime.Queue = [new("edit-key", "message.edit", JsonSerializer.SerializeToElement(new { message = "missing", body = "synthetic", revision = 2 }), false)];
        fixture.Runtime.OfflineEnabled = true;
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(fixture.Runtime).AddSingleton(api).BuildServiceProvider();
        await using var renderer = new PageRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root);
            return root;
        });
        fixture.TripStatus = parentStatus;
        await renderer.Dispatcher.InvokeAsync(() => renderer.Event(page, "Replay queued changes (1)"));
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.IsTrue(renderer.HasText(page, notice));
            if (parentStatus == 200)
            {
                Assert.IsTrue(renderer.HasText(page, "Memories and lessons"));
                Assert.IsTrue(renderer.HasText(page, "This trip is archived. Its memories and lessons remain available to trip members."));
            }
            else if (parentStatus == 404) Assert.IsFalse(renderer.HasText(page, "Memories and lessons"));
        });
        Assert.AreEqual(parentStatus == 200, fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.dequeue"));
        Assert.AreEqual(parentStatus == 404, fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Newer_session_401_fences_older_200_without_restoring_private_user_or_csrf()
    {
        var fixture = new Fixture();
        var older = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SessionResponse = (index, token) =>
        {
            if (index == 2)
            {
                started.SetResult();
                return older.Task.WaitAsync(token);
            }
            if (index >= 3) return Task.FromResult(Fixture.Response(401, "{}"));
            return Task.FromResult(Fixture.Response(200, """{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
        };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await api.SessionAsync(false);
        var stale = api.SessionAsync(false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var current = await api.SessionAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(401, current.Status);
        older.SetResult(Fixture.Response(200, """{"userId":"old-user","csrfToken":"old-csrf"}"""));
        var staleResult = await stale.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, staleResult.Status);
        Assert.IsNull(staleResult.Value);
        CollectionAssert.AreEqual(new[] { "synthetic-user" }, fixture.Runtime.Calls.Where(call => call.Identifier == "Travel.setUser").Select(call => (string)call.Arguments[0]!).ToArray());
        Assert.AreEqual(1, fixture.Runtime.Calls.Count(call => call.Identifier == "Travel.clearPrivate"));
        Assert.IsNull(fixture.Runtime.ActiveUser);
        await api.MessageAsync("trip", "message", "synthetic", "key");
        Assert.AreEqual(1, fixture.Mutations.Count);
        Assert.IsNull(fixture.Mutations[0].Csrf);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Older_session_401_remains_available_for_page_revalidation_without_clearing_renewed_user(bool clearDenied)
    {
        var fixture = new Fixture();
        var older = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.SessionResponse = (index, token) =>
        {
            if (index == 2)
            {
                started.SetResult();
                return older.Task.WaitAsync(token);
            }
            return Task.FromResult(Fixture.Response(200, index == 1
                ? """{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""
                : """{"userId":"renewed-user","csrfToken":"renewed-csrf"}"""));
        };
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await api.SessionAsync(false);
        fixture.Runtime.SeedItinerary("synthetic-user", "trip");
        var stale = api.SessionAsync(clearDenied);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var current = await api.SessionAsync(false).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("renewed-user", current.Value?.UserId);
        fixture.Runtime.SeedItinerary("renewed-user", "trip");
        older.SetResult(Fixture.Response(401, """{"error":{"code":"unauthorized","message":"Synthetic revoked session"}}"""));
        var staleResult = await stale.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(401, staleResult.Status);
        Assert.AreEqual("Synthetic revoked session", staleResult.Error);
        Assert.IsNull(staleResult.Value);
        Assert.AreEqual("renewed-user", fixture.Runtime.ActiveUser);
        Assert.IsTrue((await api.OfflineStateAsync("trip")).Enabled);
        Assert.IsFalse(fixture.Runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        await api.MessageAsync("trip", "message", "synthetic", "key");
        Assert.AreEqual("renewed-csrf", fixture.Mutations[0].Csrf);
    }

    private static Task<bool> Queue(TravelApi api, string operation, int? generation = null) => operation switch
    {
        "message" => api.QueueMessageAsync("synthetic-user", "trip", "message", "synthetic", "key", generation),
        "trip.edit" => api.QueueTripEditAsync("synthetic-user", "trip", "synthetic", 2, "key", generation),
        _ => api.QueueMessageEditAsync("synthetic-user", "trip", "missing", "synthetic", 2, "key", generation)
    };

    private static async Task<string> Render(Fixture fixture)
    {
        using var client = new HttpClient(fixture) { BaseAddress = new Uri("https://travel.test/") };
        var api = new TravelApi(client, fixture.Runtime);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(fixture.Runtime).AddSingleton(api).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var component = await renderer.RenderComponentAsync<Trip>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Id"] = "trip" }));
            return component.ToHtmlString();
        });
    }

    private sealed class Fixture : HttpMessageHandler
    {
        public string Role { get; set; } = "viewer";
        public bool Archived { get; set; }
        public string Memories { get; set; } = "[]";
        public string Lessons { get; set; } = "[]";
        public int MemoryStatus { get; set; } = 200;
        public int LessonStatus { get; set; } = 200;
        public int TripStatus { get; set; } = 200;
        public int ItineraryStatus { get; set; } = 200;
        public int SessionStatus { get; set; } = 200;
        public string SessionUser { get; set; } = "synthetic-user";
        public int CollaborationStatus { get; set; } = 200;
        public int MutationStatus { get; set; } = 200;
        public bool HoldMutation { get; set; }
        public int HeldMutationStatus { get; set; } = 200;
        public TaskCompletionSource MutationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseMutation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int TripRequests { get; private set; }
        public bool RestoreAfterArchiveRead { get; set; }
        public bool HoldItinerary { get; set; }
        public int HoldItineraryOnRequest { get; set; } = 1;
        public int? HeldItineraryStatus { get; set; }
        public int ItineraryRequests { get; private set; }
        public TaskCompletionSource ItineraryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseItinerary { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SessionRequests { get; private set; }
        public Func<int, CancellationToken, Task<HttpResponseMessage>>? SessionResponse { get; set; }
        public List<string> ArchiveRequests { get; } = [];
        public List<(string Path, string? Csrf)> Mutations { get; } = [];
        public Runtime Runtime { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/memories", StringComparison.Ordinal) || path.EndsWith("/lessons", StringComparison.Ordinal))
            {
                ArchiveRequests.Add(path);
                var memory = path.EndsWith("/memories", StringComparison.Ordinal);
                if (RestoreAfterArchiveRead && path.Contains("/archive/", StringComparison.Ordinal))
                {
                    Archived = false;
                    return Response(409, "{}");
                }
                return Response(memory ? MemoryStatus : LessonStatus, memory ? "{\"memories\":" + Memories + "}" : "{\"lessons\":" + Lessons + "}");
            }
            if (path == "/api/v1/trips/trip") TripRequests++;
            if (path == "/api/v1/trips/trip" && TripStatus != 200) return Response(TripStatus, "{}");
            if (path.EndsWith("/itinerary", StringComparison.Ordinal))
            {
                ItineraryRequests++;
                if (HoldItinerary && ItineraryRequests == HoldItineraryOnRequest)
                {
                    ItineraryStarted.TrySetResult();
                    await ReleaseItinerary.Task.WaitAsync(cancellationToken);
                    if (HeldItineraryStatus is { } heldStatus) return Response(heldStatus, "{}");
                }
                if (ItineraryStatus != 200) return Response(ItineraryStatus, "{}");
            }
            if (path.EndsWith("/messages", StringComparison.Ordinal) || path.EndsWith("/history", StringComparison.Ordinal) || path.EndsWith("/conflicts", StringComparison.Ordinal))
                if (CollaborationStatus != 200) return Response(CollaborationStatus, "{}");
            if (path == "/api/v1/auth/session")
            {
                SessionRequests++;
                if (SessionResponse is not null) return await SessionResponse(SessionRequests, cancellationToken);
            }
            if (path == "/api/v1/auth/session" && SessionStatus != 200) return Response(SessionStatus, "{}");
            if (request.Method != HttpMethod.Get)
            {
                Mutations.Add((path, request.Headers.TryGetValues("X-Travel-CSRF", out var csrf) ? csrf.Single() : null));
                if (HoldMutation)
                {
                    HoldMutation = false;
                    MutationStarted.TrySetResult();
                    await ReleaseMutation.Task.WaitAsync(cancellationToken);
                    return Response(HeldMutationStatus, "{}");
                }
                if (MutationStatus != 200) return Response(MutationStatus, "{}");
            }
            var body = path switch
            {
                "/api/v1/auth/session" => JsonSerializer.Serialize(new { userId = SessionUser, csrfToken = "synthetic-csrf" }),
                "/api/v1/trips/trip" => JsonSerializer.Serialize(new { id = "trip", title = "Synthetic trip", role = Role, revision = 1, archivedAt = Archived ? "2026-12-21T00:00:00Z" : null }),
                _ when path.EndsWith("/itinerary", StringComparison.Ordinal) => """{"itinerary":[]}""",
                _ when path.EndsWith("/messages", StringComparison.Ordinal) => """{"messages":[],"suggestions":[]}""",
                _ when path.EndsWith("/history", StringComparison.Ordinal) => """{"history":[]}""",
                _ when path.EndsWith("/conflicts", StringComparison.Ordinal) => """{"conflicts":[]}""",
                _ => "{}"
            };
            return Response(200, body);
        }

        public static HttpResponseMessage Response(int status, string body)
        {
            if (status == 0) throw new HttpRequestException("Synthetic offline");
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Runtime : IJSRuntime
    {
        public List<(string Identifier, object?[] Arguments)> Calls { get; } = [];
        public bool StoreItinerary { get; set; } = true;
        public QueuedMutation[] Queue { get; set; } = [];
        public bool? OfflineEnabled { get; set; }
        public bool HoldEnqueue { get; set; }
        public TaskCompletionSource EnqueueStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEnqueue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopReconnect { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? HoldSetUser { get; set; }
        public TaskCompletionSource SetUserStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSetUser { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? ActiveUser { get; private set; }
        public List<(string User, string Trip, string Key, string Operation)> Enqueued { get; } = [];
        private readonly Dictionary<(string User, string Trip), OfflineItinerary> itineraries = [];
        public void SeedItinerary(string user, string trip) => itineraries[(user, trip)] = new(trip, [new("Synthetic itinerary", null, null, null, 1)]);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            if (identifier == "Travel.stopReconnect") StopReconnect.TrySetResult();
            if (identifier == "Travel.setUser")
            {
                var user = (string)args![0]!;
                if (ActiveUser is not null && ActiveUser != user) { itineraries.Clear(); Queue = []; }
                ActiveUser = user;
                if (HoldSetUser == user) { SetUserStarted.TrySetResult(); await ReleaseSetUser.Task.WaitAsync(cancellationToken); }
            }
            if (identifier == "Travel.enqueue")
            {
                if (HoldEnqueue) { EnqueueStarted.TrySetResult(); await ReleaseEnqueue.Task.WaitAsync(cancellationToken); }
                Enqueued.Add(((string)args![0]!, (string)args[1]!, (string)args[2]!, (string)args[3]!));
            }
            if (identifier == "Travel.queue" && typeof(TValue) == typeof(QueuedMutation[])) return (TValue)(object)Queue;
            if (identifier == "Travel.saveItinerary" && StoreItinerary)
            {
                ActiveUser = (string)args![0]!;
                itineraries[(ActiveUser, (string)args[1]!)] = new OfflineItinerary((string)args[1]!, (OfflineEntry[])args[2]!);
            }
            if (identifier == "Travel.itinerary" && typeof(TValue) == typeof(OfflineItinerary))
                return StoreItinerary && ActiveUser is not null && itineraries.TryGetValue((ActiveUser, (string)args![0]!), out var itinerary) ? (TValue)(object)itinerary : default(TValue)!;
            if (identifier == "Travel.forgetTrip")
            {
                if (ActiveUser is not null) itineraries.Remove((ActiveUser, (string)args![0]!));
                Queue = [];
            }
            if (identifier == "Travel.clearPrivate") { itineraries.Clear(); Queue = []; ActiveUser = null; }
            if (identifier == "Travel.dequeue") Queue = Queue.Where(item => item.Key != (string)args![2]!).ToArray();
            if (typeof(TValue) == typeof(OfflineState))
                return (TValue)(object)new OfflineState(OfflineEnabled ?? (ActiveUser is not null && itineraries.ContainsKey((ActiveUser, (string)args![0]!))), Queue.Length, Queue.Any(item => item.Conflict));
            return default(TValue)!;
        }
    }

#pragma warning disable BL0006
    private sealed class PageRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw exception;
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public int Mount() => AssignRootComponentId(InstantiateComponent(typeof(Trip)));
        public Task Render(int id) => RenderRootComponentAsync(id, ParameterView.FromDictionary(new Dictionary<string, object?> { ["Id"] = "trip" }));
        public void Remove(int id) => RemoveRootComponent(id);
        public Task Event(int id, string text)
        {
            var frames = Frames(id);
            for (var index = 0; index < frames.Length; index++)
            {
                var frame = frames[index];
                if (frame.FrameType == RenderTreeFrameType.Component && HasText(frame.ComponentId, text))
                    return Event(frame.ComponentId, text);
                if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button") continue;
                var contents = frames.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                if (string.Concat(contents.Where(item => item.FrameType == RenderTreeFrameType.Text).Select(item => item.TextContent)) != text) continue;
                var handler = contents.TakeWhile(item => item.FrameType == RenderTreeFrameType.Attribute).Single(item => item.AttributeName == "onclick");
                return DispatchEventAsync(handler.AttributeEventHandlerId, null, new MouseEventArgs());
            }
            throw new InvalidOperationException($"No button found for {text}.");
        }
        public bool HasText(int id, string value) => Frames(id).Any(frame =>
            frame.FrameType == RenderTreeFrameType.Text && frame.TextContent == value ||
            frame.FrameType == RenderTreeFrameType.Markup && frame.MarkupContent.Contains(value, StringComparison.Ordinal) ||
            frame.FrameType == RenderTreeFrameType.Component && HasText(frame.ComponentId, value));
        private RenderTreeFrame[] Frames(int id)
        {
            var frames = GetCurrentRenderTreeFrames(id);
            return frames.Array.Take(frames.Count).ToArray();
        }
    }
#pragma warning restore BL0006
}
