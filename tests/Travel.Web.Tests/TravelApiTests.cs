using System.Diagnostics;
using System.Net;
using System.Reflection;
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
public sealed class TravelApiTests
{
    [TestMethod]
    public async Task TripFailureIsNotPresentedAsAuthenticated()
    {
        var handler = new StubHandler((request, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.TripAsync("trip");
        Assert.AreEqual(404, result.Status);
        Assert.IsNull(result.Value);
        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task ApiContractsUseVersionedPathsAndSafeTraceContext()
    {
        var requests = new List<HttpRequestMessage>();
        var handler = new StubHandler((request, _) =>
        {
            requests.Add(request);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await api.SessionAsync();
        await api.AcceptInviteAsync("synthetic-token", "Synthetic");
        await api.TripsAsync();
        await api.TripAsync("id with space");

        CollectionAssert.AreEqual(new[] { "/api/v1/auth/session", "/api/v1/auth/session", "/api/v1/auth/accept-invite", "/api/v1/trips", "/api/v1/trips/id%20with%20space" }, requests.Select(x => x.RequestUri!.AbsolutePath).ToArray());
        Assert.AreEqual("pwa", requests[2].Headers.GetValues("X-Travel-Client").Single());
        Assert.AreEqual("TravelPwa", requests[2].Headers.GetValues("X-Requested-With").Single());
        foreach (var request in requests)
        {
            var trace = request.Headers.GetValues("traceparent").Single();
            StringAssert.Matches(trace, new System.Text.RegularExpressions.Regex("^00-[0-9a-f]{32}-[0-9a-f]{16}-01$"));
        }
    }

    [TestMethod]
    public async Task Targeted_invitation_acceptance_sends_explicit_consent_and_existing_csrf()
    {
        var requests = new List<(string Path, string? Csrf, string? Body)>();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, request.Headers.TryGetValues("X-Travel-CSRF", out var csrf) ? csrf.Single() : null, request.Content?.ReadAsStringAsync().Result));
            var body = path == "/api/v1/auth/session" ? """{"userId":"synthetic","csrfToken":"synthetic-csrf"}""" : """{"userId":"synthetic","tripId":"trip"}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.AcceptInviteAsync("synthetic-token", null);
        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("trip", result.Value!.TripId);
        Assert.AreEqual("synthetic-csrf", requests[1].Csrf);
        var payload = JsonDocument.Parse(requests[1].Body!).RootElement;
        Assert.AreEqual("synthetic-token", payload.GetProperty("token").GetString());
        Assert.IsTrue(payload.GetProperty("consent").GetBoolean());
        Assert.AreEqual(JsonValueKind.Null, payload.GetProperty("displayName").ValueKind);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    public async Task Login_page_sends_null_for_blank_signed_out_names_to_reach_targeted_sign_in_guidance(string name)
    {
        var requests = new List<string>();
        var handler = new StubHandler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return JsonResponse("{}", HttpStatusCode.Unauthorized);
            var body = await request.Content!.ReadAsStringAsync();
            requests.Add(body);
            using var payload = JsonDocument.Parse(body);
            return payload.RootElement.GetProperty("displayName").ValueKind == JsonValueKind.Null ?
                JsonResponse("""{"error":{"code":"unauthorized","message":"A valid session is required."}}""", HttpStatusCode.Unauthorized) :
                JsonResponse("""{"error":{"code":"invalid_request","message":"The request is invalid."}}""", HttpStatusCode.BadRequest);
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var page = LoginPage(api, "synthetic-targeted", name);
        await (Task)typeof(Login).GetMethod("AcceptAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
        var sent = JsonDocument.Parse(requests.Single()).RootElement;
        Assert.AreEqual("synthetic-targeted", sent.GetProperty("token").GetString());
        Assert.AreEqual(JsonValueKind.Null, sent.GetProperty("displayName").ValueKind);
        Assert.IsTrue(sent.GetProperty("consent").GetBoolean());
        var message = (string)typeof(Login).GetField("message", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        Assert.Contains("Sign in to the Travel account this invitation was sent to", message);
        Assert.AreEqual("synthetic-targeted", typeof(Login).GetField("token", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page));
    }

    [TestMethod]
    [DataRow("", false)]
    [DataRow("Synthetic traveler", false)]
    [DataRow("Synthetic traveler", true)]
    public async Task Login_page_preserves_new_account_name_guidance_and_omits_names_when_signed_in(string name, bool authenticated)
    {
        var requests = new List<string>();
        var handler = new StubHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                return authenticated ? JsonResponse("""{"userId":"synthetic","csrfToken":"synthetic-csrf"}""") : JsonResponse("{}", HttpStatusCode.Unauthorized);
            requests.Add(await request.Content!.ReadAsStringAsync());
            return JsonResponse("""{"error":{"code":"invalid_request","message":"The request is invalid."}}""", HttpStatusCode.BadRequest);
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var page = LoginPage(api, "synthetic-new", name, authenticated);
        await (Task)typeof(Login).GetMethod("AcceptAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
        var sent = JsonDocument.Parse(requests.Single()).RootElement;
        Assert.AreEqual("synthetic-new", sent.GetProperty("token").GetString());
        if (name.Length > 0 && !authenticated) Assert.AreEqual(name, sent.GetProperty("displayName").GetString());
        else Assert.AreEqual(JsonValueKind.Null, sent.GetProperty("displayName").ValueKind);
        Assert.IsTrue(sent.GetProperty("consent").GetBoolean());
        var message = (string)typeof(Login).GetField("message", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        if (authenticated) Assert.Contains("sign out and enter a display name", message);
        else if (name.Length == 0) Assert.Contains("Enter a display name if this invitation creates a new account", message);
        else Assert.AreEqual("The request is invalid.", message);
    }

    [TestMethod]
    public async Task MalformedErrorDoesNotLeakResponseContent()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("private sentinel", Encoding.UTF8, "text/plain") });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.TripsAsync();
        Assert.AreEqual(400, result.Status);
        Assert.AreEqual("The request could not be completed.", result.Error);
    }

    [TestMethod]
    public async Task TripsAreUnwrappedFromTheApiEnvelope()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"trips\":[{\"id\":\"synthetic\",\"title\":\"Synthetic\",\"role\":\"viewer\"}]}", Encoding.UTF8, "application/json") });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.TripsAsync();
        Assert.AreEqual("Synthetic", result.Value!.Single().Name);
        Assert.AreEqual("viewer", result.Value!.Single().Role);
    }

    [TestMethod]
    public async Task Dietary_transfer_contract_is_read_only_and_never_cached()
    {
        var requests = new List<(string Path, string Method)>();
        var js = new PrivateRuntime();
        var response = HttpStatusCode.OK;
        var tripStatus = HttpStatusCode.OK;
        var handler = new StubHandler((request, _) =>
        {
            requests.Add((request.RequestUri!.AbsolutePath, request.Method.Method));
            var body = """{"tripId":"trip","dietaryRequirement":"vegetarian","suitableOptions":["Synthetic option"],"dietaryStatus":"suggested","dietaryEligibility":"unverified","dietarySourceReference":"SG-TEST:dietary","dietaryCheckedAt":"2026-12-21T00:00:00Z","dietaryExpiresAt":"2026-12-21T00:01:00Z","transferStatus":"unverified","transferBuffers":[{"id":"leg","key":"transfer","title":"Synthetic transfer","sourceReference":"SG-TEST:hotel","bufferMinutes":30,"requiredBufferMinutes":90,"bufferStatus":"unverified","evidenceStatus":"conflicted","verificationStatus":"unverified","bookingConfirmed":false,"stale":true,"expiresAt":"2026-12-21T00:01:00Z"}]}""";
            return new HttpResponseMessage(request.RequestUri.AbsolutePath.EndsWith("/readiness", StringComparison.Ordinal) ? response : tripStatus)
                { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var data = await api.ReadinessAsync("id with space");
        Assert.IsTrue(data.IsSuccess);
        Assert.AreEqual("suggested", data.Value!.DietaryStatus);
        Assert.AreEqual("unverified", data.Value.DietaryEligibility);
        Assert.AreEqual("SG-TEST:dietary", data.Value.DietarySourceReference);
        Assert.AreEqual("2026-12-21T00:01:00Z", data.Value.DietaryExpiresAt);
        var transfer = data.Value.TransferBuffers!.Single();
        Assert.AreEqual("conflicted", transfer.EvidenceStatus);
        Assert.IsFalse(transfer.BookingConfirmed);
        Assert.IsTrue(transfer.Stale);
        Assert.AreEqual("2026-12-21T00:01:00Z", transfer.ExpiresAt);
        CollectionAssert.AreEqual(new[] { ("/api/v1/trips/id%20with%20space/readiness", "GET") }, requests);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier is "Travel.saveItinerary" or "Travel.enqueue" or "Travel.forgetTrip" or "Travel.clearPrivate"));
        response = HttpStatusCode.NotFound;
        var endpointOnly = await api.ReadinessAsync("missing");
        Assert.AreEqual(404, endpointOnly.Status);
        Assert.IsNull(endpointOnly.AccessStatus);
        Assert.IsTrue(endpointOnly.AccessVerified);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        tripStatus = HttpStatusCode.NotFound;
        var denied = await api.ReadinessAsync("missing");
        Assert.AreEqual(404, denied.Status);
        Assert.AreEqual(404, denied.AccessStatus);
        Assert.IsFalse(denied.AccessVerified);
        Assert.AreEqual("missing", js.Calls.Single(call => call.Identifier == "Travel.forgetTrip").Arguments[0]);
        tripStatus = HttpStatusCode.Unauthorized;
        var deniedSession = await api.ReadinessAsync("denied-session");
        Assert.AreEqual(404, deniedSession.Status);
        Assert.AreEqual(401, deniedSession.AccessStatus);
        Assert.IsFalse(deniedSession.AccessVerified);
        Assert.IsTrue(js.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        response = HttpStatusCode.Unauthorized;
        var revoked = await api.ReadinessAsync("revoked");
        Assert.AreEqual(401, revoked.Status);
        Assert.AreEqual(401, revoked.AccessStatus);
        Assert.AreEqual(2, js.Calls.Count(call => call.Identifier == "Travel.clearPrivate"));
        response = HttpStatusCode.Forbidden;
        var forbidden = await api.ReadinessAsync("forbidden");
        Assert.AreEqual(403, forbidden.Status);
        Assert.AreEqual(403, forbidden.AccessStatus);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier is "Travel.saveItinerary" or "Travel.enqueue"));
    }

    [TestMethod]
    [DataRow(404, 200, null)]
    [DataRow(404, 403, null)]
    [DataRow(404, 503, null)]
    [DataRow(404, 401, 401)]
    [DataRow(404, 404, 404)]
    [DataRow(401, 200, 401)]
    [DataRow(403, 200, 403)]
    [DataRow(503, 200, null)]
    public async Task Dietary_transfer_readiness_distinguishes_endpoint_failure_from_trip_access(int readinessStatus, int tripStatus, int? expectedAccess)
    {
        var requests = new List<string>();
        var accessDenied = new List<(string Trip, int Status)>();
        var status = readinessStatus;
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            var readiness = path.EndsWith("/readiness", StringComparison.Ordinal);
            var responseStatus = readiness ? status : tripStatus;
            var body = readiness && responseStatus == 200 ? """{"tripId":"trip","dietaryRequirement":"Synthetic option"}""" : "{}";
            return new HttpResponseMessage((HttpStatusCode)responseStatus) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (trip, access) =>
            {
                accessDenied.Add((trip, access));
                return Task.CompletedTask;
            });
            return root;
        });

        await renderer.Dispatcher.InvokeAsync(() =>
        {
            const string accessMessage = "Dietary and transfer options are unavailable for this session. Check your trip access and sign in again if needed.";
            const string errorMessage = "Dietary and transfer options could not be loaded. Try again.";
            const string unchangedMessage = "Dietary and transfer options are unavailable for this session. Your trip access is unchanged; try again.";
            const string unverifiedMessage = "Dietary and transfer options are unavailable, and trip access could not be verified. Try again.";
            const string retry = "Retry dietary and transfer options";
            Assert.AreEqual(expectedAccess is not null, renderer.HasText(page, accessMessage));
            Assert.AreEqual(readinessStatus != 404 && expectedAccess is null, renderer.HasText(page, errorMessage));
            Assert.AreEqual(readinessStatus == 404 && tripStatus == 200, renderer.HasText(page, unchangedMessage));
            Assert.AreEqual(readinessStatus == 404 && tripStatus is 403 or 503, renderer.HasText(page, unverifiedMessage));
            Assert.AreEqual(expectedAccess is null, renderer.HasText(page, retry));
            if (expectedAccess is { } access) CollectionAssert.AreEqual(new[] { ("trip", access) }, accessDenied);
            else Assert.AreEqual(0, accessDenied.Count);
        });
        var expectedPaths = readinessStatus == 404 ? new[] { "/api/v1/trips/trip/readiness", "/api/v1/trips/trip" } : new[] { "/api/v1/trips/trip/readiness" };
        CollectionAssert.AreEqual(expectedPaths, requests);

        if (expectedAccess is null)
        {
            status = 200;
            await renderer.Dispatcher.InvokeAsync(() => renderer.Retry(page));
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                Assert.IsTrue(renderer.HasText(page, "Synthetic option"));
                Assert.IsFalse(renderer.HasText(page, "Dietary and transfer options could not be loaded. Try again."));
                Assert.IsFalse(renderer.HasText(page, "Retry dietary and transfer options"));
                Assert.AreEqual(0, accessDenied.Count);
            });
            Assert.AreEqual(expectedPaths.Length + 1, requests.Count);
            Assert.AreEqual("/api/v1/trips/trip/readiness", requests[^1]);
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(403)]
    [DataRow(503)]
    public async Task Readiness_endpoint_404_does_not_verify_failed_trip_access(int access)
    {
        var js = new PrivateRuntime();
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/readiness")) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (access == 0) throw new HttpRequestException("synthetic network failure");
            return new HttpResponseMessage((HttpStatusCode)access);
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var result = await api.ReadinessAsync("trip");
        Assert.AreEqual(404, result.Status);
        Assert.IsNull(result.AccessStatus);
        Assert.IsFalse(result.AccessVerified);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Readiness_invalidation_cancels_pending_work_and_does_not_clear_new_session_data()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var js = new PrivateRuntime();
        var handler = new AsyncStubHandler((request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/readiness") && ++requests == 1)
                return pending.Task;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tripId":"trip"}""", Encoding.UTF8, "application/json") });
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var first = api.ReadinessAsync("trip");
        api.InvalidateReadiness();
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert.AreEqual(0, (await first).Status);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.IsTrue((await api.ReadinessAsync("trip")).IsSuccess);
    }

    [TestMethod]
    public async Task Dietary_transfer_refresh_keeps_deadline_and_clears_confirmation_while_pending()
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var handler = new AsyncStubHandler((_, _) =>
        {
            if (Interlocked.Increment(ref requests) == 1) return Task.FromResult(JsonResponse(ConfirmedReadiness()));
            return release.Task;
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        var deadline = renderer.Deadline(page);
        Assert.IsFalse(deadline.IsCancellationRequested);
        var refreshing = renderer.Invoke(page, "Refresh");
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref requests) >= 2, TimeSpan.FromSeconds(5)));
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            StringAssert.Contains(renderer.Text(page), "Booking: confirmed.");
            Assert.IsFalse(deadline.IsCancellationRequested);
        });
        var expiring = renderer.Invoke(page, "Expire", TimeSpan.Zero, deadline.Token);
        var cleared = false;
        for (var attempt = 0; attempt < 50 && !cleared; attempt++)
        {
            await Task.Delay(20);
            cleared = await renderer.Dispatcher.InvokeAsync(() => !renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
        }
        Assert.IsTrue(cleared);
        await renderer.Dispatcher.InvokeAsync(() => Assert.IsTrue(renderer.HasText(page, "Loading dietary and transfer options…")));
        release.SetResult(JsonResponse("""{"tripId":"trip","suitableOptions":[],"dietaryStatus":"unverified","transferBuffers":[]}"""));
        await refreshing;
        await expiring;
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.IsFalse(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
            Assert.IsTrue(renderer.HasText(page, "No transfer buffer evidence is available."));
        });
    }

    [TestMethod]
    [DataRow(204, "")]
    [DataRow(200, "null")]
    [DataRow(200, "{")]
    public async Task Dietary_transfer_unreadable_refresh_clears_retained_confirmation(int status, string body)
    {
        var requests = 0;
        var handler = new StubHandler((_, _) => Interlocked.Increment(ref requests) == 1
            ? JsonResponse(ConfirmedReadiness())
            : new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        await renderer.Invoke(page, "Refresh");
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.IsFalse(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
            Assert.IsTrue(renderer.HasText(page, "Dietary and transfer options could not be loaded. Try again."));
            Assert.IsTrue(renderer.HasText(page, "Retry dietary and transfer options"));
        });
    }

    [TestMethod]
    public async Task Dietary_transfer_failed_refresh_keeps_unexpired_confirmation_and_offers_retry()
    {
        var requests = 0;
        var handler = new StubHandler((_, _) => Interlocked.Increment(ref requests) == 1
            ? JsonResponse(ConfirmedReadiness())
            : JsonResponse("""{"error":{"message":"Synthetic refresh failure"}}""", HttpStatusCode.ServiceUnavailable));
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        await renderer.Invoke(page, "Refresh");
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            StringAssert.Contains(renderer.Text(page), "Booking: confirmed.");
            Assert.IsTrue(renderer.HasText(page, "Dietary and transfer options could not be refreshed. Previously shown evidence has not expired; try again."));
            Assert.IsTrue(renderer.HasText(page, "Retry dietary and transfer options"));
            Assert.IsFalse(renderer.HasText(page, "Synthetic refresh failure"));
        });
    }

    [TestMethod]
    public async Task Dietary_transfer_retry_keeps_retained_confirmation_until_the_response_arrives()
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var handler = new AsyncStubHandler((_, _) =>
        {
            var count = Interlocked.Increment(ref requests);
            if (count == 1) return Task.FromResult(JsonResponse(ConfirmedReadiness()));
            if (count == 2) return Task.FromResult(JsonResponse("""{"error":{"message":"Synthetic refresh failure"}}""", HttpStatusCode.ServiceUnavailable));
            return release.Task;
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        await renderer.Invoke(page, "Refresh");
        var deadline = renderer.Deadline(page);
        var retrying = renderer.Dispatcher.InvokeAsync(() => renderer.Retry(page));
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref requests) >= 3, TimeSpan.FromSeconds(5)));
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            StringAssert.Contains(renderer.Text(page), "Booking: confirmed.");
            Assert.IsFalse(deadline.IsCancellationRequested);
        });
        release.SetResult(JsonResponse("""{"tripId":"trip","suitableOptions":[],"dietaryStatus":"unverified","transferBuffers":[]}"""));
        await retrying;
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.IsFalse(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
            Assert.IsTrue(renderer.HasText(page, "No transfer buffer evidence is available."));
        });
    }

    [TestMethod]
    public async Task Dietary_transfer_refresh_after_a_fired_deadline_clears_retained_confirmation()
    {
        var refresh = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reload = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var handler = new AsyncStubHandler((_, _) =>
        {
            var count = Interlocked.Increment(ref requests);
            if (count == 1) return Task.FromResult(JsonResponse(ConfirmedReadiness()));
            if (count == 2) return refresh.Task;
            return reload.Task;
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        var deadline = renderer.Deadline(page);
        Assert.IsNotNull(deadline);
        var refreshing = renderer.Invoke(page, "Refresh");
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref requests) >= 2, TimeSpan.FromSeconds(5)));
        var expiring = renderer.Invoke(page, "Expire", TimeSpan.Zero, deadline.Token);
        refresh.SetResult(JsonResponse(ConfirmedReadiness().Replace("2099-01-01T00:00:00Z", "2000-01-01T00:00:00Z", StringComparison.Ordinal)));
        await refreshing;
        await expiring;
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref requests) >= 3, TimeSpan.FromSeconds(5)));
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.IsFalse(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
            Assert.IsTrue(renderer.HasText(page, "Loading dietary and transfer options…"));
        });
        reload.SetResult(JsonResponse("""{"tripId":"trip","suitableOptions":[],"dietaryStatus":"unverified","transferBuffers":[]}"""));
        var replaced = false;
        for (var attempt = 0; attempt < 50 && !replaced; attempt++)
        {
            await Task.Delay(20);
            replaced = await renderer.Dispatcher.InvokeAsync(() => renderer.HasText(page, "No transfer buffer evidence is available."));
        }
        Assert.IsTrue(replaced);
        await renderer.Dispatcher.InvokeAsync(() => Assert.IsFalse(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Dietary_transfer_refresh_with_one_new_elapsed_deadline_keeps_the_future_transfer()
    {
        var requests = 0;
        var mixed = """
            {"tripId":"trip","dietaryStatus":"confirmed","dietaryExpiresAt":"2000-01-01T00:00:00Z","suitableOptions":["Expired option"],"transferStatus":"confirmed","transferBuffers":[{"id":"leg","key":"leg","title":"Synthetic transfer","status":"confirmed","evidenceStatus":"confirmed","verificationStatus":"confirmed","bufferStatus":"sufficient","bookingConfirmed":true,"expiresAt":"2099-01-01T00:00:00Z"}]}
            """;
        var handler = new AsyncStubHandler((_, _) =>
        {
            var count = Interlocked.Increment(ref requests);
            if (count == 1) return Task.FromResult(JsonResponse(ConfirmedReadiness()));
            return Task.FromResult(JsonResponse(mixed));
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        Assert.IsNotNull(renderer.Deadline(page));
        await renderer.Invoke(page, "Refresh");
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.AreEqual(2, Volatile.Read(ref requests));
            Assert.IsNotNull(renderer.Deadline(page));
            Assert.IsTrue(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
            Assert.IsFalse(renderer.HasText(page, "Expired option"));
            Assert.IsFalse(renderer.HasText(page, "Loading dietary and transfer options…"));
        });
    }

    [TestMethod]
    public async Task Dietary_transfer_initial_expired_response_hides_options_without_an_immediate_reload()
    {
        var requests = 0;
        var expired = """
            {"tripId":"trip","dietaryStatus":"confirmed","dietaryExpiresAt":"2000-01-01T00:00:00Z","suitableOptions":["Expired option"],"transferStatus":"confirmed","transferBuffers":[{"id":"leg","key":"leg","title":"Synthetic transfer","status":"confirmed","evidenceStatus":"confirmed","verificationStatus":"confirmed","bufferStatus":"sufficient","bookingConfirmed":true,"expiresAt":"2000-01-01T00:00:00Z"}]}
            """;
        var handler = new StubHandler((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return JsonResponse(expired);
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        await Task.Delay(100);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.AreEqual(1, Volatile.Read(ref requests));
            Assert.IsFalse(renderer.HasText(page, "Expired option"));
            Assert.IsFalse(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
            Assert.IsTrue(renderer.HasText(page, "No suitable dietary options are verified for this trip."));
            Assert.IsTrue(renderer.HasText(page, "Transfer source evidence is stale"));
            Assert.IsFalse(renderer.HasText(page, "Loading dietary and transfer options…"));
        });
    }

    [TestMethod]
    public async Task Dietary_transfer_initial_unconfirmed_expiry_is_marked_stale_without_reloading()
    {
        var requests = 0;
        var expired = """
            {"tripId":"trip","dietaryStatus":"unverified","suitableOptions":[],"transferStatus":"unverified","transferBuffers":[{"id":"leg","key":"leg","title":"Synthetic transfer","status":"unverified","evidenceStatus":"unverified","verificationStatus":"unverified","bufferStatus":"unverified","bookingConfirmed":false,"expiresAt":"2000-01-01T00:00:00Z"}]}
            """;
        var handler = new StubHandler((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return JsonResponse(expired);
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        await Task.Delay(100);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.AreEqual(1, Volatile.Read(ref requests));
            Assert.IsTrue(renderer.HasText(page, "Transfer source evidence is stale"));
            Assert.IsFalse(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Dietary_transfer_initial_staggered_expiry_schedules_the_future_deadline(bool dietaryExpired)
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var mixed = StaggeredReadiness(dietaryExpired);
        var handler = new AsyncStubHandler((_, _) =>
            Interlocked.Increment(ref requests) == 1 ? Task.FromResult(JsonResponse(mixed)) : release.Task);
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        var deadline = renderer.Deadline(page);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.AreEqual(1, Volatile.Read(ref requests));
            Assert.IsNotNull(deadline);
            Assert.IsFalse(deadline.IsCancellationRequested);
            Assert.AreEqual(!dietaryExpired, renderer.HasText(page, "Synthetic option"));
            Assert.AreEqual(dietaryExpired, renderer.HasText(page, "Dietary source evidence is stale"));
            Assert.AreEqual(dietaryExpired, renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
            Assert.AreEqual(!dietaryExpired, renderer.HasText(page, "Transfer source evidence is stale"));
        });
        var expiring = renderer.Invoke(page, "Expire", TimeSpan.Zero, deadline.Token);
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref requests) >= 2, TimeSpan.FromSeconds(5)));
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.IsTrue(renderer.HasText(page, "Loading dietary and transfer options…"));
            Assert.IsFalse(renderer.HasText(page, "Synthetic option"));
            Assert.IsFalse(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
        });
        release.SetResult(JsonResponse("""{"tripId":"trip","suitableOptions":[],"dietaryStatus":"unverified","transferBuffers":[]}"""));
        await expiring;
        await renderer.Dispatcher.InvokeAsync(() => Assert.IsTrue(renderer.HasText(page, "No transfer buffer evidence is available.")));
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task Dietary_transfer_poll_keeps_the_future_deadline_after_initial_expiry(bool dietaryExpired, bool refreshFails)
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var mixed = StaggeredReadiness(dietaryExpired);
        var handler = new AsyncStubHandler((_, _) =>
        {
            var count = Interlocked.Increment(ref requests);
            if (count == 1) return Task.FromResult(JsonResponse(mixed));
            if (count == 2) return Task.FromResult(refreshFails
                ? JsonResponse("""{"error":{"message":"Synthetic refresh failure"}}""", HttpStatusCode.ServiceUnavailable)
                : JsonResponse(mixed));
            return release.Task;
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        Assert.IsNotNull(renderer.Deadline(page));
        await renderer.Invoke(page, "Refresh");
        var deadline = renderer.Deadline(page);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.AreEqual(2, Volatile.Read(ref requests));
            Assert.IsNotNull(deadline);
            Assert.IsFalse(deadline.IsCancellationRequested);
            Assert.IsFalse(renderer.HasText(page, "Loading dietary and transfer options…"));
            Assert.AreEqual(!dietaryExpired, renderer.HasText(page, "Synthetic option"));
            Assert.AreEqual(dietaryExpired, renderer.HasText(page, "Dietary source evidence is stale"));
            Assert.IsTrue(renderer.HasText(page, "Synthetic transfer"));
            Assert.AreEqual(dietaryExpired, renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
            Assert.AreEqual(!dietaryExpired, renderer.HasText(page, "Transfer source evidence is stale"));
            Assert.AreEqual(refreshFails, renderer.HasText(page, "Dietary and transfer options could not be refreshed. Previously shown evidence has not expired; try again."));
        });
        var expiring = renderer.Invoke(page, "Expire", TimeSpan.Zero, deadline.Token);
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref requests) >= 3, TimeSpan.FromSeconds(5)));
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.IsTrue(renderer.HasText(page, "Loading dietary and transfer options…"));
            Assert.IsFalse(renderer.HasText(page, "Synthetic option"));
            Assert.IsFalse(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
        });
        release.SetResult(JsonResponse("""{"tripId":"trip","suitableOptions":[],"dietaryStatus":"unverified","transferBuffers":[]}"""));
        await expiring;
        await renderer.Dispatcher.InvokeAsync(() => Assert.IsTrue(renderer.HasText(page, "No transfer buffer evidence is available.")));
    }

    [TestMethod]
    public async Task Dietary_transfer_refresh_revalidates_when_watched_deadline_elapsed_before_its_callback()
    {
        var refresh = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reload = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var handler = new AsyncStubHandler((_, _) =>
        {
            var count = Interlocked.Increment(ref requests);
            if (count == 1) return Task.FromResult(JsonResponse(ConfirmedReadiness()));
            if (count == 2) return refresh.Task;
            return reload.Task;
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        await using var services = new ServiceCollection().AddLogging().AddSingleton(api).BuildServiceProvider();
        await using var renderer = new ReadinessRenderer(services);
        var page = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.Mount();
            await renderer.Render(root, (_, _) => Task.CompletedTask);
            return root;
        });
        var deadline = renderer.Deadline(page);
        var refreshing = renderer.Invoke(page, "Refresh");
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref requests) >= 2, TimeSpan.FromSeconds(5)));
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.IsNotNull(deadline);
            Assert.IsFalse(deadline.IsCancellationRequested);
            Assert.IsFalse(renderer.DeadlineFired(page));
            Assert.IsTrue(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
            renderer.ElapseWatchedDeadline(page);
        });
        refresh.SetResult(JsonResponse(StaggeredReadiness(true)));
        await refreshing;
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref requests) >= 3, TimeSpan.FromSeconds(5)));
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.IsFalse(renderer.DeadlineFired(page));
            Assert.IsTrue(renderer.HasText(page, "Loading dietary and transfer options…"));
            Assert.IsFalse(renderer.Text(page).Contains("Booking: confirmed.", StringComparison.Ordinal));
            Assert.IsFalse(renderer.HasText(page, "Synthetic transfer"));
        });
        reload.SetResult(JsonResponse("""{"tripId":"trip","suitableOptions":[],"dietaryStatus":"unverified","transferBuffers":[]}"""));
        var replaced = false;
        for (var attempt = 0; attempt < 50 && !replaced; attempt++)
        {
            await Task.Delay(20);
            replaced = await renderer.Dispatcher.InvokeAsync(() => renderer.HasText(page, "No transfer buffer evidence is available."));
        }
        Assert.IsTrue(replaced);
    }

    private static string StaggeredReadiness(bool dietaryExpired)
    {
        const string past = "2000-01-01T00:00:00Z";
        const string future = "2099-01-01T00:00:00Z";
        return ConfirmedReadiness()
            .Replace("\"dietaryStatus\":\"confirmed\"", $"\"dietaryStatus\":\"confirmed\",\"dietaryExpiresAt\":\"{(dietaryExpired ? past : future)}\"", StringComparison.Ordinal)
            .Replace($"\"expiresAt\":\"{future}\"", $"\"expiresAt\":\"{(dietaryExpired ? future : past)}\"", StringComparison.Ordinal);
    }

    private static string ConfirmedReadiness() => """
        {"tripId":"trip","dietaryStatus":"confirmed","dietaryEvidenceStatus":"confirmed","suitableOptions":["Synthetic option"],"transferStatus":"confirmed","transferBuffers":[{"id":"leg","key":"leg","title":"Synthetic transfer","status":"confirmed","evidenceStatus":"confirmed","verificationStatus":"confirmed","bufferStatus":"sufficient","bookingConfirmed":true,"expiresAt":"2099-01-01T00:00:00Z"}]}
        """;

    [TestMethod]
    public async Task Readiness_and_document_contracts_preserve_evidence_and_encode_protected_links()
    {
        var requests = new List<string>();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            var body = path.EndsWith("/readiness") ? """
                {"tripId":"trip id","entryStatus":"confirmed","entryEligibility":"unverified","sourceId":"source","sourceStatus":"suggested","sourceUrl":"https://www.ica.gov.sg/","checkedAt":"2026-12-21T00:00:00Z"}
                """ : """
                {"documents":[{"id":"document","key":"key with space","title":"Synthetic document","status":"confirmed","sourceStatus":"unverified","sourceUrl":"https://www.ica.gov.sg/","sourceCheckedAt":"2026-12-21T00:00:00Z","contentAvailable":true}]}
                """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var readiness = await api.ReadinessAsync("trip id");
        var documents = await api.DocumentsAsync("trip id");
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip%20id/readiness", "/api/v1/trips/trip%20id/documents" }, requests);
        Assert.AreEqual("confirmed", readiness.Value!.EntryStatus);
        Assert.AreEqual("unverified", readiness.Value.EntryEligibility);
        Assert.AreEqual("suggested", readiness.Value.SourceStatus);
        Assert.AreEqual("https://travel.test/api/v1/trips/trip%20id/documents/key%20with%20space", api.DocumentUrl("trip id", "key with space"));
        var document = documents.Value!.Single();
        Assert.AreEqual("unverified", ReadinessEvidence.DocumentStatus(document));
        Assert.AreEqual("2026-12-21T00:00:00Z", document.SourceCheckedAt);
        Assert.IsTrue(document.ContentAvailable);
        Assert.AreEqual("https://www.ica.gov.sg/", ReadinessEvidence.SafeSourceUrl(document.SourceUrl));
        Assert.IsNull(ReadinessEvidence.SafeSourceUrl("javascript:alert(1)"));
        Assert.IsNull(ReadinessEvidence.SafeSourceUrl("http://www.ica.gov.sg/"));
        Assert.IsNull(ReadinessEvidence.SafeSourceUrl("https://user@www.ica.gov.sg/"));
        Assert.IsFalse(ReadinessEvidence.Official("synthetic-confirmation"));
        Assert.IsTrue(ReadinessEvidence.Official("synthetic-official-link"));
        Assert.AreEqual("confirmed", ReadinessEvidence.DocumentStatus(document with { SourceStatus = "confirmed" }));
        Assert.AreEqual("stale", ReadinessEvidence.DocumentStatus(document with { SourceStatus = "stale" }));
        Assert.AreEqual("conflicted", ReadinessEvidence.DocumentStatus(document with { Status = "conflicted" }));
        Assert.AreEqual("Optional", ReadinessEvidence.Label("optional"));
        Assert.AreEqual("Unverified", ReadinessEvidence.Label(null));
    }

    [TestMethod]
    public void Readiness_expiry_downgrades_confirmed_evidence_and_normalizes_both_records()
    {
        var past = "2000-01-01T00:00:00Z";
        var future = "2999-01-01T00:00:00Z";
        var readiness = new TripReadiness("trip", "synthetic", "confirmed", "confirmed", "source", "reference", null, "confirmed", null);
        var document = new TravelDocument("id", "key", "Synthetic", null, "confirmed", "source", "reference", "confirmed", null);
        Assert.AreEqual("stale", ReadinessEvidence.Freshness("confirmed", past));
        Assert.AreEqual("confirmed", ReadinessEvidence.Freshness("confirmed", future));
        Assert.AreEqual("confirmed", ReadinessEvidence.Freshness("confirmed", null));
        Assert.AreEqual("confirmed", ReadinessEvidence.Freshness("confirmed", "invalid"));
        Assert.AreEqual("unverified", ReadinessEvidence.Freshness(null, past));
        Assert.AreEqual("suggested", ReadinessEvidence.Freshness("suggested", past));
        Assert.AreEqual("conflicted", ReadinessEvidence.Freshness("conflicted", past));
        Assert.AreEqual("confirmed", ReadinessEvidence.EntryEligibility(readiness with { SourceExpiresAt = future }));
        Assert.AreEqual("unverified", ReadinessEvidence.EntryEligibility(readiness with { SourceExpiresAt = past }));
        Assert.AreEqual("unverified", ReadinessEvidence.EntryEligibility(readiness with { SourceStatus = "unverified" }));
        Assert.AreEqual("unverified", ReadinessEvidence.EntryEligibility(readiness with { EntryEligibility = "unverified" }));
        Assert.AreEqual("unverified", ReadinessEvidence.EntryEligibility(readiness with { SourceStatus = "stale" }));
        var expired = ReadinessEvidence.Normalize(readiness with { SourceExpiresAt = past });
        Assert.AreEqual("stale", expired.SourceStatus);
        Assert.AreEqual("unverified", expired.EntryEligibility);
        Assert.AreEqual("confirmed", ReadinessEvidence.Normalize(readiness with { SourceExpiresAt = future }).EntryEligibility);
        Assert.AreEqual("confirmed", ReadinessEvidence.Normalize(readiness with { SourceExpiresAt = "invalid" }).SourceStatus);
        Assert.AreEqual("stale", ReadinessEvidence.Normalize(document with { SourceExpiresAt = past }).SourceStatus);
        Assert.AreEqual("stale", ReadinessEvidence.DocumentStatus(document with { SourceExpiresAt = past }));
        Assert.AreEqual("confirmed", ReadinessEvidence.DocumentStatus(document with { SourceExpiresAt = future }));
        Assert.AreEqual("confirmed", ReadinessEvidence.Normalize(document with { SourceExpiresAt = "invalid" }).SourceStatus);
        Assert.AreEqual("unverified", ReadinessEvidence.Normalize(document with { SourceStatus = null }).SourceStatus);
        Assert.AreEqual("optional", ReadinessEvidence.DocumentStatus(document with { Status = "optional", SourceExpiresAt = past }));
    }

    [TestMethod]
    public void Official_link_labels_require_matching_provenance_not_source_type_alone()
    {
        const string url = "https://www.ica.gov.sg/enter-transit-depart/entering-singapore";
        var official = new OfficialLink(url, "unverified", false, "official-domain");
        Assert.IsTrue(ReadinessEvidence.Official(official, url));
        Assert.IsFalse(ReadinessEvidence.Official(official, "https://www.ica.gov.sg.example.test/path"));
        Assert.IsFalse(ReadinessEvidence.Official(new(url, "unverified", false, "unverified"), url));
        Assert.IsFalse(ReadinessEvidence.Official(null, url));
    }

    [TestMethod]
    public async Task Documents_failure_does_not_recheck_trip_access()
    {
        var paths = new List<string>();
        var handler = new StubHandler((request, _) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.DocumentsAsync("trip");
        Assert.AreEqual(503, result.Status);
        Assert.IsNull(result.Value);
        Assert.IsNull(result.AccessStatus);
        Assert.IsFalse(result.AccessVerified);
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/documents" }, paths);
    }

    [TestMethod]
    public async Task Documents_endpoint_404_does_not_verify_failed_trip_access()
    {
        var js = new PrivateRuntime();
        var handler = new StubHandler((request, _) => new HttpResponseMessage(
            request.RequestUri!.AbsolutePath.EndsWith("/documents", StringComparison.Ordinal) ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable));
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var result = await api.DocumentsAsync("trip");
        Assert.AreEqual(404, result.Status);
        Assert.IsNull(result.AccessStatus);
        Assert.IsFalse(result.AccessVerified);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Documents_response_after_account_switch_does_not_clear_the_new_session()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var documents = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = 0;
        var js = new PrivateRuntime();
        var handler = new AsyncStubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session")
            {
                var user = Interlocked.Increment(ref sessions) == 1 ? "first-user" : "second-user";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"userId":"{{user}}","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json")
                });
            }
            if (path.EndsWith("/documents", StringComparison.Ordinal))
            {
                started.TrySetResult();
                return documents.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        Assert.AreEqual("first-user", (await api.SessionAsync()).Value!.UserId);
        var pending = api.DocumentsAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("second-user", (await api.SessionAsync()).Value!.UserId);
        var calls = js.Calls.Count;
        documents.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, result.Status);
        Assert.IsNull(result.AccessStatus);
        Assert.IsFalse(js.Calls.Skip(calls).Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Documents_endpoint_404_preserves_verified_trip_access()
    {
        var js = new PrivateRuntime();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var status = path.EndsWith("/documents", StringComparison.Ordinal) ? HttpStatusCode.NotFound : HttpStatusCode.OK;
            var body = path.EndsWith("/trips/trip", StringComparison.Ordinal) ? """{"id":"trip","title":"Synthetic trip","revision":1,"role":"viewer"}""" : "{}";
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var result = await api.DocumentsAsync("trip");
        Assert.AreEqual(404, result.Status);
        Assert.IsNull(result.AccessStatus);
        Assert.IsTrue(result.AccessVerified);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(403, false)]
    [DataRow(404, true)]
    public async Task Documents_denial_forgets_the_trip_without_clearing_the_session(int documentsStatus, bool recheckForbidden)
    {
        var js = new PrivateRuntime();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var status = path.EndsWith("/documents", StringComparison.Ordinal) ? (HttpStatusCode)documentsStatus :
                recheckForbidden ? HttpStatusCode.Forbidden : HttpStatusCode.OK;
            return new HttpResponseMessage(status);
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var result = await api.DocumentsAsync("trip");
        Assert.AreEqual(documentsStatus, result.Status);
        Assert.AreEqual(403, result.AccessStatus);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        CollectionAssert.AreEqual(new[] { "trip" }, js.Calls.Where(call => call.Identifier == "Travel.forgetTrip")
            .Select(call => (string)call.Arguments[0]!).ToArray());
    }

    [TestMethod]
    public async Task Documents_current_403_is_immediate_without_waiting_for_parent_lookup()
    {
        var runtime = new PrivateRuntime();
        var requests = new List<string>();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var result = await api.DocumentsAsync("trip").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(403, result.AccessStatus);
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/documents" }, requests);
        Assert.IsTrue(runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    [DataRow(404)]
    public async Task Documents_delayed_parent_denial_after_account_switch_does_not_clear_the_new_session(int parentStatus)
    {
        var parentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parent = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = 0;
        var js = new PrivateRuntime
        {
            CachedItinerary = new("trip", [new("Synthetic entry", "activity", "unverified", "2027-04-02", 1)])
        };
        var handler = new AsyncStubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session")
            {
                var user = Interlocked.Increment(ref sessions) == 1 ? "first-user" : "second-user";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"userId":"{{user}}","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json")
                });
            }
            if (path.EndsWith("/documents", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (path == "/api/v1/trips/trip")
            {
                parentStarted.TrySetResult();
                return parent.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        Assert.AreEqual("first-user", (await api.SessionAsync()).Value!.UserId);
        var pending = api.DocumentsAsync("trip");
        await parentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("second-user", (await api.SessionAsync()).Value!.UserId);
        var callsBeforeDenial = js.Calls.Count;
        parent.SetResult(new HttpResponseMessage((HttpStatusCode)parentStatus));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, result.Status);
        Assert.IsNull(result.AccessStatus);
        Assert.IsFalse(js.Calls.Skip(callsBeforeDenial).Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
        Assert.IsNotNull(js.CachedItinerary);
    }

    [TestMethod]
    public async Task Readiness_and_documents_clear_only_revoked_or_inaccessible_trip_data()
    {
        var status = HttpStatusCode.Unauthorized;
        var js = new PrivateRuntime();
        var handler = new StubHandler((_, _) => new HttpResponseMessage(status));
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        Assert.AreEqual(401, (await api.ReadinessAsync("first")).Status);
        Assert.AreEqual(401, (await api.DocumentsAsync("first")).Status);
        Assert.AreEqual(2, js.Calls.Count(call => call.Identifier == "Travel.clearPrivate"));
        js.Calls.Clear();
        status = HttpStatusCode.NotFound;
        Assert.AreEqual(404, (await api.ReadinessAsync("second")).Status);
        Assert.AreEqual(404, (await api.DocumentsAsync("third")).Status);
        CollectionAssert.AreEqual(new[] { "second", "third" }, js.Calls.Where(call => call.Identifier == "Travel.forgetTrip")
            .Select(call => (string)call.Arguments[0]!).ToArray());
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task McpGrantAndRevocationUseAuthenticatedVersionedRoutes()
    {
        var requests = new List<(string Path, string? Csrf)>();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, request.Headers.TryGetValues("X-Travel-CSRF", out var csrf) ? csrf.Single() : null));
            var body = path == "/api/v1/auth/session" ? """{"userId":"synthetic","csrfToken":"synthetic-csrf"}"""
                : path == "/api/v1/mcp/authorizations" ? """{"id":"grant","token":"synthetic-token","tripId":"trip","scope":"read"}"""
                : """{"id":"grant","revoked":true}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5080/") });
        Assert.AreEqual("http://localhost:5080/mcp", api.McpEndpoint);
        var granted = await api.GrantMcpAsync("trip", "read");
        Assert.AreEqual("synthetic-token", granted.Value!.Token);
        var revoked = await api.RevokeMcpAsync("grant");
        Assert.IsTrue(revoked.Value!.Revoked);
        CollectionAssert.AreEqual(new[] { "/api/v1/auth/session", "/api/v1/mcp/authorizations", "/api/v1/mcp/authorizations/grant" },
            requests.Select(item => item.Path).ToArray());
        Assert.AreEqual("synthetic-csrf", requests[1].Csrf);
        Assert.AreEqual("synthetic-csrf", requests[2].Csrf);
    }

    [TestMethod]
    public async Task OidcCompletionUsesTheAuthenticatedCsrfProtectedSameOriginRoute()
    {
        var requests = new List<(string Path, string Method, string? Csrf)>();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            requests.Add((path, request.Method.Method, request.Headers.TryGetValues("X-Travel-CSRF", out var csrf) ? csrf.Single() : null));
            var body = path == "/api/v1/auth/session" ? """{"userId":"synthetic","csrfToken":"synthetic-csrf"}""" : """{"outcome":"linked"}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.CompleteOidcAsync("google", "synthetic-flow");
        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("linked", result.Value!.Outcome);
        CollectionAssert.AreEqual(new[] { ("/api/v1/auth/session", "GET", (string?)null), ("/api/v1/auth/oidc/complete/google?flow=synthetic-flow", "POST", "synthetic-csrf") }, requests);
    }

    [TestMethod]
    public async Task OidcCompletionPreservesConflictOutcomeOnHttp409()
    {
        var handler = new StubHandler((request, _) => request.RequestUri!.AbsolutePath == "/api/v1/auth/session" ?
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"userId":"synthetic","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json") } :
            new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("""{"outcome":"conflict"}""", Encoding.UTF8, "application/json") });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await api.CompleteOidcAsync("google", "synthetic-flow");
        Assert.AreEqual(409, result.Status);
        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("conflict", result.Value!.Outcome);
    }

    [TestMethod]
    public void McpEndpointAdvertisesTheAzureManagedApiRoute()
    {
        foreach (var origin in new[] { "https://travel.jamula.net", "https://app.5.azurestaticapps.net", "https://app-preview.centralus.5.azurestaticapps.net" })
        {
            var api = new TravelApi(new HttpClient { BaseAddress = new Uri(origin + "/help?old=1#old") });
            Assert.AreEqual(origin + "/api/mcp", api.McpEndpoint);
        }
        var legacy = new TravelApi(new HttpClient { BaseAddress = new Uri("https://travel.jamula.com/") });
        Assert.AreEqual("https://travel.jamula.com/mcp", legacy.McpEndpoint);
    }

    [TestMethod]
    public async Task TripCreationUsesAnExplicitSessionRequestBeforeMutation()
    {
        var requests = new List<(string Path, string Method, string? Csrf)>();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, request.Method.Method, request.Headers.TryGetValues("X-Travel-CSRF", out var csrf) ? csrf.Single() : null));
            var body = path == "/api/v1/auth/session" ? """{"userId":"synthetic","csrfToken":"synthetic-csrf"}"""
                : """{"id":"trip","slug":"new","title":"New","revision":1,"role":"owner","state":"unscheduled"}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var client = new TemplateApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        var result = await client.CreateTripAsync(new { title = "New", slug = "new" });
        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(new[] { ("/api/v1/auth/session", "GET", (string?)null), ("/api/v1/trips", "POST", "synthetic-csrf") }, requests);
    }

    [TestMethod]
    public async Task DashboardLifecycleUsesTheDisplayedRevisionForArchiveAndRestore()
    {
        var requests = new List<(string Path, string? Csrf, long Revision)>();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var csrf = request.Headers.TryGetValues("X-Travel-CSRF", out var value) ? value.Single() : null;
            var body = path == "/api/v1/auth/session" ? """{"userId":"synthetic","csrfToken":"synthetic-csrf"}"""
                : """{"id":"trip","slug":"synthetic","title":"Synthetic","revision":8,"role":"owner","state":"archived"}""";
            if (path != "/api/v1/auth/session")
            {
                var payload = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                requests.Add((path, csrf, payload.RootElement.GetProperty("revision").GetInt64()));
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var client = new TemplateApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") });
        Assert.IsTrue((await client.LifecycleAsync("trip", true, 7)).IsSuccess);
        Assert.IsTrue((await client.LifecycleAsync("trip", false, 8)).IsSuccess);
        CollectionAssert.AreEqual(new[] { ("/api/v1/trips/trip/archive", "synthetic-csrf", 7L),
            ("/api/v1/trips/trip/restore", "synthetic-csrf", 8L) }, requests);
    }

    [TestMethod]
    public async Task Revoked_sessions_clear_all_private_data_but_missing_trips_clear_only_their_data()
    {
        var status = HttpStatusCode.Unauthorized;
        var js = new PrivateRuntime();
        var handler = new StubHandler((_, _) => new HttpResponseMessage(status));
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        Assert.AreEqual(401, (await api.HistoryAsync("first")).Status);
        Assert.AreEqual(401, (await api.ConflictsAsync("first")).Status);
        Assert.AreEqual(401, (await api.MessagesAsync("first")).Status);
        Assert.AreEqual(401, (await api.ItineraryAsync("first")).Status);
        CollectionAssert.AreEqual(Enumerable.Repeat("Travel.clearPrivate", 4).ToArray(), js.Calls.Select(call => call.Identifier).Where(identifier => identifier == "Travel.clearPrivate").ToArray());
        js.Calls.Clear();
        status = HttpStatusCode.NotFound;
        Assert.AreEqual(404, (await api.TripAsync("first")).Status);
        Assert.AreEqual(404, (await api.HistoryAsync("second")).Status);
        Assert.AreEqual(404, (await api.ConflictsAsync("third")).Status);
        Assert.AreEqual(404, (await api.ItineraryAsync("fourth")).Status);
        CollectionAssert.AreEqual(new[] { "first", "second", "third", "fourth" }, js.Calls.Where(call => call.Identifier == "Travel.forgetTrip")
            .Select(call => (string)call.Arguments[0]!).ToArray());
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Offline_replay_distinguishes_revocation_removal_downgrade_conflict_and_network_failure()
    {
        foreach (var status in new[] { 401, 404, 403, 409, 503, 0 })
        {
            var js = new PrivateRuntime();
            js.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "synthetic" }), false)];
            var handler = new StubHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"userId":"user","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json") };
                if (status == 0) throw new HttpRequestException("offline");
                return new HttpResponseMessage((HttpStatusCode)status);
            });
            var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
            Assert.AreEqual(status, await api.ReplayAsync("user", "trip"), status.ToString());
            var cleanup = js.Calls.Where(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip" or "Travel.clearQueue" or "Travel.markConflict").ToArray();
            if (status == 401) CollectionAssert.AreEqual(new[] { "Travel.clearPrivate" }, cleanup.Select(call => call.Identifier).ToArray());
            if (status == 404) CollectionAssert.AreEqual(new[] { "Travel.forgetTrip" }, cleanup.Select(call => call.Identifier).ToArray());
            if (status == 403) CollectionAssert.AreEqual(new[] { "Travel.clearQueue" }, cleanup.Select(call => call.Identifier).ToArray());
            if (status == 409) CollectionAssert.AreEqual(new[] { "Travel.markConflict" }, cleanup.Select(call => call.Identifier).ToArray());
            if (status is 503 or 0) Assert.AreEqual(0, cleanup.Length);
            Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.dequeue"));
        }
    }

    [TestMethod]
    public async Task Superseded_session_401_is_stale_and_does_not_clear_private_state()
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/v1/auth/session")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            if (Interlocked.Increment(ref sessions) == 1)
            {
                started.TrySetResult();
                return release.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"userId":"user","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json")
            });
        });
        var js = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var older = api.SessionAsync(false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(200, (await api.SessionAsync(false)).Status);
        release.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"error":{"code":"unauthorized","message":"A valid session is required."}}""", Encoding.UTF8, "application/json")
        });
        var stale = await older.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(401, stale.Status);
        Assert.AreEqual("stale", stale.Code);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Trip_cleanup_waiting_for_authorization_does_not_purge_a_newer_reconnect()
    {
        var js = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK))) { BaseAddress = new Uri("https://travel.test/") }, js);
        var gate = (SemaphoreSlim)typeof(TravelApi).GetField("authorizationGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(api)!;
        await gate.WaitAsync();
        var cleanup = api.ForgetTripAsync("trip");
        var reconnect = api.BeginReconnect("trip");
        gate.Release();
        await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Trip_cleanup_fences_storage_for_an_active_reconnect()
    {
        var js = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK))) { BaseAddress = new Uri("https://travel.test/") }, js);
        var reconnect = api.BeginReconnect("trip");
        var cleanup = api.ForgetTripAsync("trip");
        Assert.IsFalse(cleanup.IsCompleted);
        typeof(TravelApi).GetMethod("ReleaseReconnect", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(api, ["trip"]);
        Assert.IsTrue(await cleanup.WaitAsync(TimeSpan.FromSeconds(5)));
        var call = js.Calls.Single(call => call.Identifier == "Travel.forgetTrip");
        Assert.AreEqual(reconnect, call.Arguments[1]);
        api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Trip_cleanup_rejects_an_obsolete_readiness_lifetime_and_reports_storage_failure()
    {
        var runtime = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK))) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        Assert.IsFalse(await api.ForgetTripAsync("trip", current: () => false));
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        runtime.ForgetSucceeds = false;
        Assert.IsFalse(await api.ForgetTripAsync("trip"));
        Assert.AreEqual(0L, runtime.Calls.Single(call => call.Identifier == "Travel.forgetTrip").Arguments[1]);
    }

    [TestMethod]
    public async Task Offline_replay_stops_before_a_mutation_when_the_reconnect_is_no_longer_current()
    {
        var js = new PrivateRuntime();
        js.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "synthetic" }), false)];
        var mutations = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"userId":"user","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json") };
            mutations++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var current = true;
        Assert.AreEqual(0, await api.ReplayAsync("user", "trip", current: () =>
        {
            if (js.Calls.Any(call => call.Identifier == "Travel.queue")) current = false;
            return current;
        }));
        Assert.AreEqual(0, mutations);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier is "Travel.dequeue" or "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Session_401_waiting_on_authorization_is_stale_after_a_newer_probe()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = 0;
        var js = new PrivateRuntime
        {
            Pause = identifier =>
            {
                if (identifier != "Travel.forgetTrip") return Task.CompletedTask;
                held.TrySetResult();
                return release.Task;
            }
        };
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/v1/auth/session")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            var first = Interlocked.Increment(ref sessions) == 1;
            return new HttpResponseMessage(first ? HttpStatusCode.Unauthorized : HttpStatusCode.OK)
            {
                Content = new StringContent(first
                    ? """{"error":{"code":"unauthorized","message":"A valid session is required."}}"""
                    : """{"userId":"user","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json")
            };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var forget = api.ForgetTripAsync("trip");
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var older = api.SessionAsync(false);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref sessions) < 1 && DateTime.UtcNow < until) await Task.Yield();
        for (var i = 0; i < 30 && !older.IsCompleted; i++) await Task.Yield();
        Assert.IsFalse(older.IsCompleted);
        var newer = api.SessionAsync(false);
        release.SetResult();
        var stale = await older.WaitAsync(TimeSpan.FromSeconds(5));
        await forget.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(200, (await newer.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.AreEqual(401, stale.Status);
        Assert.AreEqual("stale", stale.Code);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Offline_replay_rechecks_current_after_authorization_before_dispatch()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var js = new PrivateRuntime
        {
            Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "synthetic" }), false)],
            Pause = identifier =>
            {
                if (identifier != "Travel.forgetTrip") return Task.CompletedTask;
                held.TrySetResult();
                return release.Task;
            }
        };
        var mutations = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"userId":"user","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json") };
            mutations++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        await api.SessionAsync(false);
        var forget = api.ForgetTripAsync("trip");
        await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var calls = 0;
        var replay = api.ReplayAsync("user", "trip", current: () => Interlocked.Increment(ref calls) < 4);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref calls) < 3 && DateTime.UtcNow < until) await Task.Yield();
        Assert.IsTrue(calls >= 3);
        Assert.IsFalse(replay.IsCompleted);
        release.SetResult();
        Assert.AreEqual(0, await replay.WaitAsync(TimeSpan.FromSeconds(5)));
        await forget.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, mutations);
        Assert.IsTrue(calls >= 4);
    }

    [TestMethod]
    public async Task Successful_offline_replay_dequeues_each_key_once_and_stops_on_recorded_conflict()
    {
        var js = new PrivateRuntime();
        var first = new QueuedMutation("first", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "synthetic" }), false);
        var second = new QueuedMutation("second", "trip.edit", JsonSerializer.SerializeToElement(new { title = "Synthetic", revision = 2 }), false);
        var third = new QueuedMutation("third", "message.edit", JsonSerializer.SerializeToElement(new { message = "message-id", body = "edit", revision = 3 }), false);
        js.Queue = [first, second, third];
        var calls = new List<(string Path, string Method)>();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add((path, request.Method.Method));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(path == "/api/v1/auth/session" ?
                """{"userId":"user","csrfToken":"synthetic-csrf"}""" : "{}", Encoding.UTF8, "application/json") };
        });
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        Assert.AreEqual(200, await api.ReplayAsync("user", "trip"));
        CollectionAssert.AreEqual(new[] { "first", "second", "third" }, js.Calls.Where(call => call.Identifier == "Travel.dequeue")
            .Select(call => (string)call.Arguments[2]!).ToArray());
        CollectionAssert.AreEqual(new[] { ("/api/v1/auth/session", "GET"), ("/api/v1/trips/trip/messages", "POST"),
            ("/api/v1/trips/trip/collaboration", "PATCH"), ("/api/v1/trips/trip/messages/message-id", "PATCH") }, calls);
        js.Calls.Clear();
        js.Queue = [first with { Conflict = true }, second];
        Assert.AreEqual(409, await api.ReplayAsync("user", "trip"));
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.dequeue"));
        Assert.AreEqual(4, calls.Count);
    }

    [TestMethod]
    public async Task Itinerary_details_are_separate_from_the_offline_safe_projection_and_mutations_are_authenticated()
    {
        var requests = new List<(string Path, string Method, string? Csrf, string? Body)>();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? null : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            requests.Add((path, request.Method.Method, request.Headers.TryGetValues("X-Travel-CSRF", out var csrf) ? csrf.Single() : null, body));
            var response = path == "/api/v1/auth/session" ? """{"userId":"synthetic","csrfToken":"synthetic-csrf"}"""
                : request.Method == HttpMethod.Get ? """{"itinerary":[{"id":"entry","key":"key","title":"Synthetic","kind":"activity","status":"unverified","sourceStatus":"unverified","sourceId":"source","dateOnly":true,"day":"2027-04-02","localDate":"2027-04-02","position":2,"revision":3}]}"""
                : """{"id":"entry","key":"key","title":"Synthetic","kind":"activity","status":"unverified","sourceStatus":"unverified","dateOnly":true,"day":"2027-04-02","position":2,"revision":3}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        });
        var js = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var details = await api.ItineraryDetailsAsync("trip");
        Assert.AreEqual("source", details.Value!.Itinerary[0].SourceId);
        Assert.AreEqual(3, details.Value.Itinerary[0].Revision);
        var offline = await api.ItineraryAsync("trip");
        Assert.AreEqual("Synthetic", offline.Value!.Entries[0].Title);
        Assert.AreEqual("2027-04-02", offline.Value.Entries[0].Day);
        Assert.IsFalse(JsonSerializer.Serialize(offline.Value.Entries).Contains("source", StringComparison.Ordinal));
        Assert.IsTrue((await api.CreateItineraryAsync("trip", new { title = "Synthetic", localDate = "2027-04-02" })).IsSuccess);
        Assert.IsTrue((await api.EditItineraryAsync("trip", "entry", new { title = "Synthetic", revision = 3 })).IsSuccess);
        CollectionAssert.AreEqual(new[] { "GET", "GET", "GET", "POST", "PATCH" }, requests.Select(item => item.Method).ToArray());
        Assert.AreEqual("/api/v1/trips/trip/itinerary/entry", requests[4].Path);
        Assert.AreEqual("synthetic-csrf", requests[3].Csrf);
        Assert.AreEqual("synthetic-csrf", requests[4].Csrf);
        StringAssert.Contains(requests[4].Body!, "\"revision\":3");
    }

    [TestMethod]
    public async Task Import_client_sends_explicit_preview_confirmation_and_commit_payloads()
    {
        var requests = new List<(string Path, string Method, string? Csrf, JsonElement? Body)>();
        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method.Method;
            var csrf = request.Headers.TryGetValues("X-Travel-CSRF", out var value) ? value.Single() : null;
            var body = request.Content is null ? (JsonElement?)null : JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement.Clone();
            requests.Add((path, method, csrf, body));
            var response = path == "/api/v1/auth/session" ? """{"userId":"owner","csrfToken":"synthetic-csrf"}""" :
                path.EndsWith("/preview") ? ImportDraftResponse("draft", 1) :
                path.EndsWith("/confirm") ? ImportDraftResponse("confirmed", 2) : ImportDraftResponse("committed", 2, false);
            return JsonResponse(response);
        });
        var js = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, js);
        var preview = await api.PreviewImportAsync("trip id");
        Assert.AreEqual("draft", preview.Value!.DraftId);
        Assert.AreEqual("trip", preview.Value.TripId);
        Assert.AreEqual("trip-target", preview.Value.ProposedTarget);
        Assert.AreEqual(1L, preview.Value.Revision);
        Assert.AreEqual("draft", preview.Value.State);
        Assert.AreEqual("checked", preview.Value.Sources.Single().Status);
        Assert.AreEqual("2026-12-01T12:00:00Z", preview.Value.Sources.Single().CheckedAt);
        Assert.AreEqual(0.9, preview.Value.Sources.Single().Confidence!.Value.GetDouble());
        Assert.AreEqual("missing-seat", preview.Value.Sources.Single().Unknowns!.Value[0].GetString());
        Assert.AreEqual("duplicate-key", preview.Value.Changes[0].DuplicateKeys.Single());
        Assert.AreEqual("first", preview.Value.Conflicts[0].Id);
        Assert.AreEqual(2, preview.Value.Counts.Conflicts);
        Assert.AreEqual("synthetic-calendar", preview.Value.Calendar!.Value.GetString());
        Assert.AreEqual("synthetic-source", preview.Value.Source!.Value.GetString());
        Assert.AreEqual("synthetic-warning", preview.Value.Warnings!.Value[0].GetString());
        Assert.AreEqual("change-unknown", preview.Value.Changes[0].Unknowns!.Value[0].GetString());
        Assert.AreEqual("2026-12-01", preview.Value.Changes[0].LocalDate);
        Assert.AreEqual("2026-12-02T02:00:00Z", preview.Value.Changes[0].StartsAtUtc);
        Assert.AreEqual("2026-12-02T04:00:00Z", preview.Value.Changes[0].EndsAtUtc);
        Assert.AreEqual("Asia/Singapore", preview.Value.Changes[0].TimeZone);
        Assert.AreEqual("2026-12-02", preview.Value.Changes[0].EndLocalDate);
        Assert.AreEqual("daily", preview.Value.Changes[0].Recurrence!.Value.GetString());
        Assert.AreEqual("cancelled", preview.Value.Changes[0].Cancellation!.Value.GetString());
        Assert.AreEqual("candidate-two", preview.Value.Conflicts[1].Candidates[1].Id);
        Assert.AreEqual("2026-12-02", preview.Value.Conflicts[1].Candidates[1].LocalDate);

        var confirmed = await api.ConfirmImportAsync("trip id", "draft id", 1, [new("first", "keep-existing"), new("second", "accept-import", "candidate-two")]);
        Assert.AreEqual("confirmed", confirmed.Value!.State);
        Assert.AreEqual(2L, confirmed.Value.Revision);
        var committed = await api.CommitImportAsync("trip id", "draft id", 2);
        Assert.AreEqual("committed", committed.Value!.State);
        Assert.AreEqual("import", committed.Value.ImportId);
        Assert.IsFalse(committed.Value.Imported);
        Assert.AreEqual(1, committed.Value.Duplicates);
        Assert.AreEqual("duplicate-key", committed.Value.DuplicateKeys.Single());

        CollectionAssert.AreEqual(new[] { "/api/v1/auth/session", "/api/v1/trips/trip%20id/imports/preview", "/api/v1/trips/trip%20id/imports/draft%20id/confirm", "/api/v1/trips/trip%20id/imports/draft%20id/commit" },
            requests.Select(request => request.Path).ToArray());
        CollectionAssert.AreEqual(new[] { "GET", "POST", "POST", "POST" }, requests.Select(request => request.Method).ToArray());
        CollectionAssert.AreEqual(new[] { (string?)null, "synthetic-csrf", "synthetic-csrf", "synthetic-csrf" }, requests.Select(request => request.Csrf).ToArray());
        Assert.AreEqual("""{"fixture":"SG-TEST"}""", requests[1].Body!.Value.GetRawText());
        Assert.AreEqual("""{"revision":1,"selections":[{"conflictId":"first","choice":"keep-existing"},{"conflictId":"second","choice":"accept-import","candidateId":"candidate-two"}]}""", requests[2].Body!.Value.GetRawText());
        Assert.AreEqual("""{"revision":2}""", requests[3].Body!.Value.GetRawText());
        Assert.IsFalse(js.Calls.Any(call => call.Identifier is "Travel.saveItinerary" or "Travel.enqueue"));
    }

    [TestMethod]
    public async Task Import_page_hides_and_rejects_actions_for_editor_and_viewer()
    {
        foreach (var role in new[] { "editor", "viewer" })
        {
            var requests = new List<string>();
            await using var host = new ImportPageHost(role, requests);
            var html = await host.RenderAsync();
            Assert.DoesNotContain("Import trip data", html);
            Assert.DoesNotContain("Preview import", html);
            Assert.DoesNotContain("Confirm import", html);
            Assert.DoesNotContain("Commit import", html);
            await host.InvokeAsync("PreviewImport");
            await host.InvokeAsync("ConfirmImport");
            await host.InvokeAsync("CommitImport");
            Assert.IsFalse(requests.Any(path => path.Contains("/imports")));
        }
    }

    [TestMethod]
    [DataRow(false, 200)]
    [DataRow(true, 404)]
    public async Task Import_page_gates_preview_when_capability_is_unavailable(bool available, int capabilityStatus)
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests) { CapabilityAvailable = available, CapabilityStatus = capabilityStatus };
        var html = await host.RenderAsync();
        Assert.Contains("Import trip data", html);
        Assert.Contains("Import review is not available on this API yet. No trip data was changed.", html);
        Assert.DoesNotContain("Preview import", html);
        Assert.DoesNotContain("Confirm import", html);
        Assert.DoesNotContain("Commit import", html);
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ConfirmImport");
        await host.InvokeAsync("CommitImport");
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/imports/capability" }, requests.Where(path => path.Contains("/imports")).ToArray());
    }

    [TestMethod]
    public async Task Import_page_retries_capability_errors_and_only_enables_preview_when_available()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests) { CapabilityStatus = 503 };
        var html = await host.RenderAsync();
        Assert.DoesNotContain("Preview import", html);
        Assert.Contains("Check import availability again", html);
        await host.InvokeAsync("PreviewImport");
        Assert.IsFalse(requests.Any(path => path.EndsWith("/preview")));
        host.CapabilityStatus = 200;
        host.CapabilityAvailable = true;
        await host.InvokeAsync("RetryImportCapability");
        html = await host.RenderAsync();
        Assert.Contains("Preview import", html);
        await host.InvokeAsync("PreviewImport");
        Assert.AreEqual(1, requests.Count(path => path.EndsWith("/preview")));
        Assert.AreEqual(2, requests.Count(path => path.EndsWith("/capability")));
    }

    [TestMethod]
    public async Task Import_page_discards_stale_capability_after_navigation()
    {
        var requests = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new ImportPageHost("owner", requests, pause: async path =>
        {
            if (path == "/api/v1/trips/trip/imports/capability")
            {
                started.TrySetResult();
                await release.Task;
            }
        });
        var initial = host.RenderAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.NavigateAsync("other");
        release.SetResult();
        await initial;
        var html = await host.RenderAsync();
        Assert.Contains("Preview import", html);
        Assert.AreEqual(1, requests.Count(path => path == "/api/v1/trips/trip/imports/capability"));
        Assert.AreEqual(1, requests.Count(path => path == "/api/v1/trips/other/imports/capability"));
    }

    [TestMethod]
    public async Task Import_page_requires_explicit_conflict_choices_confirmation_and_commit()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests);
        var html = await host.RenderAsync();
        Assert.Contains("Import trip data", html);
        Assert.Contains("Preview import", html);
        Assert.DoesNotContain("Confirm import", html);
        Assert.DoesNotContain("Commit import", html);
        Assert.IsFalse(requests.Any(path => path.EndsWith("/preview") || path.EndsWith("/confirm") || path.EndsWith("/commit")));

        await host.InvokeAsync("PreviewImport");
        html = await host.RenderAsync();
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/imports/preview" }, requests.Where(path => path.EndsWith("/preview")).ToArray());
        Assert.Contains("trip-target", html);
        Assert.Contains("source-reference", html);
        Assert.Contains("2026-12-01T12:00:00Z", html);
        Assert.Contains("0.9", html);
        Assert.Contains("missing-seat", html);
        Assert.Contains("synthetic-calendar", html);
        Assert.Contains("synthetic-source", html);
        Assert.Contains("synthetic-warning", html);
        Assert.Contains("change-unknown", html);
        Assert.Contains("2026-12-01", html);
        Assert.Contains("2026-12-02T02:00:00Z", html);
        Assert.Contains("2026-12-02T04:00:00Z", html);
        Assert.Contains("Asia/Singapore", html);
        Assert.Contains("2026-12-02", html);
        Assert.Contains("daily", html);
        Assert.Contains("cancelled", html);
        Assert.Contains("Confirmed reservation", html);
        Assert.Contains("Reservation suggestion — not confirmed (suggested)", WebUtility.HtmlDecode(html));
        Assert.DoesNotContain("reservations · confirmed", html);
        Assert.Contains("Proposed reference: synthetic-reference", html);
        Assert.Contains("itinerary · confirmed — not a confirmed reservation", WebUtility.HtmlDecode(html));
        Assert.Contains("Conflict source: source-reference: checked 2026-12-01T12:00:00Z", html);
        Assert.Contains("This conflict cannot accept an import; keep the existing record.", html);
        Assert.Contains("value=\"accept-import\" disabled", html);
        Assert.Contains("duplicate-key", html);
        Assert.Contains("Resolve conflict 1", html);
        Assert.Contains("Resolve conflict 2", html);
        Assert.Contains("Choose a resolution", html);
        Assert.DoesNotContain("Commit import", html);
        Assert.IsFalse(host.Property<bool>("AllImportConflictsResolved"));
        await host.InvokeAsync("ConfirmImport");
        Assert.IsFalse(requests.Any(path => path.EndsWith("/confirm")));

        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        Assert.IsFalse(host.Property<bool>("AllImportConflictsResolved"));
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        Assert.IsFalse(host.Property<bool>("AllImportConflictsResolved"));
        html = await host.RenderAsync();
        Assert.Contains("Candidate for conflict 2", html);
        Assert.DoesNotContain("Candidate:", html);
        Assert.Contains("First candidate", html);
        Assert.Contains("Second candidate", html);
        await host.InvokeAsync("ChooseCandidate", "second", "invalid");
        Assert.IsFalse(host.Property<bool>("AllImportConflictsResolved"));
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        Assert.IsTrue(host.Property<bool>("AllImportConflictsResolved"));
        await host.InvokeAsync("ChooseConflict", "second", "");
        Assert.IsFalse(host.Property<bool>("AllImportConflictsResolved"));
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        Assert.IsFalse(host.Property<bool>("AllImportConflictsResolved"));
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        html = await host.RenderAsync();
        Assert.Contains("Confirm import", html);
        Assert.DoesNotContain("Commit import", html);
        Assert.Contains("value=\"keep-existing\" selected", html);
        Assert.Contains("value=\"accept-import\" selected", html);

        await host.InvokeAsync("ConfirmImport");
        html = await host.RenderAsync();
        Assert.Contains("Import confirmed. Nothing has been committed yet.", html);
        Assert.Contains("Commit import", html);
        Assert.DoesNotContain("Confirm import", html);
        Assert.IsFalse(requests.Any(path => path.EndsWith("/commit")));
        await host.InvokeAsync("CommitImport");
        html = await host.RenderAsync();
        Assert.Contains("This import was already committed; no changes were applied again.", html);
        Assert.Contains("Duplicate keys: duplicate-key", html);
        Assert.DoesNotContain("Commit import", html);
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/imports/preview", "/api/v1/trips/trip/imports/draft/confirm", "/api/v1/trips/trip/imports/draft/commit" },
            requests.Where(path => path.EndsWith("/preview") || path.EndsWith("/confirm") || path.EndsWith("/commit")).ToArray());
    }

    [TestMethod]
    public async Task Import_page_recovers_when_a_commit_race_returns_rolled_back()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests) { CommitState = "rolled_back" };
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        var beforeRefresh = requests.Count;
        await host.InvokeAsync("CommitImport");
        var html = await host.RenderAsync();
        Assert.Contains("This import was rolled back. No imported changes remain from this draft.", html);
        Assert.Contains("Import rolled back. Start a new preview to review another import.", html);
        Assert.Contains("Start a new preview", html);
        Assert.DoesNotContain(">Commit import<", html);
        Assert.DoesNotContain(">Confirm import<", html);
        Assert.IsTrue(requests.Skip(beforeRefresh).Any(path => path.EndsWith("/itinerary")));
        Assert.IsTrue(requests.Skip(beforeRefresh).Any(path => path.EndsWith("/history")));

        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        host.ItineraryStatus = 500;
        await host.InvokeAsync("CommitImport");
        html = await host.RenderAsync();
        Assert.Contains("The import was rolled back. The itinerary or history refresh failed. Reload the page to see the latest trip data.", html);
        Assert.DoesNotContain("Import rolled back. Start a new preview to review another import.", html);

        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        host.ItineraryStatus = 200;
        host.CommitState = "archived";
        await host.InvokeAsync("CommitImport");
        html = await host.RenderAsync();
        Assert.Contains("State: archived", html);
        Assert.DoesNotContain("Import rolled back. Start a new preview to review another import.", html);
        Assert.DoesNotContain("Import commit completed.", html);
        Assert.DoesNotContain("Preview ready for owner review.", html);
    }

    [TestMethod]
    public async Task Import_page_labels_unconfirmed_changes_and_rejects_unavailable_conflict_choices()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        var draft = host.Field<ImportDraft>("importDraft");
        host.SetField("importDraft", draft with
        {
            Changes =
            [
                ..draft.Changes,
                new ImportChange("reservation", "unlabeled", "Unlabeled suggestion", null, "source", null, "review"),
                new ImportChange(null, "empty", "Unlabeled proposal", null, "source", null, "review"),
                new ImportChange(" ", "blank", "Blank proposal", " ", "source", null, "review")
            ],
            Conflicts =
            [
                ..draft.Conflicts,
                new ImportConflict("unkeepable", "itinerary", "manual-target", null, null, "No existing calendar record")
                {
                    CanKeepExisting = false,
                    CanAcceptImport = true,
                    Candidates = [new("only", "Only candidate")]
                }
            ]
        });
        var html = WebUtility.HtmlDecode(await host.RenderAsync());
        Assert.Contains("Reservation suggestion — not confirmed", html);
        Assert.DoesNotContain("Reservation suggestion — not confirmed ()", html);
        Assert.Contains("Proposed change — not a confirmed reservation", html);
        Assert.Contains("There is no existing record to keep; choose an imported candidate.", html);
        await host.InvokeAsync("ChooseConflict", "unkeepable", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "first", "accept-import");
        await host.InvokeAsync("ChooseConflict", "missing", "keep-existing");
        var selections = host.Field<Dictionary<string, string>>("importSelections");
        Assert.IsFalse(selections.ContainsKey("unkeepable"));
        Assert.IsFalse(selections.ContainsKey("first"));
        Assert.IsFalse(selections.ContainsKey("missing"));
    }

    [TestMethod]
    public async Task Import_page_reports_stale_revision_without_committing_or_losing_review()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests, 409);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        var html = await host.RenderAsync();
        Assert.Contains("The import draft changed.", html);
        Assert.Contains("Start a new preview", html);
        Assert.Contains("keep-existing", html);
        Assert.Contains("accept-import", html);
        Assert.Contains("candidate-two", html);
        Assert.Contains("synthetic-calendar", html);
        Assert.Contains("synthetic-source", html);
        Assert.Contains("Draft: draft", html);
        Assert.DoesNotContain("Commit import", html);
        await host.InvokeAsync("CommitImport");
        Assert.IsFalse(requests.Any(path => path.EndsWith("/commit")));
        Assert.AreEqual(1, requests.Count(path => path == "/api/v1/auth/session"));
        Assert.AreEqual(1, requests.Count(path => path == "/api/v1/trips/trip"));
    }

    [TestMethod]
    [DataRow("preview", 401)]
    [DataRow("preview", 403)]
    [DataRow("confirm", 401)]
    [DataRow("confirm", 403)]
    [DataRow("commit", 401)]
    [DataRow("commit", 403)]
    public async Task Import_page_clears_sensitive_review_and_revalidates_session_and_trip_role_on_authorization_failure(string phase, int failureStatus)
    {
        var requests = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revalidate = false;
        await using var host = new ImportPageHost("owner", requests, pause: async path =>
        {
            if (revalidate && path == "/api/v1/auth/session")
            {
                started.TrySetResult();
                await release.Task;
            }
        });
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        if (phase != "preview")
        {
            await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
            await host.InvokeAsync("ChooseConflict", "second", "accept-import");
            await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
            if (phase == "commit") await host.InvokeAsync("ConfirmImport");
        }
        var before = await host.RenderAsync();
        Assert.Contains("synthetic-calendar", before);
        Assert.Contains("synthetic-source", before);
        Assert.Contains("Draft: draft", before);
        if (phase == "preview") host.PreviewStatus = failureStatus;
        if (phase == "confirm") host.ConfirmationStatus = failureStatus;
        if (phase == "commit") host.CommitStatus = failureStatus;
        host.Role = "viewer";
        revalidate = true;
        var pending = host.InvokeAsync(phase == "preview" ? "PreviewImport" : phase == "confirm" ? "ConfirmImport" : "CommitImport");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var immediate = await host.RenderAsync();
        Assert.DoesNotContain("Import trip data", immediate);
        Assert.DoesNotContain("Preview import", immediate);
        Assert.DoesNotContain("Confirm import", immediate);
        Assert.DoesNotContain("Commit import", immediate);
        Assert.DoesNotContain("Draft: draft", immediate);
        Assert.DoesNotContain("synthetic-calendar", immediate);
        Assert.DoesNotContain("synthetic-source", immediate);
        Assert.DoesNotContain("candidate-two", immediate);
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importSelections").Any());
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importCandidates").Any());
        release.SetResult();
        await pending;
        var html = await host.RenderAsync();
        Assert.Contains("Your trip role: viewer", html);
        Assert.Contains(failureStatus == 401 ? "Sign in again to manage imports." : "Only a trip owner can preview, confirm or commit an import.", html);
        Assert.DoesNotContain("Import trip data", html);
        Assert.DoesNotContain("Preview import", html);
        Assert.DoesNotContain("Confirm import", html);
        Assert.DoesNotContain("Commit import", html);
        Assert.DoesNotContain("Draft: draft", html);
        Assert.DoesNotContain("synthetic-calendar", html);
        Assert.DoesNotContain("synthetic-source", html);
        Assert.DoesNotContain("candidate-two", html);
        Assert.AreEqual(2, requests.Count(path => path == "/api/v1/auth/session"));
        Assert.AreEqual(2, requests.Count(path => path == "/api/v1/trips/trip"));
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ConfirmImport");
        await host.InvokeAsync("CommitImport");
        Assert.AreEqual(phase == "preview" ? 2 : 1, requests.Count(path => path.EndsWith("/preview")));
        Assert.AreEqual(phase == "confirm" ? 1 : phase == "commit" ? 1 : 0, requests.Count(path => path.EndsWith("/confirm")));
        Assert.AreEqual(phase == "commit" ? 1 : 0, requests.Count(path => path.EndsWith("/commit")));
    }

    [TestMethod]
    public async Task Import_page_reports_stale_commit_without_losing_confirmed_review()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        host.CommitStatus = 409;
        await host.InvokeAsync("CommitImport");
        var html = await host.RenderAsync();
        Assert.Contains("The import draft changed.", html);
        Assert.Contains("Start a new preview", html);
        Assert.Contains("Draft: draft", html);
        Assert.Contains("State: confirmed", html);
        Assert.Contains("synthetic-calendar", html);
        Assert.Contains("synthetic-source", html);
        Assert.Contains("candidate-two", html);
        Assert.Contains("Commit import", html);
        Assert.AreEqual(1, requests.Count(path => path == "/api/v1/auth/session"));
        Assert.AreEqual(1, requests.Count(path => path == "/api/v1/trips/trip"));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(404)]
    [DataRow(409)]
    [DataRow(503)]
    public async Task Import_page_preserves_stale_review_and_choices_when_replacement_preview_fails(int previewStatus)
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests, confirmationStatus: 409);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        host.PreviewStatus = previewStatus;
        await host.InvokeAsync("PreviewImport");

        var html = await host.RenderAsync();
        Assert.Contains("Draft: draft", html);
        Assert.Contains("State: draft", html);
        Assert.Contains("synthetic-calendar", html);
        Assert.Contains("synthetic-source", html);
        Assert.Contains("value=\"keep-existing\" selected", html);
        Assert.Contains("value=\"accept-import\" selected", html);
        Assert.Contains("value=\"candidate-two\" selected", html);
        Assert.Contains("disabled>Confirm import", html);
        Assert.Contains("Start a new preview", html);
        Assert.DoesNotContain("disabled>Start a new preview", html);
        Assert.DoesNotContain("Working on the import", html);
        Assert.IsNotNull(host.Field<string?>("importError"));
        Assert.AreEqual(409, host.Field<int>("importErrorStatus"));
        Assert.IsFalse(host.Field<bool>("importBusy"));
        await host.InvokeAsync("ConfirmImport");
        Assert.AreEqual(1, requests.Count(path => path.EndsWith("/confirm")));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task Import_page_clears_previous_choices_and_omitted_provenance_only_when_replacement_preview_succeeds(bool includeCalendar, bool includeSource)
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests, confirmationStatus: 409);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        host.PreviewStatus = 503;
        host.IncludePreviewCalendar = includeCalendar;
        host.IncludePreviewSource = includeSource;
        await host.InvokeAsync("PreviewImport");
        var html = await host.RenderAsync();
        Assert.Contains("synthetic-calendar", html);
        Assert.Contains("synthetic-source", html);
        Assert.Contains("value=\"candidate-two\" selected", html);

        host.PreviewStatus = 200;
        host.PreviewDraftId = "replacement";
        host.PreviewRevision = 2;
        await host.InvokeAsync("PreviewImport");
        html = await host.RenderAsync();
        Assert.Contains("Draft: replacement", html);
        Assert.Contains("Revision: 2", html);
        Assert.Contains("Preview ready for owner review.", html);
        Assert.DoesNotContain("Draft: draft", html);
        Assert.AreEqual(includeCalendar, html.Contains("Calendar: synthetic-calendar", StringComparison.Ordinal));
        Assert.AreEqual(includeSource, html.Contains("Import source: synthetic-source", StringComparison.Ordinal));
        Assert.DoesNotContain("value=\"candidate-two\" selected", html);
        Assert.DoesNotContain("value=\"keep-existing\" selected", html);
        Assert.DoesNotContain("value=\"accept-import\" selected", html);
        Assert.Contains("disabled>Confirm import", html);
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importSelections").Any());
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importCandidates").Any());
        Assert.AreEqual(200, host.Field<int>("importErrorStatus"));
    }

    [TestMethod]
    [DataRow("confirm", 404)]
    [DataRow("confirm", 409)]
    [DataRow("commit", 404)]
    [DataRow("commit", 409)]
    public async Task Import_page_blocks_reusing_expired_or_stale_drafts_until_a_new_preview_succeeds(string phase, int failureStatus)
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        if (phase == "commit") await host.InvokeAsync("ConfirmImport");
        if (phase == "confirm") host.ConfirmationStatus = failureStatus;
        else host.CommitStatus = failureStatus;
        await host.InvokeAsync(phase == "confirm" ? "ConfirmImport" : "CommitImport");
        var html = await host.RenderAsync();
        Assert.Contains("Draft: draft", html);
        Assert.Contains("synthetic-calendar", html);
        Assert.Contains("synthetic-source", html);
        Assert.Contains("candidate-two", html);
        Assert.Contains("Start a new preview", html);
        Assert.Contains(phase == "confirm" ? "disabled>Confirm import" : "disabled>Commit import", html);
        var confirms = requests.Count(path => path.EndsWith("/confirm"));
        var commits = requests.Count(path => path.EndsWith("/commit"));
        await host.InvokeAsync("ChooseConflict", "second", "keep-existing");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-one");
        await host.InvokeAsync("ConfirmImport");
        await host.InvokeAsync("CommitImport");
        Assert.AreEqual(confirms, requests.Count(path => path.EndsWith("/confirm")));
        Assert.AreEqual(commits, requests.Count(path => path.EndsWith("/commit")));
        Assert.AreEqual("accept-import", host.Field<Dictionary<string, string>>("importSelections")["second"]);
        Assert.AreEqual("candidate-two", host.Field<Dictionary<string, string>>("importCandidates")["second"]);

        host.ConfirmationStatus = 200;
        host.CommitStatus = 200;
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-one");
        html = await host.RenderAsync();
        Assert.DoesNotContain("disabled>Confirm import", html);
        await host.InvokeAsync("ConfirmImport");
        Assert.AreEqual(confirms + 1, requests.Count(path => path.EndsWith("/confirm")));
    }

    [TestMethod]
    [DataRow("itinerary", 401)]
    [DataRow("itinerary", 403)]
    [DataRow("history", 401)]
    [DataRow("history", 403)]
    public async Task Import_page_clears_committed_review_and_revalidates_when_refresh_denies_access(string refresh, int failureStatus)
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        if (refresh == "itinerary") host.ItineraryStatus = failureStatus;
        else host.HistoryStatus = failureStatus;
        host.Role = "viewer";
        await host.InvokeAsync("CommitImport");
        var html = await host.RenderAsync();
        Assert.AreEqual(1, requests.Count(path => path.EndsWith("/commit")));
        Assert.AreEqual(2, requests.Count(path => path.EndsWith("/itinerary")));
        Assert.AreEqual(2, requests.Count(path => path.EndsWith("/history")));
        Assert.AreEqual(2, requests.Count(path => path == "/api/v1/auth/session"));
        Assert.AreEqual(2, requests.Count(path => path == "/api/v1/trips/trip"));
        Assert.Contains("Your trip role: viewer", html);
        Assert.Contains(failureStatus == 401 ? "Sign in again to manage imports." : "Only a trip owner can preview, confirm or commit an import.", html);
        Assert.DoesNotContain("Draft: draft", html);
        Assert.DoesNotContain("synthetic-calendar", html);
        Assert.DoesNotContain("synthetic-source", html);
        Assert.DoesNotContain("candidate-two", html);
        Assert.DoesNotContain("Import trip data", html);
        Assert.DoesNotContain("Preview import", html);
        Assert.DoesNotContain("Confirm import", html);
        Assert.DoesNotContain("Commit import", html);
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importSelections").Any());
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importCandidates").Any());
    }

    [TestMethod]
    [DataRow(0, 200)]
    [DataRow(503, 200)]
    [DataRow(200, 0)]
    [DataRow(200, 503)]
    [DataRow(0, 503)]
    [DataRow(503, 0)]
    public async Task Import_page_reports_commit_succeeded_but_refresh_failed_without_retrying_or_replacing_successful_data(int itineraryStatus, int historyStatus)
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests, imported: true);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        host.CachedItinerary = new("trip", [new("Cached itinerary", null, null, null, 0)]);
        host.ItineraryStatus = itineraryStatus;
        host.HistoryStatus = historyStatus;
        host.ItineraryTitle = "Updated itinerary";
        host.HistoryAction = "updated-history";
        await host.InvokeAsync("CommitImport");

        var html = await host.RenderAsync();
        Assert.Contains("Import commit completed.", html);
        Assert.Contains("The itinerary or history refresh failed.", html);
        Assert.Contains("Reload the page to see the latest trip data; do not commit again.", html);
        Assert.Contains("role=\"alert\">Import commit completed.", html);
        Assert.Contains("State: committed", html);
        Assert.Contains("Import ID: import", html);
        Assert.Contains("Import committed.", html);
        Assert.Contains("Start a new preview", html);
        Assert.DoesNotContain("Commit import", html);
        Assert.AreEqual(itineraryStatus == 200, html.Contains("Updated itinerary", StringComparison.Ordinal));
        Assert.AreEqual(itineraryStatus != 200, html.Contains("Synthetic itinerary", StringComparison.Ordinal));
        Assert.AreEqual(historyStatus == 200, html.Contains("updated-history", StringComparison.Ordinal));
        Assert.AreEqual(historyStatus != 200, html.Contains("synthetic-history", StringComparison.Ordinal));
        Assert.DoesNotContain("Cached itinerary", html);
        await host.InvokeAsync("CommitImport");
        Assert.AreEqual(1, requests.Count(path => path.EndsWith("/commit")));
        Assert.AreEqual(2, requests.Count(path => path.EndsWith("/itinerary")));
        Assert.AreEqual(2, requests.Count(path => path.EndsWith("/history")));
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    public async Task Import_page_keeps_import_controls_hidden_when_revalidation_still_reports_owner(int failureStatus)
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests, confirmationStatus: failureStatus);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        var html = await host.RenderAsync();
        Assert.Contains("Your trip role: owner", html);
        Assert.Contains(failureStatus == 401 ? "Sign in again to manage imports." : "Only a trip owner can preview, confirm or commit an import.", html);
        Assert.DoesNotContain("Import trip data", html);
        Assert.DoesNotContain("Preview import", html);
        Assert.DoesNotContain("Confirm import", html);
        Assert.DoesNotContain("Commit import", html);
        Assert.DoesNotContain("Draft: draft", html);
        Assert.DoesNotContain("synthetic-calendar", html);
        Assert.DoesNotContain("synthetic-source", html);
        await host.InvokeAsync("PreviewImport");
        Assert.AreEqual(1, requests.Count(path => path.EndsWith("/preview")));
    }

    [TestMethod]
    [DataRow("preview", 401, false)]
    [DataRow("preview", 403, true)]
    [DataRow("confirm", 401, true)]
    [DataRow("confirm", 403, false)]
    [DataRow("commit", 401, false)]
    [DataRow("commit", 403, true)]
    public async Task Import_page_readiness_denial_invalidates_in_flight_actions_and_requires_a_fresh_preview_after_same_owner_reload(string phase, int access, bool reloadBeforeResponse)
    {
        var requests = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new ImportPageHost("owner", requests, pause: async path =>
        {
            if (path.EndsWith("/" + phase) && (phase != "preview" || requests.Count(item => item == path) == 2))
            {
                started.TrySetResult();
                await release.Task;
            }
        });
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        if (phase == "commit") await host.InvokeAsync("ConfirmImport");
        if (phase == "preview") host.PreviewRevision = 2;
        var pending = host.InvokeAsync(phase == "preview" ? "PreviewImport" : phase == "confirm" ? "ConfirmImport" : "CommitImport");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Field<bool>("importBusy"));
        if (access == 401) host.SessionStatus = 401;
        await host.InvokeAsync("ReadinessAccessDenied", "trip", access);
        Assert.IsNull(host.Field<string?>("user"));
        Assert.IsNull(host.Field<ImportDraft?>("importDraft"));
        Assert.IsNull(host.Field<string?>("importCalendar"));
        Assert.IsNull(host.Field<string?>("importSource"));
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importSelections").Any());
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importCandidates").Any());
        Assert.IsFalse(host.Field<bool>("importBusy"));
        var html = await host.RenderAsync();
        Assert.DoesNotContain("Import trip data", html);
        Assert.DoesNotContain("Working on the import", html);
        if (reloadBeforeResponse)
        {
            host.PreviewRevision = 1;
            host.SessionStatus = 200;
            await host.InvokeAsync("OnParametersSetAsync");
            html = await host.RenderAsync();
            Assert.Contains("Preview import", html);
            Assert.DoesNotContain("Draft: draft", html);
            await host.InvokeAsync("PreviewImport");
            html = await host.RenderAsync();
            Assert.Contains("State: draft", html);
            Assert.Contains("Revision: 1", html);
        }
        release.SetResult();
        await pending;
        if (!reloadBeforeResponse)
        {
            Assert.IsFalse(host.Field<bool>("importBusy"));
            host.SessionStatus = 200;
            await host.InvokeAsync("OnParametersSetAsync");
            html = await host.RenderAsync();
            Assert.Contains("Preview import", html);
            Assert.DoesNotContain("Draft: draft", html);
        }
        html = await host.RenderAsync();
        Assert.DoesNotContain("Working on the import", html);
        Assert.DoesNotContain("State: confirmed", html);
        Assert.DoesNotContain("State: committed", html);
        Assert.DoesNotContain("Revision: 2", html);
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importSelections").Any());
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importCandidates").Any());
        Assert.AreEqual("owner", host.Field<string?>("user"));
    }

    [TestMethod]
    [DataRow("itinerary", 401)]
    [DataRow("history", 403)]
    public async Task Import_page_readiness_denial_invalidates_a_pending_commit_refresh(string refresh, int access)
    {
        var requests = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new ImportPageHost("owner", requests, pause: async path =>
        {
            if (path.EndsWith("/" + refresh) && requests.Count(item => item == path) == 2)
            {
                started.TrySetResult();
                await release.Task;
            }
        });
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        host.ItineraryTitle = "Updated itinerary";
        host.HistoryAction = "updated-history";
        var pending = host.InvokeAsync("CommitImport");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(host.Field<bool>("importBusy"));
        if (access == 401) host.SessionStatus = 401;
        await host.InvokeAsync("ReadinessAccessDenied", "trip", access);
        release.SetResult();
        await pending;
        Assert.IsFalse(host.Field<bool>("importBusy"));
        Assert.IsNull(host.Field<OfflineItinerary?>("itinerary"));
        Assert.IsNull(host.Field<CollaborationHistory?>("history"));
        host.ItineraryTitle = "Synthetic itinerary";
        host.HistoryAction = "synthetic-history";
        host.SessionStatus = 200;
        await host.InvokeAsync("OnParametersSetAsync");
        var html = await host.RenderAsync();
        Assert.Contains("Preview import", html);
        Assert.DoesNotContain("State: committed", html);
        Assert.DoesNotContain("Import commit completed.", html);
        Assert.DoesNotContain("Working on the import", html);
        Assert.DoesNotContain("Updated itinerary", html);
        Assert.DoesNotContain("updated-history", html);
        Assert.AreEqual(1, requests.Count(path => path.EndsWith("/commit")));
    }

    [TestMethod]
    public async Task Import_page_shows_sign_in_when_session_revalidation_reports_unauthorized()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests, confirmationStatus: 401);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        host.SessionStatus = 401;
        host.TripStatus = 401;
        await host.InvokeAsync("ConfirmImport");
        var html = await host.RenderAsync();
        Assert.Contains("You need to sign in to view this trip.", html);
        Assert.Contains("Sign in again to manage imports.", html);
        Assert.DoesNotContain("Your trip role: owner", html);
        Assert.DoesNotContain("Import trip data", html);
        Assert.DoesNotContain("Draft: draft", html);
        Assert.DoesNotContain("synthetic-calendar", html);
        Assert.DoesNotContain("synthetic-source", html);
        Assert.AreEqual(2, requests.Count(path => path == "/api/v1/auth/session"));
        Assert.AreEqual(2, requests.Count(path => path == "/api/v1/trips/trip"));
    }

    [TestMethod]
    public async Task Import_page_does_not_restore_stale_preview_after_authorization_failure()
    {
        var requests = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new ImportPageHost("owner", requests, pause: async path =>
        {
            if (path.EndsWith("/preview") && requests.Count(item => item == path) == 1)
            {
                started.TrySetResult();
                await release.Task;
            }
        });
        await host.RenderAsync();
        var previous = host.InvokeAsync("PreviewImport");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.NavigateAsync("other");
        await host.NavigateAsync("trip");
        host.PreviewStatus = 403;
        host.Role = "viewer";
        await host.InvokeAsync("PreviewImport");
        release.SetResult();
        await previous;
        var html = await host.RenderAsync();
        Assert.Contains("Your trip role: viewer", html);
        Assert.Contains("Only a trip owner can preview, confirm or commit an import.", html);
        Assert.DoesNotContain("Draft: draft", html);
        Assert.DoesNotContain("synthetic-calendar", html);
        Assert.DoesNotContain("synthetic-source", html);
        Assert.DoesNotContain("Preview ready for owner review.", html);
        Assert.DoesNotContain("Import trip data", html);
    }

    [TestMethod]
    public async Task Import_page_does_not_apply_stale_authorization_revalidation_after_navigation()
    {
        var requests = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new ImportPageHost("owner", requests, confirmationStatus: 403, pause: async path =>
        {
            if (path == "/api/v1/trips/trip" && requests.Count(item => item == path) == 2)
            {
                started.TrySetResult();
                await release.Task;
            }
        });
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        var pending = host.InvokeAsync("ConfirmImport");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.NavigateAsync("other");
        release.SetResult();
        await pending;
        var html = await host.RenderAsync();
        Assert.Contains("Your trip role: owner", html);
        Assert.Contains("Preview import", html);
        Assert.DoesNotContain("Only a trip owner can preview, confirm or commit an import.", html);
        Assert.DoesNotContain("synthetic-calendar", html);
        Assert.DoesNotContain("synthetic-source", html);
        Assert.AreEqual(2, requests.Count(path => path == "/api/v1/trips/trip"));
        Assert.AreEqual(1, requests.Count(path => path == "/api/v1/trips/other"));
    }

    [TestMethod]
    public async Task Import_page_reports_a_first_commit_separately_from_an_existing_import()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests, imported: true);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
        await host.InvokeAsync("ConfirmImport");
        await host.InvokeAsync("CommitImport");
        var html = await host.RenderAsync();
        Assert.Contains("Import committed.", html);
        Assert.DoesNotContain("This import was already committed", html);
    }

    [TestMethod]
    public async Task Import_page_shows_numeric_duplicates_separately_and_allows_single_known_key_without_candidate()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests, candidates: false);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        var html = await host.RenderAsync();
        Assert.Contains("Duplicates: 1", html);
        Assert.Contains("Duplicate keys: duplicate-key", html);
        Assert.DoesNotContain("Candidate for conflict 2", html);
        Assert.DoesNotContain("Candidate:", html);
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        Assert.IsTrue(host.Property<bool>("AllImportConflictsResolved"));
        await host.InvokeAsync("ConfirmImport");
        Assert.IsTrue(requests.Any(path => path.EndsWith("/confirm")));
        Assert.IsFalse(requests.Any(path => path.EndsWith("/commit")));
        await host.InvokeAsync("CommitImport");
        html = await host.RenderAsync();
        Assert.Contains("Duplicate keys: duplicate-key", html);
    }

    [TestMethod]
    public async Task Import_page_shows_lone_candidate_details_without_requiring_a_selection()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        var conflicts = host.Field<ImportDraft>("importDraft").Conflicts;
        conflicts[1] = conflicts[1] with { Candidates = [conflicts[1].Candidates[0]] };
        await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
        var html = await host.RenderAsync();
        Assert.Contains("Candidate: First candidate", html);
        Assert.Contains("2026-12-01T01:00:00Z", html);
        Assert.Contains("2026-12-01T02:00:00Z", html);
        Assert.Contains("First candidate · 2026-12-01 · 2026-12-01T01:00:00Z · 2026-12-01T02:00:00Z · UTC", WebUtility.HtmlDecode(html));
        Assert.DoesNotContain("Second candidate", html);
        Assert.DoesNotContain("import-candidate-1", html);
        Assert.IsFalse(host.Property<bool>("AllImportConflictsResolved"));

        await host.InvokeAsync("ChooseConflict", "second", "accept-import");
        html = await host.RenderAsync();
        Assert.Contains("Candidate: First candidate", html);
        Assert.IsTrue(host.Property<bool>("AllImportConflictsResolved"));
        Assert.IsFalse(host.Field<Dictionary<string, string>>("importCandidates").Any());
        await host.InvokeAsync("ConfirmImport");
        Assert.IsTrue(requests.Any(path => path.EndsWith("/confirm")));
    }

    [TestMethod]
    public async Task Import_page_preserves_calendar_source_when_starting_preview_but_clears_them_on_trip_or_user_change()
    {
        var requests = new List<string>();
        await using var host = new ImportPageHost("owner", requests);
        await host.RenderAsync();
        await host.InvokeAsync("PreviewImport");
        Assert.Contains("synthetic-calendar", await host.RenderAsync());
        await host.InvokeAsync("PreviewImport");
        Assert.Contains("synthetic-calendar", await host.RenderAsync());
        Assert.Contains("synthetic-source", await host.RenderAsync());
        host.User = "different";
        await host.InvokeAsync("OnParametersSetAsync");
        var html = await host.RenderAsync();
        Assert.DoesNotContain("synthetic-calendar", html);
        Assert.DoesNotContain("synthetic-source", html);
        Assert.DoesNotContain("Preview ready for owner review.", html);
        await host.InvokeAsync("PreviewImport");
        Assert.Contains("synthetic-source", await host.RenderAsync());
        await host.NavigateAsync("other");
        html = await host.RenderAsync();
        Assert.DoesNotContain("synthetic-calendar", html);
        Assert.DoesNotContain("synthetic-source", html);
    }

    [TestMethod]
    public async Task Import_page_discards_stale_preview_confirmation_and_commit_responses()
    {
        foreach (var phase in new[] { "preview", "confirm", "commit" })
        {
            var requests = new List<string>();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var host = new ImportPageHost("owner", requests, pause: async path =>
            {
                if (path.EndsWith("/" + phase))
                {
                    started.TrySetResult();
                    await release.Task;
                }
            });
            await host.RenderAsync();
            if (phase != "preview")
            {
                await host.InvokeAsync("PreviewImport");
                await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
                await host.InvokeAsync("ChooseConflict", "second", "accept-import");
                await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
            }
            if (phase == "commit") await host.InvokeAsync("ConfirmImport");
            var pending = host.InvokeAsync(phase == "preview" ? "PreviewImport" : phase == "confirm" ? "ConfirmImport" : "CommitImport");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (phase == "confirm") host.User = "different";
            else await host.NavigateAsync("other");
            if (phase == "confirm") await host.InvokeAsync("OnParametersSetAsync");
            release.SetResult();
            await pending;
            var html = await host.RenderAsync();
            Assert.DoesNotContain("Preview ready for owner review.", html);
            Assert.DoesNotContain("Import confirmed. Commit is a separate action.", html);
            Assert.DoesNotContain("Import commit completed.", html);
            Assert.DoesNotContain("Draft: draft", html);
            if (phase == "commit")
                Assert.AreEqual(1, requests.Count(path => path == "/api/v1/trips/trip/history"));
        }
    }

    [TestMethod]
    public async Task Import_page_refreshes_itinerary_and_history_for_first_and_repeated_commits()
    {
        foreach (var imported in new[] { true, false })
        {
            var requests = new List<string>();
            await using var host = new ImportPageHost("owner", requests, imported: imported);
            await host.RenderAsync();
            await host.InvokeAsync("PreviewImport");
            await host.InvokeAsync("ChooseConflict", "first", "keep-existing");
            await host.InvokeAsync("ChooseConflict", "second", "accept-import");
            await host.InvokeAsync("ChooseCandidate", "second", "candidate-two");
            await host.InvokeAsync("ConfirmImport");
            Assert.AreEqual(1, requests.Count(path => path == "/api/v1/trips/trip/itinerary"));
            Assert.AreEqual(1, requests.Count(path => path == "/api/v1/trips/trip/history"));
            await host.InvokeAsync("CommitImport");
            Assert.AreEqual(2, requests.Count(path => path == "/api/v1/trips/trip/itinerary"));
            Assert.AreEqual(2, requests.Count(path => path == "/api/v1/trips/trip/history"));
        }
    }

    private static HttpResponseMessage JsonResponse(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static TaskCompletionSource GateEntry(TravelApi api)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(TravelApi).GetEvent("ReconnectWaitEntered", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetAddMethod(true)!.Invoke(api, [new Action<string>(_ => entered.TrySetResult())]);
        return entered;
    }

    private static Login LoginPage(TravelApi api, string token, string name, bool authenticated = false)
    {
        var page = new Login();
        typeof(Login).GetProperty("Api", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, api);
        typeof(Login).GetField("token", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, token);
        typeof(Login).GetField("name", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, name);
        if (authenticated) typeof(Login).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(page, new SessionInfo("synthetic", "synthetic-session", false, "synthetic-csrf"));
        return page;
    }

    private static string ImportDraftResponse(string state, long revision, bool? imported = null, bool candidates = true, string tripId = "trip",
        string draftId = "draft", bool includeCalendar = true, bool includeSource = true) => JsonSerializer.Serialize(new
    {
        draftId, tripId, targetTripId = "trip-target", revision, state,
        calendar = includeCalendar ? "synthetic-calendar" : null, source = includeSource ? "synthetic-source" : null,
        warnings = new[] { "synthetic-warning" },
        sources = new[] { new { id = "source", key = "source-key", reference = "source-reference", type = "fixture", status = "checked", checkedAt = "2026-12-01T12:00:00Z", confidence = 0.9, unknowns = new[] { "missing-seat" } } },
        changes = new[]
        {
            new { kind = "reservations", key = "first", title = "Confirmed stay", status = "confirmed", sourceId = "source", sourceReference = "source-reference", action = "create", duplicateKeys = new[] { "duplicate-key" }, unknowns = new[] { "change-unknown" }, reference = (string?)"synthetic-reference",
                localDate = (string?)"2026-12-01", startsAtUtc = (string?)"2026-12-02T02:00:00Z", endsAtUtc = (string?)"2026-12-02T04:00:00Z", timeZone = (string?)"Asia/Singapore", endLocalDate = (string?)"2026-12-02", recurrence = (string?)"daily", cancellation = (string?)"cancelled", proposed = (object?)null },
            new { kind = "reservations", key = "second", title = "Suggested stay", status = "suggested", sourceId = "source", sourceReference = "source-reference", action = "review", duplicateKeys = Array.Empty<string>(), unknowns = Array.Empty<string>(), reference = (string?)null,
                localDate = (string?)null, startsAtUtc = (string?)null, endsAtUtc = (string?)null, timeZone = (string?)null, endLocalDate = (string?)null, recurrence = (string?)null, cancellation = (string?)null, proposed = (object?)new { localDate = "2026-12-03", timeZone = "UTC" } },
            new { kind = "itinerary", key = "arrival", title = "Synthetic arrival", status = "confirmed", sourceId = "source", sourceReference = "source-reference", action = "create", duplicateKeys = Array.Empty<string>(), unknowns = Array.Empty<string>(), reference = (string?)null,
                localDate = (string?)null, startsAtUtc = (string?)null, endsAtUtc = (string?)null, timeZone = (string?)null, endLocalDate = (string?)null, recurrence = (string?)null, cancellation = (string?)null, proposed = (object?)null }
        },
        conflicts = new[]
        {
            new { id = "first", targetType = "reservation", targetId = "target-one", sourceId = "source", otherSourceId = "other", detail = "Different time", canAcceptImport = false, candidates = Array.Empty<object>() },
            new { id = "second", targetType = "reservation", targetId = "target-two", sourceId = "source", otherSourceId = "other", detail = "Different place", canAcceptImport = true, candidates = candidates ? new object[] {
                new { id = "candidate-one", title = "First candidate", localDate = "2026-12-01", startsAtUtc = "2026-12-01T01:00:00Z", endsAtUtc = "2026-12-01T02:00:00Z", timeZone = "UTC" },
                new { id = "candidate-two", title = "Second candidate", localDate = "2026-12-02", startsAtUtc = "2026-12-02T01:00:00Z", endsAtUtc = "2026-12-02T02:00:00Z", timeZone = "Asia/Singapore" } } : Array.Empty<object>() }
        },
        counts = new { sources = 1, reservations = 2, itinerary = 0, documents = 0, conflicts = 2, duplicates = 1 },
        importId = state == "committed" ? "import" : null, imported,
        duplicates = state == "committed" && imported is false ? 1 : 0, duplicateKeys = new[] { "duplicate-key" }
    });

    [TestMethod]
    public async Task Conflicted_replay_releases_only_the_current_reconnect_gate()
    {
        var js = new PrivateRuntime { Queue = [new("conflict", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), true)] };
        var requests = new List<string>();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            return path == "/api/v1/auth/session"
                ? JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""")
                : JsonResponse("""{"tripId":"trip"}""");
        })) { BaseAddress = new Uri("https://travel.test/") }, js);
        await api.SessionAsync();
        var old = api.BeginReconnect("trip");
        var latest = api.BeginReconnect("trip");
        api.EndReconnect("trip", old);
        var readiness = api.ReadinessAsync("trip");
        Assert.IsFalse(readiness.IsCompleted);
        var checks = 0;
        Assert.AreEqual(409, await api.ReplayAsync("synthetic-user", "trip", false, () => ++checks <= 4));
        Assert.IsFalse(readiness.IsCompleted);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.reconnectReadinessReady"));
        Assert.AreEqual(409, await api.ReplayAsync("synthetic-user", "trip", false, () => true));
        await readiness.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("trip", js.Calls.Single(call => call.Identifier == "Travel.reconnectReadinessReady").Arguments[0]);
        Assert.IsFalse(requests.Any(path => path.EndsWith("/messages", StringComparison.Ordinal)));
        api.EndReconnect("trip", latest);
    }

    [TestMethod]
    public async Task Readiness_waiting_for_reconnect_is_suppressed_when_invalidated()
    {
        var requests = new List<string>();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return JsonResponse("""{"tripId":"trip"}""");
        })) { BaseAddress = new Uri("https://travel.test/") });
        var reconnect = api.BeginReconnect("trip");
        var readiness = api.ReadinessAsync("trip");
        Assert.IsFalse(readiness.IsCompleted);
        api.InvalidateReadiness();
        var result = await readiness.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, result.Status);
        Assert.IsNull(result.Value);
        Assert.IsEmpty(requests);
        api.EndReconnect("trip", reconnect);
        await api.ReadinessAsync("trip");
        CollectionAssert.AreEqual(new[] { "/api/v1/trips/trip/readiness" }, requests);
    }

    [TestMethod]
    public async Task Readiness_denial_waiting_for_reconnect_is_cancelled_by_invalidation()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add(path);
            if (path.EndsWith("/readiness"))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        })) { BaseAddress = new Uri("https://travel.test/") });
        var readiness = api.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        await Task.Delay(150);
        Assert.IsFalse(readiness.IsCompleted);
        api.InvalidateReadiness();
        var result = await readiness.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, result.Status);
        Assert.IsNull(result.Value);
        Assert.IsFalse(calls.Any(path => path == "/api/v1/trips/trip"));
        api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Readiness_invalidation_cancels_a_replacement_reconnect_gate_without_parent_cleanup()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<string>();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            if (path.EndsWith("/readiness", StringComparison.Ordinal))
            {
                started.TrySetResult(Task.CompletedTask);
                return pending.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        })) { BaseAddress = new Uri("https://travel.test/") });
        var readiness = api.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var old = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        await Task.Delay(100);
        var replacement = api.BeginReconnect("trip");
        api.InvalidateReadiness();
        Assert.AreEqual(0, (await readiness.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.IsFalse(requests.Any(path => path == "/api/v1/trips/trip"));
        api.EndReconnect("trip", old);
        api.EndReconnect("trip", replacement);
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
    public async Task Readiness_delayed_denial_rechecks_access_and_preserves_restored_membership(int initial, int parent)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var js = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/readiness"))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}""", (HttpStatusCode)parent));
        })) { BaseAddress = new Uri("https://travel.test/") }, js);
        var readiness = api.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var gate = GateEntry(api);
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)initial));
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(readiness.IsCompleted);
        api.EndReconnect("trip", reconnect);
        var result = await readiness.WaitAsync(TimeSpan.FromSeconds(5));
        if (parent == 200) Assert.AreEqual(initial == 403 ? 0 : 404, result.Status);
        else if (parent == 503) Assert.AreEqual(503, result.Status);
        else Assert.AreEqual(parent, result.AccessStatus);
        if (parent == 200 || parent == 503) Assert.IsFalse(js.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(403, 200)]
    [DataRow(403, 403)]
    [DataRow(403, 404)]
    [DataRow(403, 503)]
    [DataRow(404, 200)]
    [DataRow(404, 401)]
    [DataRow(404, 403)]
    [DataRow(404, 404)]
    [DataRow(404, 503)]
    public async Task Readiness_stale_denial_rechecks_parent_after_same_user_session(int initial, int parent)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var readiness = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
            if (path.EndsWith("/readiness") && ++readiness == 1)
            {
                started.TrySetResult();
                return pending.Task;
            }
            if (path.EndsWith("/readiness")) return Task.FromResult(JsonResponse("""{"tripId":"trip","entryRequirement":"fresh"}"""));
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}""", (HttpStatusCode)parent));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var result = api.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await api.SessionAsync(false);
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)initial));
        var final = await result.WaitAsync(TimeSpan.FromSeconds(5));
        if (parent == 200) Assert.AreEqual("fresh", final.Value?.EntryRequirement);
        else if (parent is 403 or 404) Assert.AreEqual(parent, final.AccessStatus);
        else if (parent == 401) { Assert.AreEqual(401, final.AccessStatus); Assert.AreEqual("revoked", final.Code); }
        else Assert.AreEqual(parent, final.Status);
        Assert.AreEqual(parent is 403 or 404, runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.AreEqual(parent == 401, runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(403, 200)]
    [DataRow(403, 401)]
    [DataRow(403, 403)]
    [DataRow(403, 503)]
    [DataRow(404, 200)]
    [DataRow(404, 401)]
    [DataRow(404, 404)]
    [DataRow(404, 503)]
    public async Task Readiness_stale_denial_waits_for_reconnect_after_same_user_session(int initial, int parent)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var readiness = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
            if (path.EndsWith("/readiness") && ++readiness == 1)
            {
                started.TrySetResult();
                return pending.Task;
            }
            if (path.EndsWith("/readiness")) return Task.FromResult(JsonResponse("""{"tripId":"trip","entryRequirement":"fresh"}"""));
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}""", (HttpStatusCode)parent));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var reconnect = api.BeginReconnect("trip");
        var result = api.ReadinessAsync("trip");
        api.EndReconnect("trip", reconnect);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await api.SessionAsync(false);
        var held = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)initial));
        await Task.Delay(10);
        Assert.IsFalse(result.IsCompleted);
        api.EndReconnect("trip", held);
        var final = await result.WaitAsync(TimeSpan.FromSeconds(5));
        if (parent == 200) Assert.AreEqual("fresh", final.Value?.EntryRequirement);
        else if (parent is 403 or 404) Assert.AreEqual(parent, final.AccessStatus);
        else if (parent == 401) Assert.AreEqual(401, final.AccessStatus);
        else Assert.AreEqual(parent, final.Status);
        Assert.AreEqual(parent is 403 or 404, runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.AreEqual(parent == 401, runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Readiness_denial_invalidated_at_parent_response_never_purges_private_state(bool staleSession)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var readiness = 0;
        TravelApi? api = null;
        api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
            if (path.EndsWith("/readiness") && ++readiness == 1)
            {
                started.TrySetResult();
                return pending.Task;
            }
            api!.InvalidateReadiness();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var result = api.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (staleSession) await api.SessionAsync(false);
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        await Task.Delay(10);
        api.EndReconnect("trip", reconnect);
        Assert.AreEqual(0, (await result.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(true, 503)]
    [DataRow(false, 503)]
    [DataRow(true, 200)]
    [DataRow(false, 200)]
    public async Task Stale_401_revalidates_current_session_and_hides_when_unavailable(bool readiness, int session)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var sessions = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session")
                return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""", ++sessions == 1 ? HttpStatusCode.OK : (HttpStatusCode)session));
            if (path.EndsWith(readiness ? "/readiness" : "/documents"))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("{}"));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var denied = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.TripAccessDenied += (_, access) => denied.TrySetResult(access);
        Task<int> operation = readiness ? Readiness() : Documents();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await api.SessionAsync(false);
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert.AreEqual(session == 200 ? 0 : 401, await operation.WaitAsync(TimeSpan.FromSeconds(5)));
        if (readiness || session == 503) Assert.AreEqual(401, await denied.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        async Task<int> Readiness() => (await api.ReadinessAsync("trip")).Status;
        async Task<int> Documents() => (await api.DocumentsAsync("trip")).Status;
    }

    [TestMethod]
    public async Task Document_denial_hides_access_immediately_without_clearing_a_held_reconnect_queue()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/documents"))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        api.TripAccessDenied += (trip, status) => { if (trip == "trip") notified.TrySetResult(status); };
        var documents = api.DocumentsAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        Assert.AreEqual(403, await notified.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(documents.IsCompleted);
        api.EndReconnect("trip", reconnect);
        var result = await documents.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(403, result.AccessStatus);
        Assert.AreEqual("trip", runtime.Calls.Single(call => call.Identifier == "Travel.forgetTrip").Arguments[0]);
    }

    [TestMethod]
    [DataRow(403, 200)]
    [DataRow(403, 503)]
    [DataRow(404, 200)]
    [DataRow(404, 503)]
    public async Task Documents_delayed_denial_preserves_restored_or_inconclusive_access(int initial, int parent)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/documents"))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}""", (HttpStatusCode)parent));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var documents = api.DocumentsAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var gate = GateEntry(api);
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)initial));
        await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));
        api.EndReconnect("trip", reconnect);
        var result = await documents.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(parent == 200 ? initial == 403 ? 0 : initial : parent, result.Status);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(403, 200)]
    [DataRow(403, 503)]
    public async Task Documents_original_403_during_parent_probe_preserves_restored_or_inconclusive_access(int initial, int parent)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var document = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var documentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/documents"))
            {
                documentStarted.TrySetResult();
                return document.Task;
            }
            if (!started.Task.IsCompleted)
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}""", (HttpStatusCode)parent));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var documents = api.DocumentsAsync("trip");
        await documentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var initialReconnect = api.BeginReconnect("trip");
        document.SetResult(new HttpResponseMessage((HttpStatusCode)initial));
        await Task.Delay(100);
        api.EndReconnect("trip", initialReconnect);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        await Task.Delay(100);
        api.EndReconnect("trip", reconnect);
        var result = await documents.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(parent == 200 ? 0 : parent, result.Status);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.forgetTrip" or "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Delayed_denial_rechecks_a_newer_reconnect_started_during_parent_probe()
    {
        var first = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                started.TrySetResult();
                return first.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}"""));
        })) { BaseAddress = new Uri("https://travel.test/") });
        var reconnect = api.BeginReconnect("trip");
        var denied = api.DelayedDenial("trip", 403);
        api.EndReconnect("trip", reconnect);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var newer = api.BeginReconnect("trip");
        first.SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        await Task.Delay(100);
        Assert.IsFalse(denied.IsCompleted);
        api.EndReconnect("trip", newer);
        var result = await denied.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(result!.IsSuccess);
        Assert.AreEqual(2, requests);
    }

    [TestMethod]
    [DataRow(403)]
    [DataRow(404)]
    public async Task Readiness_delayed_parent_401_does_not_clear_during_a_newer_session_probe(int initial)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerSession = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var sessions = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session")
            {
                if (Interlocked.Increment(ref sessions) == 1) return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
                newerStarted.TrySetResult();
                return newerSession.Task;
            }
            if (path.EndsWith("/readiness", StringComparison.Ordinal))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var readiness = api.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)initial));
        await Task.Delay(100);
        var newer = api.SessionAsync(false);
        await newerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        api.EndReconnect("trip", reconnect);
        Assert.AreEqual(0, (await readiness.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        newerSession.SetResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
        Assert.AreEqual(200, (await newer.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Parent_401_after_a_successful_same_user_refresh_does_not_clear_documents_or_readiness(bool readiness)
    {
        var parent = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var parents = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
            if (path.EndsWith("/readiness", StringComparison.Ordinal) || path.EndsWith("/documents", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (Interlocked.Increment(ref parents) == 1)
            {
                started.TrySetResult();
                return parent.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}"""));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        Task<int> pending = readiness ? Readiness() : Documents();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(200, (await api.SessionAsync(false)).Status);
        parent.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert.AreEqual(readiness ? 404 : 0, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));

        async Task<int> Readiness() => (await api.ReadinessAsync("trip")).Status;
        async Task<int> Documents() => (await api.DocumentsAsync("trip")).Status;
    }

    [TestMethod]
    public async Task Delayed_parent_401_waits_for_a_newer_reconnect_and_rechecks_access()
    {
        var parent = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                started.TrySetResult();
                return parent.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}"""));
        })) { BaseAddress = new Uri("https://travel.test/") });
        var reconnect = api.BeginReconnect("trip");
        var denied = api.DelayedDenial("trip", 403);
        api.EndReconnect("trip", reconnect);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var newer = api.BeginReconnect("trip");
        parent.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await Task.Delay(100);
        Assert.IsFalse(denied.IsCompleted);
        api.EndReconnect("trip", newer);
        Assert.IsTrue((await denied.WaitAsync(TimeSpan.FromSeconds(5)))!.IsSuccess);
        Assert.AreEqual(2, requests);
    }

    [TestMethod]
    public async Task Readiness_stale_success_reissues_a_fresh_read_after_same_user_revalidation()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
            if (Interlocked.Increment(ref reads) == 1)
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"tripId":"trip","entryRequirement":"fresh"}"""));
        })) { BaseAddress = new Uri("https://travel.test/") });
        await api.SessionAsync();
        var readiness = api.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await api.SessionAsync(false);
        pending.SetResult(JsonResponse("""{"tripId":"trip","entryRequirement":"old"}"""));
        Assert.AreEqual("fresh", (await readiness.WaitAsync(TimeSpan.FromSeconds(5))).Value!.EntryRequirement);
        Assert.AreEqual(2, reads);
    }

    [TestMethod]
    public async Task Fresh_readiness_waits_for_current_reconnect_gate_after_stale_success()
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
            if (Interlocked.Increment(ref reads) == 1)
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"tripId":"trip","entryRequirement":"fresh"}"""));
        })) { BaseAddress = new Uri("https://travel.test/") });
        await api.SessionAsync();
        var readiness = api.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        await api.SessionAsync(false);
        pending.SetResult(JsonResponse("""{"tripId":"trip","entryRequirement":"old"}"""));
        await Task.Delay(100);
        Assert.AreEqual(1, reads);
        api.EndReconnect("trip", reconnect);
        Assert.AreEqual("fresh", (await readiness.WaitAsync(TimeSpan.FromSeconds(5))).Value!.EntryRequirement);
        Assert.AreEqual(2, reads);
    }

    [TestMethod]
    [DataRow(403)]
    [DataRow(404)]
    public async Task Documents_stale_trip_denial_hides_provisionally_and_rechecks_parent(int initial)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
            if (path.EndsWith("/documents", StringComparison.Ordinal))
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}"""));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        api.TripAccessDenied += (trip, status) => { if (trip == "trip") notified.TrySetResult(status); };
        var documents = api.DocumentsAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        await api.SessionAsync(false);
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)initial));
        Assert.AreEqual(initial, await notified.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        api.EndReconnect("trip", reconnect);
        var result = await documents.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(initial == 403 ? 0 : 404, result.Status);
        Assert.AreEqual(initial == 404, result.AccessVerified);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(true, 403, 200, false)]
    [DataRow(true, 403, 401, false)]
    [DataRow(true, 403, 403, false)]
    [DataRow(true, 403, 404, false)]
    [DataRow(true, 403, 503, false)]
    [DataRow(true, 404, 200, false)]
    [DataRow(true, 404, 401, false)]
    [DataRow(true, 404, 403, false)]
    [DataRow(true, 404, 404, false)]
    [DataRow(true, 404, 0, false)]
    [DataRow(true, 403, 503, true)]
    [DataRow(true, 404, 403, true)]
    [DataRow(false, 403, 200, false)]
    [DataRow(false, 403, 401, false)]
    [DataRow(false, 403, 403, false)]
    [DataRow(false, 403, 404, false)]
    [DataRow(false, 403, 503, false)]
    [DataRow(false, 404, 200, false)]
    [DataRow(false, 404, 401, false)]
    [DataRow(false, 404, 403, false)]
    [DataRow(false, 404, 404, false)]
    [DataRow(false, 404, 0, false)]
    [DataRow(false, 403, 503, true)]
    [DataRow(false, 404, 403, true)]
    public async Task Stale_checklist_denial_revalidates_same_authorization_and_parent(bool readiness, int initial, int parent, bool held)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var reads = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
            if (path.EndsWith(readiness ? "/readiness" : "/documents", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    started.TrySetResult();
                    return pending.Task;
                }
                return Task.FromResult(JsonResponse("""{"tripId":"trip","entryRequirement":"fresh"}"""));
            }
            if (parent == 0) throw new HttpRequestException("synthetic network failure");
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}""", (HttpStatusCode)parent));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        Task<(int Status, int? Access)> request = readiness ? Readiness() : Documents();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = held ? api.BeginReconnect("trip") : 0;
        await api.SessionAsync(false);
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)initial));
        if (held) { await Task.Delay(100); api.EndReconnect("trip", reconnect); }
        var result = await request.WaitAsync(TimeSpan.FromSeconds(5));
        if (parent == 200)
        {
            Assert.AreEqual(readiness ? 200 : initial == 403 ? 0 : initial, result.Status);
        }
        else if (parent is 401 or 403 or 404)
        {
            Assert.AreEqual(initial, result.Status);
            Assert.AreEqual(parent, result.Access);
        }
        else Assert.AreEqual(parent, result.Status);
        Assert.AreEqual(parent == 401, runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        Assert.AreEqual(parent is 403 or 404, runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));

        async Task<(int, int?)> Readiness() { var value = await api.ReadinessAsync("trip"); return (value.Status, value.AccessStatus); }
        async Task<(int, int?)> Documents() { var value = await api.DocumentsAsync("trip"); return (value.Status, value.AccessStatus); }
    }

    [TestMethod]
    [DataRow(403, 200)]
    [DataRow(403, 403)]
    [DataRow(404, 200)]
    [DataRow(404, 404)]
    public async Task Readiness_parent_denial_rechecks_after_a_same_user_session_started_during_lookup(int denied, int restored)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var parents = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
            if (path.EndsWith("/readiness", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (Interlocked.Increment(ref parents) == 1)
            {
                started.TrySetResult();
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}""", (HttpStatusCode)restored));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var readiness = api.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await api.SessionAsync(false);
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)denied));
        var result = await readiness.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(404, result.Status);
        Assert.AreEqual(restored is 403 or 404 ? restored : null, result.AccessStatus);
        Assert.AreEqual(restored is 403 or 404, runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Readiness_replacement_parent_401_does_not_clear_a_newer_same_user_session()
    {
        var parent = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var parents = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return Task.FromResult(JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""));
            if (path.EndsWith("/readiness", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var count = Interlocked.Increment(ref parents);
            if (count == 1)
            {
                firstStarted.TrySetResult();
                return first.Task;
            }
            if (count == 2)
            {
                started.TrySetResult();
                return parent.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}"""));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var readiness = api.ReadinessAsync("trip");
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        await api.SessionAsync(false);
        first.SetResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        api.EndReconnect("trip", reconnect);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await api.SessionAsync(false);
        parent.SetResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert.AreEqual(404, (await readiness.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(403)]
    [DataRow(404)]
    public async Task Readiness_held_parent_is_suppressed_when_authorization_changes(int parent)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/readiness", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            started.TrySetResult(Task.CompletedTask);
            return pending.Task;
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var readiness = api.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await api.ClearPrivateAsync();
        runtime.Calls.Clear();
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)parent));
        Assert.AreEqual(0, (await readiness.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.forgetTrip"));
    }

    [TestMethod]
    [DataRow(403, 200)]
    [DataRow(403, 503)]
    [DataRow(403, 403)]
    [DataRow(404, 200)]
    [DataRow(404, 503)]
    [DataRow(404, 404)]
    public async Task Documents_parent_denial_rechecks_reconnect_started_during_lookup(int denied, int restored)
    {
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new PrivateRuntime();
        var parents = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/documents", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (Interlocked.Increment(ref parents) == 1)
            {
                started.TrySetResult(Task.CompletedTask);
                return pending.Task;
            }
            return Task.FromResult(JsonResponse("""{"id":"trip","title":"Synthetic"}""", (HttpStatusCode)restored));
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        var documents = api.DocumentsAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        pending.SetResult(new HttpResponseMessage((HttpStatusCode)denied));
        await Task.Delay(100);
        api.EndReconnect("trip", reconnect);
        var result = await documents.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(restored == 503 ? 503 : 404, result.Status);
        Assert.AreEqual(restored == 200, result.AccessVerified);
        Assert.AreEqual(restored is 403 or 404 ? restored : null, result.AccessStatus);
        Assert.AreEqual(restored is 403 or 404, runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
    }

    [TestMethod]
    public async Task Unsupported_only_replay_releases_reconnect_readiness_without_dispatch()
    {
        var runtime = new PrivateRuntime { Queue = [new("unknown", "unsupported", JsonSerializer.SerializeToElement(new { }), false)] };
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
            JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""))) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var reconnect = api.BeginReconnect("trip");
        Assert.AreEqual(0, await api.ReplayAsync("synthetic-user", "trip", current: () => true));
        Assert.IsNull(api.ReconnectWaitAsync("trip"));
        Assert.IsTrue(runtime.Calls.Any(call => call.Identifier == "Travel.dequeue"));
        Assert.IsTrue(runtime.Calls.Any(call => call.Identifier == "Travel.reconnectReadinessReady"));
        api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public void Superseding_reconnect_removes_old_operation_entries()
    {
        var api = new TravelApi(new HttpClient(new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK))) { BaseAddress = new Uri("https://travel.test/") });
        var operations = (System.Collections.Concurrent.ConcurrentDictionary<long, TaskCompletionSource>)typeof(TravelApi)
            .GetField("reconnectOperations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(api)!;
        var old = api.BeginReconnect("trip");
        var prior = api.ReconnectOperationAsync("trip");
        var latest = api.BeginReconnect("trip");
        Assert.IsTrue(prior!.IsCompleted);
        Assert.IsFalse(operations.ContainsKey(old));
        Assert.IsTrue(operations.ContainsKey(latest));
        api.EndReconnect("trip", old);
        Assert.IsNotNull(api.ReconnectOperationAsync("trip"));
        api.EndReconnect("trip", latest);
        Assert.IsEmpty(operations);
    }

    [TestMethod]
    public void Superseding_reconnect_releases_only_the_captured_trip_and_replay()
    {
        var api = new TravelApi(new HttpClient(new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK))) { BaseAddress = new Uri("https://travel.test/") });
        api.SupersedeReconnect("trip");
        var reconnect = api.BeginReconnect("trip");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.TrackReconnectReplay("trip", reconnect, release.Task);
        api.SupersedeReconnect("other");
        Assert.IsNotNull(api.ReconnectOperationAsync("trip"));
        Assert.AreSame(release.Task, api.ReconnectReplayAsync("trip"));
        api.SupersedeReconnect("trip");
        Assert.IsNull(api.ReconnectOperationAsync("trip"));
        Assert.IsNull(api.ReconnectReplayAsync("trip"));
        release.SetResult();
    }

    [TestMethod]
    public async Task Replay_authorization_and_generation_changes_stop_each_pending_mutation_phase()
    {
        var runtime = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""");
            return new HttpResponseMessage(HttpStatusCode.OK);
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        runtime.Queue = [new("queued", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        for (var stop = 1; stop <= 3; stop++)
        {
            var phase = 0;
            var limit = stop;
            Assert.AreEqual(0, await api.ReplayAsync("synthetic-user", "trip", false, () => ++phase <= limit));
        }
        runtime.Queue = [new("unknown", "unknown", JsonSerializer.SerializeToElement(new { }), false)];
        Assert.AreEqual(0, await api.ReplayAsync("synthetic-user", "trip", false, () => true));
        Assert.IsTrue(runtime.Calls.Any(call => call.Identifier == "Travel.dequeue"));
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    public async Task Replay_fences_each_dispatch_boundary_without_releasing_a_newer_reconnect(int stop)
    {
        var runtime = new PrivateRuntime { Queue = [new("queued", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)] };
        var mutations = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session") return JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""");
            Interlocked.Increment(ref mutations);
            return JsonResponse("{}");
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var reconnect = api.BeginReconnect("trip");
        var phase = 0;
        var result = await api.ReplayAsync("synthetic-user", "trip", current: () => ++phase <= stop);
        Assert.AreEqual(stop == 3 ? 0 : 200, result);
        Assert.AreEqual(stop == 3 ? 0 : 1, mutations);
        Assert.AreEqual(stop >= 4, runtime.Calls.Any(call => call.Identifier == "Travel.dequeue"));
        api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    [DataRow(200, false)]
    [DataRow(200, true)]
    [DataRow(403, false)]
    [DataRow(403, true)]
    [DataRow(404, false)]
    [DataRow(404, true)]
    public async Task Replay_missing_message_edit_rechecks_parent_before_dequeue_or_cleanup(int parent, bool clearDenied)
    {
        var runtime = new PrivateRuntime { Queue = [new("edit", "message.edit", JsonSerializer.SerializeToElement(new { message = "message", body = "Synthetic", revision = 2 }), false)] };
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""");
            if (path.EndsWith("/messages/message", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            return JsonResponse("""{"id":"trip","title":"Synthetic"}""", (HttpStatusCode)parent);
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var result = await api.ReplayAsync("synthetic-user", "trip", clearDenied);
        Assert.AreEqual(parent == 200 ? 410 : parent, result);
        Assert.AreEqual(parent == 200, runtime.Calls.Any(call => call.Identifier == "Travel.dequeue"));
        Assert.AreEqual(parent == 404 && clearDenied, runtime.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.clearPrivate" or "Travel.clearQueue"));
    }

    [TestMethod]
    public async Task Replay_stops_when_session_is_revoked_during_a_successful_mutation()
    {
        var runtime = new PrivateRuntime { Queue = [new("queued", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)] };
        TravelApi? api = null;
        api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""");
            if (path.EndsWith("/messages", StringComparison.Ordinal)) api!.ClearPrivateAsync().GetAwaiter().GetResult();
            return JsonResponse("{}");
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        Assert.AreEqual(401, await api.ReplayAsync("synthetic-user", "trip"));
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.dequeue"));
        Assert.IsTrue(runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    [DataRow(200)]
    [DataRow(409)]
    [DataRow(404)]
    public async Task Replay_newer_reconnect_returns_stale_when_private_cleanup_loses_ownership(int status)
    {
        var runtime = new PrivateRuntime { Queue = [new("queued", "message.edit", JsonSerializer.SerializeToElement(new { message = "message", body = "Synthetic", revision = 1 }), false)] };
        TravelApi? api = null;
        api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""");
            if (path.EndsWith("/messages/message"))
            {
                api!.BeginReconnect("trip");
                return JsonResponse("{}", (HttpStatusCode)status);
            }
            return JsonResponse("""{"id":"trip","title":"Synthetic","revision":1}""");
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var reconnect = api.BeginReconnect("trip");
        Assert.AreEqual(0, await api.ReplayAsync("synthetic-user", "trip", current: () => true));
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.dequeue" or "Travel.markConflict" or "Travel.clearQueue" or "Travel.clearPrivate"));
        api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Replay_reconnect_started_during_dispatch_suppresses_private_cleanup()
    {
        var runtime = new PrivateRuntime { Queue = [new("queued", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)] };
        TravelApi? api = null;
        api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""");
            api!.BeginReconnect("trip");
            return JsonResponse("{}");
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        Assert.AreEqual(0, await api.ReplayAsync("synthetic-user", "trip", current: () => true));
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier is "Travel.dequeue" or "Travel.clearPrivate"));
        Assert.IsNotNull(api.ReconnectOperationAsync("trip"));
    }

    [TestMethod]
    public async Task Manual_replay_rechecks_reconnect_admission_after_queue_read()
    {
        var runtime = new PrivateRuntime { Queue = [new("queued", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)] };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Pause = async identifier =>
        {
            if (identifier == "Travel.queue" && !started.Task.IsCompleted)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        var mutations = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session") return JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""");
            mutations++;
            return JsonResponse("{}");
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var replay = api.ReplayAsync("synthetic-user", "trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reconnect = api.BeginReconnect("trip");
        release.SetResult();
        Assert.AreEqual(0, await replay.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(0, mutations);
        api.EndReconnect("trip", reconnect);
    }

    [TestMethod]
    public async Task Replay_unavailable_private_queue_is_not_treated_as_empty()
    {
        var runtime = new PrivateRuntime { QueueUnavailable = true };
        var api = new TravelApi(new HttpClient(new StubHandler((_, _) => JsonResponse("{}"))) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        Assert.AreEqual(-1, await api.ReplayAsync("synthetic-user", "trip", current: () => true));
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.reconnectReadinessReady"));
    }

    [TestMethod]
    public async Task Replay_obsolete_403_never_clears_a_newer_reconnect_queue()
    {
        var runtime = new PrivateRuntime { Queue = [new("queued", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)] };
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
            request.RequestUri!.AbsolutePath == "/api/v1/auth/session" ? JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""") :
                new HttpResponseMessage(HttpStatusCode.Forbidden))) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var current = true;
        runtime.Pause = identifier =>
        {
            if (identifier == "Travel.measure") current = false;
            return Task.CompletedTask;
        };
        var result = await api.ReplayAsync("synthetic-user", "trip", false, () => current);
        Assert.AreEqual(0, result);
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.clearQueue"));
    }

    [TestMethod]
    public async Task Replay_403_does_not_clear_queue_when_reconnect_changes_while_authorization_gate_is_held()
    {
        var runtime = new PrivateRuntime { Queue = [new("queued", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)] };
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SemaphoreSlim? gate = null;
        var api = new TravelApi(new HttpClient(new StubHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session") return JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""");
            await gate!.WaitAsync();
            started.TrySetResult(Task.CompletedTask);
            await release.Task;
            gate.Release();
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        })) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        gate = (SemaphoreSlim)typeof(TravelApi).GetField("authorizationGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(api)!;
        await api.SessionAsync();
        var old = api.BeginReconnect("trip");
        var replay = api.ReplayAsync("synthetic-user", "trip", current: () => true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var newer = api.BeginReconnect("trip");
        release.SetResult();
        Assert.AreEqual(0, await replay.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(runtime.Calls.Any(call => call.Identifier == "Travel.clearQueue"));
        api.EndReconnect("trip", old);
        api.EndReconnect("trip", newer);
    }

    [TestMethod]
    public async Task Document_denial_revalidates_authorization_before_private_cleanup()
    {
        var runtime = new PrivateRuntime();
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith("/documents") ? new HttpResponseMessage(HttpStatusCode.Unauthorized) :
                JsonResponse("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}"""))) { BaseAddress = new Uri("https://travel.test/") }, runtime);
        await api.SessionAsync();
        var result = await api.DocumentsAsync("trip");
        Assert.AreEqual(401, result.Status);
        Assert.AreEqual(401, result.AccessStatus);
        Assert.IsTrue(runtime.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
    }

    [TestMethod]
    public async Task Replay_and_template_send_cover_missing_runtime_session_mismatch_and_error_envelopes()
    {
        var offline = new TravelApi(new HttpClient(new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") })) { BaseAddress = new Uri("https://travel.test/") });
        Assert.AreEqual(0, await offline.ReplayAsync("synthetic-user", "trip"));
        Assert.IsFalse(await offline.QueueMessageAsync("synthetic-user", "trip", "message", "Synthetic", "key"));
        Assert.IsNull(await offline.InvitationTokenAsync());
        await offline.ForgetInvitationAsync();
        Assert.AreEqual("synthetic-slug", new TripSummary("trip", "synthetic-slug", null, 1, "viewer").Name);
        Assert.AreEqual("Conflicted", ReadinessEvidence.Label("conflicted"));
        Assert.AreEqual("Stale", ReadinessEvidence.Label("stale"));
        Assert.AreEqual("unverified", ReadinessEvidence.DocumentStatus(new TravelDocument("id", "key", "Synthetic document", null, "confirmed", null, null, "suggested", null)));
        Assert.Contains("travel.jamula.net", new TravelApi(new HttpClient()).DocumentUrl("trip", "key"));
        Assert.Contains("/api/mcp", new TravelApi(new HttpClient { BaseAddress = new Uri("https://example.azurestaticapps.net/") }).McpEndpoint);
        Assert.Contains("/mcp", new TravelApi(new HttpClient { BaseAddress = new Uri("https://travel.test/") }).McpEndpoint);
        Assert.Contains("travel.jamula.net", new TravelApi(new HttpClient()).FeedbackEndpoint);
        Assert.EndsWith("/signin", new TravelApi(new HttpClient()).OidcSignInEndpoint);
        var seen = false;
        offline.SessionRevoked += () => seen = true;
        offline.NotifySessionRevoked();
        Assert.IsTrue(seen);

        var js = new PrivateRuntime();
        var sessionCalls = 0;
        var api = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session")
            {
                sessionCalls++;
                var body = sessionCalls == 1 ? """{"csrfToken":"synthetic-csrf"}""" : """{"userId":"other","csrfToken":"synthetic-csrf"}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"itinerary":[{"id":"entry","key":"key","title":"Synthetic","kind":"activity","status":"unverified","dateOnly":true,"day":"2027-04-02","position":1,"revision":1}]}""", Encoding.UTF8, "application/json") };
        })) { BaseAddress = new Uri("https://travel.test/") }, js);
        var session = await api.SessionAsync();
        Assert.IsNull(session.Value!.UserId);
        Assert.AreEqual("synthetic-csrf", session.Value.CsrfToken);
        js.Queue = [new("key", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        Assert.AreEqual(401, await api.ReplayAsync("synthetic-user", "trip"));

        js.Queue = [new("key", "unknown", JsonSerializer.SerializeToElement(new { }), false)];
        var authorized = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path == "/api/v1/auth/session" ? """{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""" : """{"id":"trip","title":"Synthetic","revision":1,"role":"editor"}""";
            return new HttpResponseMessage(path.EndsWith("/messages/message") ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        })) { BaseAddress = new Uri("https://travel.test/") }, js);
        Assert.AreEqual(0, await authorized.ReplayAsync("synthetic-user", "trip"));
        Assert.IsTrue(js.Calls.Any(call => call.Identifier == "Travel.dequeue"));
        js.Calls.Clear();
        js.Queue = [new("edit", "message.edit", JsonSerializer.SerializeToElement(new { message = "message", body = "Synthetic", revision = 2 }), false)];
        Assert.AreEqual(410, await authorized.ReplayAsync("synthetic-user", "trip"));
        js.Calls.Clear();
        js.Queue = [new("missing", "message", JsonSerializer.SerializeToElement(new { kind = "message", body = "Synthetic" }), false)];
        var removed = new TravelApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"error":{"message":"Synthetic mutation failure"}}""", Encoding.UTF8, "application/json") };
        })) { BaseAddress = new Uri("https://travel.test/") }, js);
        Assert.AreEqual(404, await removed.ReplayAsync("synthetic-user", "trip", false));
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new TravelApi(new HttpClient(new StubHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/readiness")) { started.TrySetResult(); await release.Task; }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tripId":"trip"}""", Encoding.UTF8, "application/json") };
        })) { BaseAddress = new Uri("https://travel.test/") });
        var first = slow.ReadinessAsync("trip");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = slow.ReadinessAsync("trip");
        Assert.AreSame(first, second);
        var other = slow.ReadinessAsync("other");
        release.SetResult();
        await Task.WhenAll(first, other);
        Assert.AreEqual(200, (await other).Status);

        var templates = new TemplateApi(new HttpClient(new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/auth/session") return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"message":"Synthetic session failure"}""", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.OK);
        })) { BaseAddress = new Uri("https://travel.test/") });
        var denied = await templates.CreateTripAsync(new { title = "Synthetic trip" });
        Assert.AreEqual(401, denied.Status);
        Assert.AreEqual("Synthetic session failure", denied.Error);

        var envelope = 0;
        var client = new TemplateApi(new HttpClient(new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/session")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(envelope == 0 ? """{"userId":"synthetic-user"}""" : """{"userId":"synthetic-user","csrfToken":"synthetic-csrf"}""", Encoding.UTF8, "application/json") };
            if (request.RequestUri.AbsolutePath == "/api/v1/trips/dashboard") throw new TaskCanceledException("timeout");
            envelope++;
            var body = envelope switch
            {
                1 => """{"message":"Synthetic top-level failure"}""",
                2 => """{"error":{"message":"Synthetic nested failure"}}""",
                3 => """{"error":{}}""",
                4 => "not-json",
                _ => "{}"
            };
            var status = envelope == 5 ? HttpStatusCode.OK : HttpStatusCode.BadRequest;
            if (envelope == 6) throw new HttpRequestException("offline");
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, envelope == 4 ? "text/plain" : "application/json") };
        })) { BaseAddress = new Uri("https://travel.test/") });
        var missingCsrf = await client.CreateTripAsync(new { title = "Synthetic trip" });
        Assert.AreEqual(400, missingCsrf.Status);
        Assert.AreEqual("Synthetic top-level failure", missingCsrf.Error);
        Assert.AreEqual("Synthetic nested failure", (await client.CreateTripAsync(new { title = "Synthetic trip" })).Error);
        Assert.AreEqual("The request could not be completed.", (await client.CreateTripAsync(new { title = "Synthetic trip" })).Error);
        Assert.AreEqual("The request could not be completed.", (await client.CreateTripAsync(new { title = "Synthetic trip" })).Error);
        Assert.AreEqual(200, (await client.CreateTripAsync(new { title = "Synthetic trip" })).Status);
        Assert.AreEqual(0, (await client.CreateTripAsync(new { title = "Synthetic trip" })).Status);
        Assert.AreEqual(0, (await client.DashboardAsync()).Status);
    }

    private sealed class ImportPageHost : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly HtmlRenderer renderer;
        private readonly ImportActivator activator = new();
        private readonly PrivateRuntime runtime = new();
        private Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent? root;
        public string? User { get; set; } = "owner";
        public string Role { get; set; }
        public int PreviewStatus { get; set; } = 200;
        public string PreviewDraftId { get; set; } = "draft";
        public long PreviewRevision { get; set; } = 1;
        public bool IncludePreviewCalendar { get; set; } = true;
        public bool IncludePreviewSource { get; set; } = true;
        public int ConfirmationStatus { get; set; }
        public int CommitStatus { get; set; } = 200;
        public string CommitState { get; set; } = "committed";
        public int SessionStatus { get; set; } = 200;
        public int TripStatus { get; set; } = 200;
        public int CapabilityStatus { get; set; } = 200;
        public bool CapabilityAvailable { get; set; } = true;
        public int ItineraryStatus { get; set; } = 200;
        public int HistoryStatus { get; set; } = 200;
        public string ItineraryTitle { get; set; } = "Synthetic itinerary";
        public string HistoryAction { get; set; } = "synthetic-history";
        public OfflineItinerary? CachedItinerary { get => runtime.CachedItinerary; set => runtime.CachedItinerary = value; }

        public ImportPageHost(string role, List<string> requests, int confirmationStatus = 200, bool imported = false, bool candidates = true, Func<string, Task>? pause = null)
        {
            Role = role;
            ConfirmationStatus = confirmationStatus;
            var handler = new StubHandler(async (request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                requests.Add(path);
                if (pause is not null) await pause(path);
                var tripId = path.Split('/').Length > 4 ? path.Split('/')[4] : "trip";
                var responseStatus = path == "/api/v1/auth/session" ? SessionStatus :
                    path == "/api/v1/trips/" + tripId ? TripStatus :
                    path.EndsWith("/capability") ? CapabilityStatus :
                    path.EndsWith("/itinerary") ? ItineraryStatus :
                    path.EndsWith("/history") ? HistoryStatus :
                    path.EndsWith("/preview") ? PreviewStatus :
                    path.EndsWith("/confirm") ? ConfirmationStatus :
                    path.EndsWith("/commit") ? CommitStatus : 200;
                if (responseStatus == 0) throw new HttpRequestException("synthetic network failure");
                var response = responseStatus != 200 ? """{"error":{"message":"access or revision failure"}}""" :
                    path == "/api/v1/auth/session" ? JsonSerializer.Serialize(new { userId = User, csrfToken = "synthetic-csrf" }) :
                    path == "/api/v1/trips/" + tripId ? JsonSerializer.Serialize(new { id = tripId, title = "Synthetic", role = Role, revision = 1 }) :
                    path.EndsWith("/capability") ? JsonSerializer.Serialize(new { available = CapabilityAvailable }) :
                    path.EndsWith("/itinerary") ? JsonSerializer.Serialize(new { itinerary = new[] { new { title = ItineraryTitle, day = "2026-12-01", status = "suggested" } } }) :
                    path.EndsWith("/messages") ? """{"messages":[],"suggestions":[]}""" :
                    path.EndsWith("/history") ? JsonSerializer.Serialize(new { history = new[] { new { id = "history", action = HistoryAction, createdAt = "2026-12-01" } } }) :
                    path.EndsWith("/conflicts") ? """{"conflicts":[]}""" :
                    path.EndsWith("/reservation-editor") ? """{"reservations":[],"conflicts":[]}""" :
                    path.EndsWith("/preview") ? ImportDraftResponse("draft", PreviewRevision, candidates: candidates, tripId: tripId,
                        draftId: PreviewDraftId, includeCalendar: IncludePreviewCalendar, includeSource: IncludePreviewSource) :
                    path.EndsWith("/confirm") ? ImportDraftResponse("confirmed", 2, candidates: candidates, tripId: tripId) :
                    path.EndsWith("/commit") ? ImportDraftResponse(CommitState, CommitState == "rolled_back" ? 4 : 2, imported, candidates, tripId) :
                    ImportDraftResponse("committed", 2, imported, candidates, tripId);
                return JsonResponse(response, (HttpStatusCode)responseStatus);
            });
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton<IJSRuntime>(runtime);
            collection.AddSingleton<IComponentActivator>(activator);
            collection.AddSingleton(new TravelApi(new HttpClient(handler) { BaseAddress = new Uri("https://travel.test/") }, runtime));
            services = collection.BuildServiceProvider();
            renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        }

        public async Task<string> RenderAsync()
        {
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                root ??= await renderer.RenderComponentAsync<Trip>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Id"] = "trip" }));
                return root.Value.ToHtmlString();
            });
        }

        public Task InvokeAsync(string method, params object?[] arguments) => renderer.Dispatcher.InvokeAsync(async () =>
        {
            var result = typeof(Trip).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(item => item.Name == method && item.GetParameters().Length == arguments.Length).Invoke(activator.Instance, arguments);
            if (result is Task task) await task;
            typeof(Trip).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(activator.Instance, null);
        });

        public T Property<T>(string name) => (T)typeof(Trip).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(activator.Instance)!;

        public T Field<T>(string name) => (T)typeof(Trip).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(activator.Instance)!;

        public void SetField(string name, object? value) => renderer.Dispatcher.InvokeAsync(() =>
        {
            typeof(Trip).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(activator.Instance, value);
            typeof(Trip).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(activator.Instance, null);
        }).GetAwaiter().GetResult();

        public Task NavigateAsync(string trip) => renderer.Dispatcher.InvokeAsync(async () =>
        {
            typeof(Trip).GetProperty("Id")!.SetValue(activator.Instance, trip);
            await InvokeAsync("OnParametersSetAsync");
        });

        public async ValueTask DisposeAsync()
        {
            await renderer.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private sealed class ImportActivator : IComponentActivator
    {
        public Trip? Instance { get; private set; }
        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)Activator.CreateInstance(componentType)!;
            if (component is Trip trip) Instance = trip;
            return component;
        }
    }

    private sealed class PrivateRuntime : IJSRuntime
    {
        public List<(string Identifier, object?[] Arguments)> Calls { get; } = [];
        public QueuedMutation[] Queue { get; set; } = [];
        public OfflineItinerary? CachedItinerary { get; set; }
        public bool ForgetSucceeds { get; set; } = true;
        public bool QueueUnavailable { get; set; }
        public Func<string, Task>? Pause { get; set; }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            if (Pause is not null) await Pause(identifier);
            if (identifier == "Travel.forgetTrip" && typeof(TValue) == typeof(bool)) return (TValue)(object)ForgetSucceeds;
            if (identifier == "Travel.queue" && QueueUnavailable) return default!;
            if (identifier == "Travel.queue" && typeof(TValue) == typeof(QueuedMutation[])) return (TValue)(object)Queue;
            if (identifier == "Travel.itinerary" && CachedItinerary is not null && typeof(TValue) == typeof(OfflineItinerary)) return (TValue)(object)CachedItinerary;
            return default!;
        }
    }

#pragma warning disable BL0006
    private sealed class ReadinessRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        private readonly Dictionary<int, DietaryTransferReadiness> components = [];
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw exception;
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public int Mount()
        {
            var component = (DietaryTransferReadiness)InstantiateComponent(typeof(DietaryTransferReadiness));
            var id = AssignRootComponentId(component);
            components[id] = component;
            return id;
        }
        public Task Render(int id, Func<string, int, Task> accessDenied) => RenderRootComponentAsync(id,
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["TripId"] = "trip", ["AccessDenied"] = accessDenied }));
        public bool HasText(int id, string text) => Frames(id).Any(frame =>
            frame.FrameType == RenderTreeFrameType.Text && frame.TextContent == text ||
            frame.FrameType == RenderTreeFrameType.Markup && frame.MarkupContent.Contains(text, StringComparison.Ordinal));
        public string Text(int id) => string.Concat(Frames(id).Where(frame => frame.FrameType is RenderTreeFrameType.Text or RenderTreeFrameType.Markup)
            .Select(frame => frame.FrameType == RenderTreeFrameType.Text ? frame.TextContent : frame.MarkupContent));
        public CancellationTokenSource Deadline(int id) => (CancellationTokenSource)typeof(DietaryTransferReadiness)
            .GetField("deadline", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(components[id])!;
        public bool DeadlineFired(int id) => (bool)typeof(DietaryTransferReadiness)
            .GetField("deadlineFired", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(components[id])!;
        public void ElapseWatchedDeadline(int id) => typeof(DietaryTransferReadiness)
            .GetField("watchedDeadline", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(components[id], (Stopwatch.GetTimestamp() - Stopwatch.Frequency, TimeSpan.FromSeconds(1)));
        public Task Invoke(int id, string name, params object?[] args) => Dispatcher.InvokeAsync(async () =>
        {
            var method = typeof(DietaryTransferReadiness).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(item => item.Name == name && item.GetParameters().Length == args.Length);
            var result = method.Invoke(components[id], args);
            if (result is Task task) await task;
            typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(components[id], null);
        });
        public Task Retry(int id)
        {
            var frames = Frames(id);
            for (var index = 0; index < frames.Length; index++)
            {
                var frame = frames[index];
                if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button") continue;
                var contents = frames.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                if (!contents.Any(item => item.FrameType == RenderTreeFrameType.Text && item.TextContent == "Retry dietary and transfer options" ||
                    item.FrameType == RenderTreeFrameType.Markup && item.MarkupContent.Contains("Retry dietary and transfer options", StringComparison.Ordinal))) continue;
                var handler = contents.TakeWhile(item => item.FrameType == RenderTreeFrameType.Attribute).Single(item => item.AttributeName == "onclick");
                return DispatchEventAsync(handler.AttributeEventHandlerId, null, new MouseEventArgs());
            }
            throw new InvalidOperationException("No readiness retry button found.");
        }
        private RenderTreeFrame[] Frames(int id)
        {
            var frames = GetCurrentRenderTreeFrames(id);
            return frames.Array.Take(frames.Count).ToArray();
        }
    }
#pragma warning restore BL0006

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond;
        public StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> response) : this((request, token) => Task.FromResult(response(request, token))) { }
        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) { respond = response; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }

    private sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }
}
