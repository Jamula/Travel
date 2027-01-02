using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Web;

namespace Travel.Web.Tests;

[TestClass]
public sealed class ManualReservationClientTests
{
    [TestMethod]
    public void Source_links_reject_credentials_queries_and_fragments()
    {
        Assert.AreEqual("https://example.test/source", ManualReservation.SafeSourceUrl("https://example.test/source"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://user:secret@example.test/source"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/source?token=private"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/source#access_token=private"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/password=private"));
    }

    [TestMethod]
    public async Task Reservation_list_rejects_successful_but_incomplete_payloads()
    {
        foreach (var body in new[] { "{}", """{"reservations":[]}""", """{"conflicts":[]}""" })
        {
            var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(body, Encoding.UTF8, "application/json") }));
            var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
            var result = await api.ReservationsAsync("trip");
            Assert.AreEqual(200, result.Status);
            Assert.IsNull(result.Value);
            Assert.AreEqual("The service returned an unreadable response.", result.Error);
        }
    }

    [TestMethod]
    public async Task Reservation_mutations_reject_successful_but_unreadable_payloads()
    {
        foreach (var body in new[] { "null", "{}", """{"id":"id","key":"key","title":"Synthetic"}""", "invalid" })
        {
            var handler = new Handler((request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath == "/api/v1/auth/session"
                    ? """{"userId":"synthetic","csrfToken":"synthetic-csrf"}""" : body, Encoding.UTF8, "application/json")
            }));
            var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
            var add = await api.AddReservationAsync("trip", new("Synthetic", "hotel"));
            var edit = await api.EditReservationAsync("trip", "key", new("Synthetic edit", "hotel", Revision: 1));
            foreach (var result in new[] { add, edit })
            {
                Assert.AreEqual(200, result.Status);
                Assert.IsNull(result.Value);
                Assert.AreEqual("The service returned an unreadable response.", result.Error);
            }
        }
    }

    [TestMethod]
    public async Task Reservation_routes_preserve_revisions_safe_payload_and_source_status()
    {
        var requests = new List<(string Path, string Method, string? Body, string? Csrf)>();
        var handler = new Handler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            var csrf = request.Headers.TryGetValues("X-Travel-CSRF", out var values) ? values.Single() : null;
            requests.Add((path, request.Method.Method, body, csrf));
            var output = path == "/api/v1/auth/session" ? """{"userId":"synthetic","csrfToken":"synthetic-csrf"}""" :
                request.Method == HttpMethod.Get ? """{"reservations":[{"id":"id","key":"key","title":"Synthetic","category":"hotel","status":"unverified","sourceId":"source","sourceReference":"manual:reservation","sourceStatus":"unverified","sourceCheckedAt":null,"sourceStale":false,"revision":2,"editableStatus":true,"confirmed":false}],"conflicts":[]}""" :
                """{"id":"id","key":"key","title":"Synthetic","category":"hotel","status":"unverified","revision":2}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(output, Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var list = await api.ReservationsAsync("trip");
        Assert.AreEqual("unverified", list.Value!.Reservations[0].SourceStatus);
        Assert.IsFalse(list.Value.Reservations[0].Confirmed);
        await api.AddReservationAsync("trip", new("Synthetic", "hotel"));
        await api.EditReservationAsync("trip", "key", new("Synthetic edit", "hotel", Status: "optional", Revision: 2));
        CollectionAssert.AreEqual(new[] { "GET", "GET", "POST", "PATCH" }, requests.Select(request => request.Method).ToArray());
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/reservation-editor", "/api/v1/auth/session", "/api/v1/trips/trip/reservations",
            "/api/v1/trips/trip/reservations/key" }, requests.Select(request => request.Path).ToArray());
        using var edit = JsonDocument.Parse(requests[3].Body!);
        Assert.AreEqual(2, edit.RootElement.GetProperty("revision").GetInt32());
        Assert.AreEqual("optional", edit.RootElement.GetProperty("status").GetString());
        Assert.IsFalse(edit.RootElement.TryGetProperty("reference", out _));
        Assert.AreEqual("synthetic-csrf", requests[3].Csrf);
    }

    [TestMethod]
    public async Task Reservation_create_serializes_explicit_retry_token_but_edit_omits_it()
    {
        var payloads = new List<string>();
        var handler = new Handler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"userId":"synthetic","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json") };
            payloads.Add(await request.Content!.ReadAsStringAsync());
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"id":"id","key":"manual-opaque","title":"Synthetic","category":"hotel","revision":1}""", Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await api.AddReservationAsync("trip", new("Synthetic", "hotel", IdempotencyKey: "retry-token"));
        await api.AddReservationAsync("trip", new("Synthetic", "hotel", IdempotencyKey: "retry-token"));
        await api.EditReservationAsync("trip", "manual-opaque", new("Synthetic", "hotel", Revision: 1));
        using var first = JsonDocument.Parse(payloads[0]);
        using var second = JsonDocument.Parse(payloads[1]);
        using var edit = JsonDocument.Parse(payloads[2]);
        Assert.AreEqual("retry-token", first.RootElement.GetProperty("idempotencyKey").GetString());
        Assert.IsFalse(first.RootElement.TryGetProperty("key", out _));
        Assert.AreEqual(first.RootElement.GetRawText(), second.RootElement.GetRawText());
        Assert.IsFalse(edit.RootElement.TryGetProperty("idempotencyKey", out _));
    }

    [TestMethod]
    public async Task Reservation_denial_waits_for_reconnect_even_when_already_in_flight()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new Runtime();
        var handler = new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/reservation-editor"))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var list = api.ReservationsAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var gate = GateEntry(api);
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(list.IsCompleted);
        api.EndReconnect("trip", reconnect);
        var result = await list.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(404, result.AccessStatus);
        Assert.AreEqual("trip", runtime.Calls.Single(call => call.Identifier == "Travel.forgetTrip").Arguments[0]);
    }

    [TestMethod]
    public async Task Reservation_delayed_denial_rechecks_restored_parent_without_purging()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new Runtime();
        var handler = new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/reservation-editor"))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"trip","title":"Synthetic"}""", Encoding.UTF8, "application/json") });
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var list = api.ReservationsAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var gate = GateEntry(api);
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(list.IsCompleted);
        api.EndReconnect("trip", reconnect);
        var result = await list.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(404, result.Status);
        Assert.IsTrue(result.AccessVerified);
        Assert.IsNull(result.AccessStatus);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(403, 200)]
    [DataRow(403, 401)]
    [DataRow(403, 403)]
    [DataRow(403, 404)]
    [DataRow(403, 503)]
    [DataRow(404, 200)]
    [DataRow(404, 401)]
    [DataRow(404, 403)]
    [DataRow(404, 404)]
    [DataRow(404, 503)]
    public async Task Reservation_delayed_denial_rechecks_access_before_purging(int initial, int parent)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new Runtime();
        var api = new TravelApi(new HttpClient(new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/reservation-editor"))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)parent) { Content = new StringContent("""{"id":"trip","title":"Synthetic"}""", Encoding.UTF8, "application/json") });
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var list = api.ReservationsAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)initial));
        await Task.Delay(100);
        Assert.IsFalse(list.IsCompleted);
        api.EndReconnect("trip", reconnect);
        var result = await list.WaitAsync(TimeSpan.FromSeconds(5));
        if (parent == 200) Assert.AreEqual(initial == 403 ? 0 : 404, result.Status);
        else if (parent == 503) Assert.AreEqual(503, result.Status);
        else Assert.AreEqual(parent, result.AccessStatus);
        if (parent == 200 || parent == 503) Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(200, false)]
    [DataRow(401, true)]
    public async Task Reservation_delayed_401_confirms_session_and_cleans_without_an_editor(int sessionStatus, bool cleaned)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new Runtime();
        var api = new TravelApi(new HttpClient(new Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(new HttpResponseMessage((HttpStatusCode)sessionStatus) { Content = new StringContent("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json") });
            if (path.EndsWith("/reservation-editor", StringComparison.Ordinal))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var list = api.ReservationsAsync("trip", false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        await Task.Delay(100);
        api.EndReconnect("trip", reconnect);
        var result = await list.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(cleaned, runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(cleaned ? 401 : null, result.AccessStatus);
    }

    [TestMethod]
    public async Task Reservation_old_403_rechecks_membership_after_reconnect_gate_has_already_opened()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new Runtime();
        var api = new TravelApi(new HttpClient(new Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/reservation-editor", StringComparison.Ordinal))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}"""));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var list = api.ReservationsAsync("trip", false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        api.EndReconnect("trip", reconnect);
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        var result = await list.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, result.Status);
        Assert.IsNull(result.AccessStatus);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Reservation_inflight_401_waits_for_reconnect_then_rereads_without_a_session_probe()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var sessions = 0;
        var runtime = new Runtime();
        var api = new TravelApi(new HttpClient(new Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") { sessions++; return Task.FromResult(JsonResponse("""{"userId":"synthetic-user"}""")); }
            if (Interlocked.Increment(ref reads) == 1)
            {
                started.TrySetResult(Task.CompletedTask);
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"reservations":[],"conflicts":[]}"""));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var list = api.ReservationsAsync("trip", false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await Task.Delay(100);
        Assert.IsFalse(list.IsCompleted);
        api.EndReconnect("trip", reconnect);
        var result = await list.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(200, result.Status);
        Assert.AreEqual(0, sessions);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Reservation_retry_401_follows_a_replacement_reconnect_before_session_cleanup()
    {
        var first = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryStarted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var runtime = new Runtime();
        var api = new TravelApi(new HttpClient(new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user"}"""));
            var read = Interlocked.Increment(ref reads);
            if (read == 1) { firstStarted.TrySetResult(Task.CompletedTask); return first.Task; }
            if (read == 2) { retryStarted.TrySetResult(Task.CompletedTask); return retry.Task; }
            return Task.FromResult(JsonResponse("""{"reservations":[],"conflicts":[]}"""));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var list = api.ReservationsAsync("trip", false);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var initial = api.BeginReconnect("trip");
        first.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        api.EndReconnect("trip", initial);
        await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var replacement = api.BeginReconnect("trip");
        retry.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await Task.Delay(100);
        Assert.IsFalse(list.IsCompleted);
        api.EndReconnect("trip", replacement);
        Assert.AreEqual(200, (await list.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(404)]
    public async Task Reservation_parent_denial_rechecks_after_reconnect_started_during_lookup(int denied)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parents = 0;
        var runtime = new Runtime();
        var api = new TravelApi(new HttpClient(new Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/reservation-editor", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (Interlocked.Increment(ref parents) == 1)
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}"""));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var list = api.ReservationsAsync("trip", false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)denied));
        await Task.Delay(100);
        Assert.IsFalse(list.IsCompleted);
        api.EndReconnect("trip", reconnect);
        var result = await list.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(404, result.Status);
        Assert.IsTrue(result.AccessVerified);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Reservation_delayed_parent_denial_rechecks_newer_generation_before_cleanup()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new Runtime();
        var user = "first";
        var api = new TravelApi(new HttpClient(new Handler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new { userId = user, csrfToken = "synthetic-csrf" })));
            if (path.EndsWith("/reservation-editor"))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var list = api.ReservationsAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        user = "second";
        await api.SessionAsync();
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        var result = await list.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(404, result.Status);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(401, "Travel.clearPrivate")]
    [DataRow(404, "Travel.forgetTrip")]
    public async Task Reservation_list_guards_delayed_denial_after_an_account_switch(int status, string cleanup)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var user = "previous-user";
        var runtime = new Runtime();
        var handler = new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new { userId = user, csrfToken = "synthetic-csrf" })));
            started.TrySetResult();
            return pending.Task;
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync(false);
        var generation = api.AuthorizationGeneration;
        var list = api.ReservationsAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        user = "new-user";
        await api.SessionAsync(false);
        Assert.AreEqual(generation + 1, api.AuthorizationGeneration);
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)status));
        var result = await list.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(status, result.Status);
        Assert.IsNull(result.Value);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == cleanup));
        CollectionAssert.AreEqual(new[] { "previous-user", "new-user" },
            runtime.Calls.Where(call => call.Identifier == "Travel.setUser").Select(call => (string)call.Arguments[0]!).ToArray());
    }

    [TestMethod]
    [DataRow(401, "Travel.clearPrivate")]
    [DataRow(404, "Travel.forgetTrip")]
    public async Task Reservation_list_cleans_current_denials_only_when_owned_by_the_client(int status, string cleanup)
    {
        var runtime = new Runtime();
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)));
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        Assert.AreEqual(status, (await api.ReservationsAsync("trip", false)).Status);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
        Assert.AreEqual(status, (await api.ReservationsAsync("trip")).Status);
        var call = runtime.Calls.Single(call => call.Identifier == cleanup);
        if (status == 404) Assert.AreEqual("trip", call.Arguments[0]);
    }

    [TestMethod]
    [DataRow(401, "Travel.clearPrivate", 401)]
    [DataRow(403, "Travel.forgetTrip", 403)]
    public async Task Reservation_list_404_cleans_denied_parent_access(int parent, string cleanup, int access)
    {
        var runtime = new Runtime();
        var handler = new Handler((request, _) =>
        {
            var missingEditor = request.RequestUri!.AbsolutePath.EndsWith("/reservation-editor", StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(missingEditor ? HttpStatusCode.NotFound : (HttpStatusCode)parent)
            {
                Content = new StringContent("""{"error":{"code":"denied","message":"Denied."}}""", Encoding.UTF8, "application/json")
            });
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var result = await api.ReservationsAsync("trip");
        Assert.AreEqual(404, result.Status);
        Assert.AreEqual(access, result.AccessStatus);
        Assert.IsFalse(result.AccessVerified);
        var call = runtime.Calls.Single(item => item.Identifier == cleanup);
        if (cleanup == "Travel.forgetTrip") Assert.AreEqual("trip", call.Arguments[0]);
        Assert.IsFalse(runtime.Calls.Any(item => item.Identifier == (cleanup == "Travel.clearPrivate" ? "Travel.forgetTrip" : "Travel.clearPrivate")));
    }

    [TestMethod]
    public async Task Reservation_list_404_preserves_trip_when_parent_access_remains()
    {
        var runtime = new Runtime();
        var handler = new Handler((request, _) =>
        {
            var missing = request.RequestUri!.AbsolutePath.EndsWith("/reservation-editor", StringComparison.Ordinal);
            var body = missing
                ? """{"error":{"code":"not_found","message":"Not found."}}"""
                : """{"id":"trip","title":"Synthetic trip","role":"editor","revision":1}""";
            return Task.FromResult(new HttpResponseMessage(missing ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var result = await api.ReservationsAsync("trip");
        Assert.AreEqual(404, result.Status);
        Assert.IsNull(result.AccessStatus);
        Assert.IsTrue(result.AccessVerified);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    private static HttpResponseMessage JsonResponse(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    private static TaskCompletionSource GateEntry(TravelApi api)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(TravelApi).GetEvent("ReconnectWaitEntered", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetAddMethod(true)!.Invoke(api, [new Action<string>(_ => entered.TrySetResult())]);
        return entered;
    }

    private sealed class Runtime : IJSRuntime
    {
        public List<(string Identifier, object?[] Arguments)> Calls { get; } = [];
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, default, args);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            return ValueTask.FromResult(default(T)!);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }
}
