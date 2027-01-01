using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Web;

namespace Travel.Web.Tests;

[TestClass]
public sealed class ManualReservationClientTests
{
    private const string Reservation = """{"id":"id","key":"key","title":"Synthetic","category":"hotel","status":"unverified","sourceId":"source","sourceReference":"manual:reservation","sourceStatus":"unverified","revision":2}""";
    private const string Conflict = """{"id":"conflict","targetType":"reservation","targetId":"id","sourceId":"source","otherSourceId":"other","detail":"Synthetic conflict"}""";

    [TestMethod]
    public void Source_links_reject_credentials_queries_and_fragments()
    {
        Assert.AreEqual("https://example.test/source", ManualReservation.SafeSourceUrl("https://example.test/source"));
        Assert.AreEqual("https://example.test/booking-details", ManualReservation.SafeSourceUrl("https://example.test/booking-details"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://user:secret@example.test/source"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/source?token=private"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/source#access_token=private"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/password=private"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/booking-reference/ABC123"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/booking_ref%3DABC123"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/booking-ABC123"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/passenger%20name/ABC123"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/synthetic@example.test"));
    }

    [TestMethod]
    public void Source_link_rejects_private_identifiers_in_path_segments()
    {
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/pnr/TEST12"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/booking_ref/TEST12"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/pnr/AB-12"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/passenger/name/Synthetic"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/private/document/abc"));
        Assert.IsNull(ManualReservation.SafeSourceUrl("https://example.test/pnr%252FTEST12"));
        Assert.AreEqual("https://example.test/booking/details", ManualReservation.SafeSourceUrl("https://example.test/booking/details"));
    }

    [TestMethod]
    public async Task Reservation_list_rejects_successful_but_incomplete_payloads()
    {
        foreach (var body in new[] { "{}", """{"reservations":[]}""", """{"conflicts":[]}""",
            """{"reservations":[null],"conflicts":[]}""", """{"reservations":[{}],"conflicts":[]}""",
            """{"reservations":[{"id":"id","key":"key","title":"Synthetic","category":"hotel"}],"conflicts":[]}""",
            """{"reservations":[],"conflicts":[null]}""", """{"reservations":[],"conflicts":[{}]}""",
            """{"reservations":[],"conflicts":[{"id":"conflict","targetType":"reservation","targetId":"id","sourceId":"source","detail":"Synthetic"}]}""",
            """{"reservations":[{"id":"id","key":"key","title":"Synthetic","category":"hotel","status":"unverified","sourceId":"source","sourceReference":"manual:reservation","sourceStatus":"unverified","revision":0}],"conflicts":[]}""" })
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
    public async Task Reservation_list_accepts_complete_rows_and_conflicts()
    {
        var body = """{"reservations":[""" + Reservation + """],"conflicts":[""" + Conflict + "]}";
        var handler = new Handler((_, _) => Task.FromResult(JsonResponse(body)));
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.ReservationsAsync("trip");
        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("id", result.Value!.Reservations.Single().Id);
        Assert.AreEqual("Synthetic conflict", result.Value.Conflicts.Single().Detail);
    }

    [TestMethod]
    public async Task Reservation_mutations_reject_successful_but_unreadable_payloads()
    {
        foreach (var body in new[] { "null", "{}", """{"id":"id","key":"key","title":"Synthetic"}""", "invalid",
            """{"id":"id","key":"key","title":"Synthetic","category":"hotel","revision":1}""",
            """{"id":"id","key":"key","title":"Synthetic","category":"hotel","status":"unverified","sourceId":"source","sourceReference":"manual:reservation","sourceStatus":"unverified","revision":0}""" })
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
                Reservation;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(output, Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var list = await api.ReservationsAsync("trip");
        Assert.AreEqual("unverified", list.Value!.Reservations[0].SourceStatus);
        Assert.IsFalse(list.Value.Reservations[0].Confirmed);
        Assert.IsTrue((await api.AddReservationAsync("trip", new("Synthetic", "hotel"))).IsSuccess);
        Assert.IsTrue((await api.EditReservationAsync("trip", "key", new("Synthetic edit", "hotel", Status: "optional", Revision: 2))).IsSuccess);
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
            return new(HttpStatusCode.OK) { Content = new StringContent(Reservation, Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        Assert.IsTrue((await api.AddReservationAsync("trip", new("Synthetic", "hotel", IdempotencyKey: "retry-token"))).IsSuccess);
        Assert.IsTrue((await api.AddReservationAsync("trip", new("Synthetic", "hotel", IdempotencyKey: "retry-token"))).IsSuccess);
        Assert.IsTrue((await api.EditReservationAsync("trip", "manual-opaque", new("Synthetic", "hotel", Revision: 1))).IsSuccess);
        using var first = JsonDocument.Parse(payloads[0]);
        using var second = JsonDocument.Parse(payloads[1]);
        using var edit = JsonDocument.Parse(payloads[2]);
        Assert.AreEqual("retry-token", first.RootElement.GetProperty("idempotencyKey").GetString());
        Assert.IsFalse(first.RootElement.TryGetProperty("key", out _));
        Assert.AreEqual(first.RootElement.GetRawText(), second.RootElement.GetRawText());
        Assert.IsFalse(edit.RootElement.TryGetProperty("idempotencyKey", out _));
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
