using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Web;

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
        Assert.IsFalse(js.Calls.Any(call => call.Identifier == "Travel.forgetTrip"));
        tripStatus = HttpStatusCode.NotFound;
        var denied = await api.ReadinessAsync("missing");
        Assert.AreEqual(404, denied.Status);
        Assert.AreEqual(404, denied.AccessStatus);
        Assert.AreEqual("missing", js.Calls.Single(call => call.Identifier == "Travel.forgetTrip").Arguments[0]);
        response = HttpStatusCode.Unauthorized;
        var revoked = await api.ReadinessAsync("revoked");
        Assert.AreEqual(401, revoked.Status);
        Assert.AreEqual(401, revoked.AccessStatus);
        Assert.IsTrue(js.Calls.Any(call => call.Identifier == "Travel.clearPrivate"));
        response = HttpStatusCode.Forbidden;
        var forbidden = await api.ReadinessAsync("forbidden");
        Assert.AreEqual(403, forbidden.Status);
        Assert.AreEqual(403, forbidden.AccessStatus);
        Assert.IsFalse(js.Calls.Any(call => call.Identifier is "Travel.saveItinerary" or "Travel.enqueue"));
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

    private sealed class PrivateRuntime : IJSRuntime
    {
        public List<(string Identifier, object?[] Arguments)> Calls { get; } = [];
        public QueuedMutation[] Queue { get; set; } = [];
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            if (identifier == "Travel.queue" && typeof(TValue) == typeof(QueuedMutation[])) return ValueTask.FromResult((TValue)(object)Queue);
            return ValueTask.FromResult(default(TValue)!);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request, cancellationToken));
    }

    private sealed class AsyncStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }
}
