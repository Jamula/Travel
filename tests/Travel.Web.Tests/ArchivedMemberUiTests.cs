using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
        public int TripRequests { get; private set; }
        public bool RestoreAfterArchiveRead { get; set; }
        public bool HoldItinerary { get; set; }
        public TaskCompletionSource ItineraryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseItinerary { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> ArchiveRequests { get; } = [];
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
                if (HoldItinerary) { ItineraryStarted.TrySetResult(); await ReleaseItinerary.Task.WaitAsync(cancellationToken); }
                if (ItineraryStatus != 200) return Response(ItineraryStatus, "{}");
            }
            if (path.EndsWith("/messages", StringComparison.Ordinal) || path.EndsWith("/history", StringComparison.Ordinal) || path.EndsWith("/conflicts", StringComparison.Ordinal))
                if (CollaborationStatus != 200) return Response(CollaborationStatus, "{}");
            if (path == "/api/v1/auth/session" && SessionStatus != 200) return Response(SessionStatus, "{}");
            if (request.Method != HttpMethod.Get && MutationStatus != 200) return Response(MutationStatus, "{}");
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

        private static HttpResponseMessage Response(int status, string body)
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
        public bool HoldEnqueue { get; set; }
        public TaskCompletionSource EnqueueStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEnqueue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private OfflineItinerary? itinerary;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            if (identifier == "Travel.enqueue" && HoldEnqueue) { EnqueueStarted.TrySetResult(); await ReleaseEnqueue.Task.WaitAsync(cancellationToken); }
            if (identifier == "Travel.queue" && typeof(TValue) == typeof(QueuedMutation[])) return (TValue)(object)Queue;
            if (identifier == "Travel.saveItinerary" && StoreItinerary) itinerary = new OfflineItinerary((string)args![1]!, (OfflineEntry[])args[2]!);
            if (identifier == "Travel.itinerary" && typeof(TValue) == typeof(OfflineItinerary))
                return StoreItinerary && itinerary is not null ? (TValue)(object)itinerary : default(TValue)!;
            if (typeof(TValue) == typeof(OfflineState)) return (TValue)(object)new OfflineState(false, 0, false);
            return default(TValue)!;
        }
    }
}
