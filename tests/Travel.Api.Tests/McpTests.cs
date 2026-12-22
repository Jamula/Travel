using System.Collections.Concurrent;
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
public sealed class McpTests
{
    [TestMethod]
    public async Task Protocol_is_authenticated_and_discovers_schemas()
    {
        await using var host = await Host.Start();
        var anonymous = await host.Rpc(null, "tools/list", new { });
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.Status);
        Assert.AreEqual(1, anonymous.Body.GetProperty("id").GetInt32());
        Assert.AreEqual(-32001, anonymous.Body.GetProperty("error").GetProperty("code").GetInt32());
        var owner = await host.Bootstrap();
        var init = await host.Rpc(owner, "initialize", new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "test", version = "1" } });
        Assert.AreEqual(HttpStatusCode.OK, init.Status);
        Assert.AreEqual("2025-11-25", init.Body.GetProperty("result").GetProperty("protocolVersion").GetString());
        var list = await host.Rpc(owner, "tools/list", new { });
        Assert.AreEqual(HttpStatusCode.OK, list.Status);
        var tools = list.Body.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        Assert.AreEqual(6, tools.Length);
        Assert.IsTrue(tools.Any(tool => tool.GetProperty("name").GetString() == "travel.external_action" &&
            tool.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean() &&
            tool.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Any(value => value.GetString() == "approvalId")));
        var feedback = tools.Single(tool => tool.GetProperty("name").GetString() == "travel.send_feedback");
        Assert.IsFalse(feedback.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Any(value => value.GetString() == "tripId"));
        Assert.IsTrue(feedback.GetProperty("inputSchema").GetProperty("properties").GetProperty("publish").GetProperty("const").GetBoolean());
        Assert.IsTrue(feedback.GetProperty("annotations").GetProperty("openWorldHint").GetBoolean());
        Assert.AreEqual(HttpStatusCode.Accepted, (await host.Rpc(owner, "notifications/initialized", new { }, notification: true)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(owner, "ping", new { })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Rpc(owner, "not_a_method", new { })).Status);
        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, (await host.Send("GET", "/mcp", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(owner, "tools/list", new { }, "/api/v1/mcp")).Status);
        await host.Gateway.Query(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "migrations", "0005_m05.sql")), [], default);
    }

    [TestMethod]
    public async Task Feedback_requires_explicit_publication_consent_and_never_attaches_trip_data()
    {
        await using var host = await Host.Start(feedback: true);
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "read");
        var args = new { kind = "Feature", title = "Synthetic feedback", details = "Synthetic public feedback details.", publish = false };
        var denied = await host.Tool(grant, "travel.send_feedback", args);
        Assert.AreEqual(HttpStatusCode.BadRequest, denied.Status);
        Assert.IsTrue(denied.Body.GetProperty("error").GetProperty("message").GetString()!.Contains("publish=true", StringComparison.Ordinal));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Tool(grant, "travel.send_feedback",
            new { kind = "Feature", title = "Synthetic feedback", details = "Synthetic public feedback details.", publish = true, tripId = owner.Trip })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Tool(grant, "travel.send_feedback",
            new { kind = "Feature", title = "x", details = "Synthetic public feedback details.", publish = true })).Status);
        Assert.AreEqual(0, host.Feedback.Calls.Count);
        var sent = await host.Tool(grant, "travel.send_feedback",
            new { kind = "Feature", title = "Synthetic feedback", details = "Synthetic public feedback details.", publish = true });
        Assert.AreEqual(HttpStatusCode.OK, sent.Status);
        Assert.AreEqual("https://github.com/Jamula/Travel/issues/42", sent.Structured.GetProperty("issueUrl").GetString());
        Assert.AreEqual(1, host.Feedback.Calls.Count);
        Assert.AreEqual("https://api.github.com/repos/Jamula/Travel/issues", host.Feedback.Calls[0]);
        var issue = host.Feedback.Issue;
        Assert.AreEqual("[User feedback] [Feature] Synthetic feedback", issue.GetProperty("title").GetString());
        var body = issue.GetProperty("body").GetString()!;
        StringAssert.Contains(body, "authenticated Jamula Travel MCP feedback");
        Assert.IsFalse(body.Contains(owner.Trip, StringComparison.Ordinal));
        Assert.IsFalse(body.Contains(owner.UserId, StringComparison.Ordinal));
        Assert.IsFalse(body.Contains(grant.Token, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Feedback_is_available_to_viewers_but_revoked_membership_and_missing_GitHub_fail_closed()
    {
        await using var host = await Host.Start(feedback: true);
        var owner = await host.Bootstrap();
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var grant = await host.Grant(viewer, owner.Trip, "read");
        var args = new { kind = "General", title = "Viewer feedback", details = "Synthetic feedback from a viewer.", publish = true };
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(grant, "travel.send_feedback", args)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{viewer.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.send_feedback", args)).Status);
        Assert.AreEqual(1, host.Feedback.Calls.Count);
        await using var unavailable = await Host.Start();
        var other = await unavailable.Bootstrap();
        var failure = await unavailable.Tool(other, "travel.send_feedback", args);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failure.Status);
        StringAssert.Contains(failure.Body.GetProperty("error").GetProperty("message").GetString()!, "https://github.com/Jamula/Travel/issues/new");
        Assert.AreEqual(0, unavailable.Feedback.Calls.Count);
    }

    [TestMethod]
    public async Task Authentication_runs_before_client_controlled_transport_checks()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        host.Gateway.Statements.Clear();
        using var invalid = await host.Send("POST", "/mcp", owner, new { jsonrpc = "2.0", id = 1, method = "ping" }, contentType: "text/plain");
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.IsTrue(host.Gateway.Statements.Contains(Sql.Session));
        host.Gateway.Statements.Clear();
        using var unsupported = await host.Send("POST", "/mcp", owner, new { jsonrpc = "2.0", id = 1, method = "ping" }, accept: "text/plain");
        Assert.AreEqual(HttpStatusCode.NotAcceptable, unsupported.StatusCode);
        Assert.IsTrue(host.Gateway.Statements.Contains(Sql.Session));
        using var revoked = await host.Send("POST", "/api/v1/auth/logout", owner);
        Assert.AreEqual(HttpStatusCode.OK, revoked.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(owner, "ping", new { })).Status);
    }

    [TestMethod]
    public async Task Trip_role_scope_and_session_revocation_are_enforced_on_every_call()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other");
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var grant = await host.Grant(owner, owner.Trip, "read");
        var wrong = await host.Tool(grant, "travel.get_trip", new { tripId = other });
        Assert.AreEqual(HttpStatusCode.Forbidden, wrong.Status);
        Assert.IsFalse(wrong.Body.GetRawText().Contains("other", StringComparison.Ordinal));
        var outsider = await host.Tool(viewer, "travel.get_trip", new { tripId = other });
        var unknown = await host.Tool(viewer, "travel.get_trip", new { tripId = Guid.NewGuid().ToString() });
        Assert.AreEqual(HttpStatusCode.NotFound, outsider.Status);
        Assert.AreEqual(outsider.Body.GetProperty("error").GetRawText(), unknown.Body.GetProperty("error").GetRawText());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(viewer, "travel.get_trip", new { tripId = owner.Trip })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.update_trip",
            new { tripId = owner.Trip, title = "No", revision = 1, idempotencyKey = "read-only" })).Status);
        var viewerGrant = await host.Grant(viewer, owner.Trip, "write");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(viewerGrant, "travel.update_trip",
            new { tripId = owner.Trip, title = "No", revision = 1, idempotencyKey = "viewer-write" })).Status);
        var edit = await host.Grant(editor, owner.Trip, "write");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(edit, "travel.update_trip",
            new { tripId = owner.Trip, title = "Editor title", revision = 1, idempotencyKey = "editor-write" })).Status);
        var remove = await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{editor.UserId}", owner);
        Assert.AreEqual(HttpStatusCode.OK, remove.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Tool(edit, "travel.update_trip",
            new { tripId = owner.Trip, title = "No", revision = 2, idempotencyKey = "removed" })).Status);
        var revoke = await host.Send("DELETE", $"/mcp/authorizations/{grant.Id}", owner);
        Assert.AreEqual(HttpStatusCode.OK, revoke.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Tool(grant, "travel.get_trip", new { tripId = owner.Trip })).Status);
        var expiry = await host.Grant(owner, owner.Trip, "read", 60);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Tool(expiry, "travel.get_trip", new { tripId = owner.Trip })).Status);
        var fresh = await host.Grant(owner, owner.Trip, "read");
        await host.Send("POST", "/api/v1/auth/logout", owner);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Tool(fresh, "travel.get_trip", new { tripId = owner.Trip })).Status);
    }

    [TestMethod]
    public async Task Writes_replay_once_conflict_on_changed_payload_and_require_revision()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "write");
        var args = new { tripId = owner.Trip, title = "Changed", revision = 1, idempotencyKey = "change" };
        var first = await host.Tool(grant, "travel.update_trip", args);
        Assert.AreEqual(HttpStatusCode.OK, first.Status);
        Assert.AreEqual(2, first.Structured.GetProperty("revision").GetInt32());
        var retry = await host.Tool(grant, "travel.update_trip", args);
        Assert.AreEqual(first.Structured.GetRawText(), retry.Structured.GetRawText());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Tool(grant, "travel.update_trip",
            new { tripId = owner.Trip, title = "Different", revision = 1, idempotencyKey = "change" })).Status);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Tool(grant, "travel.update_trip",
            new { tripId = owner.Trip, title = "Stale", revision = 1, idempotencyKey = "stale" })).Status);
        var audits = await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='trip.edit'", [owner.Trip], default);
        Assert.AreEqual(1, audits.First!.Value.Number("n"));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Tool(grant, "travel.update_trip",
            new { tripId = owner.Trip, title = "Bad", revision = 2, idempotencyKey = "bad", extra = "not allowed" })).Status);
    }

    [TestMethod]
    public async Task External_actions_need_exact_live_approval_and_retries_do_not_repeat_effect_or_audit()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "write");
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var editorGrant = await host.Grant(editor, owner.Trip, "write");
        var args = new { tripId = owner.Trip, action = "booking", target = "hotel-A", approvalId = Guid.NewGuid().ToString(), idempotencyKey = "effect" };
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action", args)).Status);
        Assert.AreEqual(0, host.Fake.Calls);
        var approval = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "booking", target = "hotel-B", idempotencyKey = "approve" });
        var id = approval.Structured.GetProperty("approvalId").GetString()!;
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-A", approvalId = id, idempotencyKey = "effect" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "payment", target = "hotel-B", approvalId = id, idempotencyKey = "effect" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(editorGrant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-B", approvalId = id, idempotencyKey = "effect" })).Status);
        Assert.AreEqual(0, host.Fake.Calls);
        host.Fake.FailOnce = true;
        var exact = new { tripId = owner.Trip, action = "booking", target = "hotel-B", approvalId = id, idempotencyKey = "effect" };
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Tool(grant, "travel.external_action", exact)).Status);
        var retried = await host.Tool(grant, "travel.external_action", exact);
        Assert.AreEqual(HttpStatusCode.OK, retried.Status);
        Assert.IsTrue(retried.Structured.GetProperty("simulated").GetBoolean());
        Assert.AreEqual(1, host.Fake.Calls);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-B", approvalId = id, idempotencyKey = "new-key" })).Status);
        Assert.AreEqual(1, host.Fake.Calls);
        var effects = await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_effects WHERE trip_id=?", [owner.Trip], default);
        var audits = await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='mcp.external_action'", [owner.Trip], default);
        Assert.AreEqual(1, effects.First!.Value.Number("n"));
        Assert.AreEqual(1, audits.First!.Value.Number("n"));
        var expired = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "payment", target = "hotel-C", idempotencyKey = "expires" });
        host.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "payment", target = "hotel-C", approvalId = expired.Structured.GetProperty("approvalId").GetString(), idempotencyKey = "expired-effect" })).Status);
        Assert.AreEqual(1, host.Fake.Calls);
    }

    [TestMethod]
    public async Task Suggestions_are_sourced_distinct_from_confirmation_and_never_mutate()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "read");
        var empty = await host.Tool(grant, "travel.suggest_itinerary", new { tripId = owner.Trip });
        Assert.AreEqual("unverified", empty.Structured.GetProperty("status").GetString());
        Assert.AreEqual(HttpStatusCode.Created, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner,
            new { fixture = "SG-TEST" })).StatusCode);
        var sourced = await host.Tool(grant, "travel.suggest_itinerary", new { tripId = owner.Trip });
        Assert.AreEqual("suggested", sourced.Structured.GetProperty("status").GetString());
        Assert.IsFalse(sourced.Structured.GetProperty("confirmed").GetBoolean());
        var suggestions = sourced.Structured.GetProperty("suggestions");
        Assert.IsTrue(suggestions.GetArrayLength() > 0);
        Assert.IsFalse(suggestions[0].GetProperty("confirmed").GetBoolean());
        Assert.IsFalse(string.IsNullOrWhiteSpace(suggestions[0].GetProperty("sourceReference").GetString()));
        var reservations = await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reservations", owner);
        var data = await reservations.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(data.GetProperty("reservations").EnumerateArray().Any(item => item.GetProperty("status").GetString() == "confirmed"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.approve_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel", idempotencyKey = "suggestion" })).Status);
        Assert.AreEqual(0, host.Fake.Calls);
    }

    [TestMethod]
    public async Task Concurrent_replay_and_revocation_cannot_duplicate_a_mutation()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "write");
        var approval = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "seat_change", target = "seat-A", idempotencyKey = "approval" });
        var args = new { tripId = owner.Trip, action = "seat_change", target = "seat-A", approvalId = approval.Structured.GetProperty("approvalId").GetString(), idempotencyKey = "same" };
        var requests = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => host.Tool(grant, "travel.external_action", args)));
        Assert.IsTrue(requests.All(response => response.Status == HttpStatusCode.OK));
        Assert.AreEqual(1, requests.Select(response => response.Structured.GetProperty("effectId").GetString()).Distinct().Count());
        Assert.AreEqual(1, host.Fake.Calls);
        await host.Send("DELETE", $"/mcp/authorizations/{grant.Id}", owner);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Tool(grant, "travel.external_action", args)).Status);
        Assert.AreEqual(1, host.Fake.Calls);
    }

    [TestMethod]
    public async Task Rejection_invalidates_exact_pending_approval_and_new_approval_can_follow()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "write");
        var approval = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "payment", target = "hotel", idempotencyKey = "pending" });
        var id = approval.Structured.GetProperty("approvalId").GetString()!;
        var rejection = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "payment", target = "hotel", approved = false, idempotencyKey = "reject" });
        Assert.AreEqual("rejected", rejection.Structured.GetProperty("decision").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "payment", target = "hotel", approvalId = id, idempotencyKey = "effect" })).Status);
        Assert.AreEqual(0, host.Fake.Calls);
        var newApproval = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "payment", target = "hotel", idempotencyKey = "new" });
        var newId = newApproval.Structured.GetProperty("approvalId").GetString()!;
        Assert.AreNotEqual(id, newId);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "payment", target = "hotel", approvalId = newId, idempotencyKey = "effect" })).Status);
        Assert.AreEqual(1, host.Fake.Calls);
    }

    [TestMethod]
    public async Task Telemetry_contains_only_fixed_operations_and_outcomes()
    {
        var metrics = new ConcurrentBag<string>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == Observability.Source && instrument.Name.StartsWith("travel.mcp.", StringComparison.Ordinal))
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
        {
            foreach (var tag in tags) metrics.Add($"{tag.Key}={tag.Value}");
        });
        meter.Start();
        var activities = new ConcurrentBag<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "mcp.request")
                    foreach (var tag in activity.TagObjects) activities.Add($"{tag.Key}={tag.Value}");
            }
        };
        ActivitySource.AddActivityListener(listener);
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "write");
        await host.Tool(grant, "travel.update_trip", new { tripId = owner.Trip, title = "SENTINEL-PRIVATE", revision = 1, idempotencyKey = "SENTINEL-KEY" });
        await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "booking", target = "SENTINEL-TARGET", idempotencyKey = "SENTINEL-APPROVAL" });
        Assert.IsTrue(metrics.Any(value => value == "operation=travel.update_trip"));
        Assert.IsTrue(metrics.Any(value => value == "outcome=approved"));
        Assert.IsTrue(activities.Any(value => value == "operation=travel.approve_action"));
        Assert.IsTrue(activities.Any(value => value == "outcome=ok"));
        Assert.IsFalse(metrics.Concat(activities).Any(value => value.Contains("SENTINEL", StringComparison.Ordinal) || value.Contains(owner.Trip, StringComparison.Ordinal) || value.Contains(grant.Token, StringComparison.Ordinal)));
    }

    private sealed class Fake : IMcpExternalAction
    {
        private int calls;
        public int Calls => calls;
        public bool FailOnce { get; set; }
        public Task ExecuteAsync(string tripId, string action, string target, string effectId, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            if (FailOnce) { FailOnce = false; throw new TimeoutException(); }
            return Task.CompletedTask;
        }
    }

    private sealed class FeedbackHandler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public JsonElement Issue { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri!.AbsoluteUri);
            Issue = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            return new(HttpStatusCode.Created) { Content = JsonContent.Create(new { html_url = "https://github.com/Jamula/Travel/issues/42" }) };
        }
    }

    private sealed class FeedbackClientFactory(FeedbackHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record Session(string UserId, string Token, string Csrf, string Trip);
    private sealed record Grant(string Id, string Token);
    private sealed record Response(HttpStatusCode Status, JsonElement Body)
    {
        public JsonElement Structured => Body.GetProperty("result").GetProperty("structuredContent");
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        public TestGateway Gateway { get; }
        public TestClock Clock { get; }
        public Fake Fake { get; }
        public FeedbackHandler Feedback { get; }
        private Host(WebApplication app, TestGateway gateway, TestClock clock, Fake fake, FeedbackHandler feedback)
        { this.app = app; client = app.GetTestClient(); Gateway = gateway; Clock = clock; Fake = fake; Feedback = feedback; }

        public static async Task<Host> Start(bool feedback = false)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
                ["Travel:AllowedOrigins:0"] = "https://travel.test",
                ["Travel:FeedbackGitHubToken"] = feedback ? "synthetic-github-feedback-token" : null
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.AddMcp();
            var gateway = new TestGateway();
            await gateway.Query(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "migrations", "0005_m05.sql")), [], default);
            var clock = new TestClock();
            var fake = new Fake();
            var feedbackHandler = new FeedbackHandler();
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.RemoveAll<TimeProvider>(); builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.RemoveAll<IMcpExternalAction>(); builder.Services.AddSingleton<IMcpExternalAction>(fake);
            builder.Services.RemoveAll<IHttpClientFactory>(); builder.Services.AddSingleton<IHttpClientFactory>(new FeedbackClientFactory(feedbackHandler));
            var app = builder.Build();
            app.UseTravelApi();
            app.MapMcp();
            await app.StartAsync();
            return new Host(app, gateway, clock, fake, feedbackHandler);
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await response.Content.ReadFromJsonAsync<JsonElement>(), response);
        }

        public async Task<Session> User(string name, string role, Session owner, string trip)
        {
            var invite = await Send("POST", "/api/v1/auth/invites", owner, new { tripId = trip, role });
            var invitation = await invite.Content.ReadFromJsonAsync<JsonElement>();
            var response = await Send("POST", "/api/v1/auth/accept-invite", null, new { token = invitation.GetProperty("token").GetString(), displayName = name });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await response.Content.ReadFromJsonAsync<JsonElement>(), response);
        }

        public async Task<string> Create(Session owner, string slug)
        {
            var response = await Send("POST", "/api/v1/trips", owner, new { title = slug, slug });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }

        public async Task<Grant> Grant(Session session, string trip, string scope, int? seconds = null)
        {
            var response = await Send("POST", "/mcp/authorizations", session, new { tripId = trip, scope, expiresInSeconds = seconds });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            return new(result.GetProperty("id").GetString()!, result.GetProperty("token").GetString()!);
        }

        public Task<Response> Tool(object? auth, string name, object args) => Rpc(auth, "tools/call", new { name, arguments = args });

        public async Task<Response> Rpc(object? auth, string method, object parameters, string path = "/mcp", bool notification = false)
        {
            object request = notification ? new { jsonrpc = "2.0", method, @params = parameters } : new { jsonrpc = "2.0", id = 1, method, @params = parameters };
            using var response = await Send("POST", path, auth, request);
            if (response.StatusCode == HttpStatusCode.Accepted) return new(response.StatusCode, default);
            return new(response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }

        public async Task<HttpResponseMessage> Send(string method, string path, object? auth, object? body = null, bool bootstrap = false,
            string? contentType = null, string? accept = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = contentType is null ? JsonContent.Create(body) : new StringContent("{}", System.Text.Encoding.UTF8, contentType);
            if (accept is not null) request.Headers.Add("Accept", accept);
            if (auth is Session session)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            if (auth is Grant grant) request.Headers.Add("Authorization", $"Bearer {grant.Token}");
            request.Headers.Add("Origin", "https://travel.test");
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-bootstrap-secret-for-test-only-0001");
            return await client.SendAsync(request);
        }

        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("userId").GetString()!, cookie.Split(';')[0].Split('=', 2)[1],
                body.GetProperty("csrfToken").GetString()!, body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            Gateway.Dispose();
        }
    }
}
