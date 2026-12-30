using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class ApiTests
{
    private const string Secret = "synthetic-bootstrap-secret-for-test-only-0001";
    private const string Origin = "https://travel.test";

    [TestMethod]
    public async Task Bootstrap_default_trip_uses_neutral_starter_labels()
    {
        using var factory = new Factory();
        var response = await Send(factory, "POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic owner" }, secret: Secret);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var owner = await Body(response);
        var trip = await Body(await Send(factory, "GET", $"/api/v1/trips/{owner.Get("tripId")}", Session(factory, owner)));
        Assert.AreEqual("Starter trip", trip.Get("title"));
        Assert.AreEqual("starter", trip.Get("slug"));
    }

    [TestMethod]
    public async Task Bootstrap_anonymous_and_invalid_probes_never_reveal_owner_state_or_mutate()
    {
        using var factory = new Factory();
        var anonymous = await Send(factory, "GET", "/api/v1/auth/session");
        var unsupported = await Send(factory, "GET", "/api/v1/auth/bootstrap");
        var invalid = await Send(factory, "POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic owner" }, secret: "wrong");
        var invalidName = await Send(factory, "POST", "/api/v1/auth/bootstrap", body: new { displayName = "" }, secret: Secret);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, unsupported.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, invalid.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, invalidName.StatusCode);
        Assert.AreEqual("forbidden", (await Body(invalid)).GetProperty("error").Get("code"));
        Assert.AreEqual(0, factory.Gateway.Statements.Count);
        var owner = await Bootstrap(factory);
        var session = Session(factory, owner);
        var current = await Send(factory, "GET", "/api/v1/auth/session", session);
        Assert.AreEqual(HttpStatusCode.OK, current.StatusCode);
        Assert.IsTrue((await Body(current)).GetProperty("isOwner").GetBoolean());
        var ownerCount = (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM users WHERE is_owner=1", [], default)).First!.Value.Number("count");
        var statements = factory.Gateway.Statements.Count;
        var anonymousAgain = await Send(factory, "GET", "/api/v1/auth/session");
        var unsupportedAgain = await Send(factory, "GET", "/api/v1/auth/bootstrap");
        var invalidAgain = await Send(factory, "POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic second" }, secret: "wrong");
        var invalidNameAgain = await Send(factory, "POST", "/api/v1/auth/bootstrap", body: new { displayName = "" }, secret: Secret);
        Assert.AreEqual(anonymous.StatusCode, anonymousAgain.StatusCode);
        Assert.AreEqual(unsupported.StatusCode, unsupportedAgain.StatusCode);
        Assert.AreEqual(invalid.StatusCode, invalidAgain.StatusCode);
        Assert.AreEqual(invalidName.StatusCode, invalidNameAgain.StatusCode);
        Assert.AreEqual(statements, factory.Gateway.Statements.Count);
        Assert.AreEqual(1L, ownerCount);
        Assert.AreEqual(1L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM users WHERE is_owner=1", [], default)).First!.Value.Number("count"));
    }

    [TestMethod]
    public async Task Bootstrap_duplicate_returns_conflict_without_replacing_the_owner_or_recovery()
    {
        using var factory = new Factory();
        var owner = await Bootstrap(factory);
        var session = Session(factory, owner);
        var duplicate = await Send(factory, "POST", "/api/v1/auth/bootstrap",
            body: new { displayName = "Synthetic second", tripTitle = "Synthetic second trip", tripSlug = "different-slug" }, secret: Secret);
        Assert.AreEqual(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.AreEqual("conflict", (await Body(duplicate)).GetProperty("error").Get("code"));
        Assert.IsFalse(duplicate.Headers.Contains("Set-Cookie"));
        Assert.AreEqual(1L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM users WHERE is_owner=1", [], default)).First!.Value.Number("count"));
        Assert.AreEqual(1L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM trips", [], default)).First!.Value.Number("count"));
        Assert.AreEqual(1L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM recovery_tokens", [], default)).First!.Value.Number("count"));
        var current = await Send(factory, "GET", "/api/v1/auth/session", session);
        Assert.AreEqual(HttpStatusCode.OK, current.StatusCode);
        Assert.AreEqual(owner.Get("userId"), (await Body(current)).Get("userId"));
        var recovery = await Send(factory, "POST", "/api/v1/auth/recovery", body: new { token = owner.Get("recoveryToken") });
        Assert.AreEqual(HttpStatusCode.OK, recovery.StatusCode);
        Assert.AreEqual(owner.Get("userId"), (await Body(recovery)).Get("userId"));
    }

    [TestMethod]
    public async Task Bootstrap_reserved_slug_returns_conflict_without_creating_an_owner_or_recovery()
    {
        using var factory = new Factory();
        var trip = TokenService.NewId();
        var now = Http.Stamp(factory.Clock.GetUtcNow());
        await factory.Gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES (?,?,?,?,?)",
            [trip, "reserved", "Synthetic reserved trip", now, now], default);
        var conflict = await Send(factory, "POST", "/api/v1/auth/bootstrap",
            body: new { displayName = "Synthetic owner", tripSlug = "reserved" }, secret: Secret);
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.AreEqual("conflict", (await Body(conflict)).GetProperty("error").Get("code"));
        Assert.IsFalse(conflict.Headers.Contains("Set-Cookie"));
        Assert.AreEqual(0L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM users WHERE is_owner=1", [], default)).First!.Value.Number("count"));
        Assert.AreEqual(0L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM sessions", [], default)).First!.Value.Number("count"));
        Assert.AreEqual(0L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM recovery_tokens", [], default)).First!.Value.Number("count"));
        Assert.AreEqual(0L, (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM auth_commands", [], default)).First!.Value.Number("count"));
        var owner = await Bootstrap(factory);
        Assert.IsTrue((await Body(await Send(factory, "GET", "/api/v1/auth/session", Session(factory, owner)))).GetProperty("isOwner").GetBoolean());
    }

    [TestMethod]
    public async Task Bootstrap_invite_roles_session_reuse_and_revocation()
    {
        using var factory = new Factory();
        var owner = await Bootstrap(factory);
        var trip = owner.Get("tripId");
        var ownerSession = Session(factory, owner);
        Assert.AreEqual(HttpStatusCode.OK, (await Send(factory, "GET", $"/api/v1/trips/{trip}", ownerSession)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Send(factory, "GET", "/api/v1/health", ownerSession)).StatusCode);
        var invite = await Invite(factory, ownerSession, trip, "editor");
        var editor = await Redeem(factory, invite.Get("token"), "Synthetic editor");
        var editorSession = Session(factory, editor);
        Assert.AreEqual(HttpStatusCode.OK, (await Send(factory, "GET", $"/api/v1/trips/{trip}", editorSession)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Send(factory, "GET", $"/api/v1/trips/{trip}", editorSession)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Send(factory, "PATCH", $"/api/v1/trips/{trip}/content", editorSession, new { title = "Synthetic title", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "GET", $"/api/v1/trips/{trip}/members", editorSession)).StatusCode);
        var viewerInvite = await Invite(factory, ownerSession, trip, "viewer");
        var viewer = Session(factory, await Redeem(factory, viewerInvite.Get("token"), "Synthetic viewer"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "PATCH", $"/api/v1/trips/{trip}/content", viewer, new { title = "Denied", revision = 2 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "POST", "/api/v1/auth/invites", viewer, new { tripId = trip, role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Send(factory, "POST", $"/api/v1/trips/{trip}/sessions/{editor.Get("sessionId")}/revoke", ownerSession, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(factory, "GET", $"/api/v1/trips/{trip}", editorSession)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Send(factory, "POST", "/api/v1/auth/logout", viewer, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(factory, "GET", $"/api/v1/trips/{trip}", viewer)).StatusCode);
    }

    [TestMethod]
    public async Task Security_fail_closed_and_private_documents()
    {
        using var factory = new Factory();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(factory, "GET", "/api/v1/trips")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(factory, "GET", "/api/v1/health")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(factory, "GET", $"/api/v1/trips/{Guid.NewGuid()}/documents/opaque")).StatusCode);
        var owner = await Bootstrap(factory);
        var session = Session(factory, owner);
        var trip = owner.Get("tripId");
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(factory, "GET", $"/api/v1/trips/{Guid.NewGuid()}", session)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "POST", "/api/v1/auth/invites", session, new { tripId = trip, role = "viewer" }, origin: "https://wrong.test")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "POST", "/api/v1/auth/invites", session, new { tripId = trip, role = "viewer" }, csrf: false)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "POST", "/api/v1/auth/invites", session, new { tripId = trip, role = "viewer" }, origin: "")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "POST", "/api/v1/auth/invites", session, new { tripId = trip, role = "viewer" }, csrf: true, csrfValue: "wrong")).StatusCode);
        var invite = await Invite(factory, session, trip, "viewer");
        var viewer = Session(factory, await Redeem(factory, invite.Get("token"), "Synthetic reader"));
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/trips/{trip}/documents/opaque")
        { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("synthetic")) };
        request.Headers.Add("Origin", Origin);
        request.Headers.Add(Http.CsrfHeader, session.Csrf);
        request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
        using var client = factory.Client();
        Assert.AreEqual(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
        Assert.AreEqual("synthetic", await (await Send(factory, "GET", $"/api/v1/trips/{trip}/documents/opaque", viewer)).Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(factory, "GET", $"/api/v1/trips/{Guid.NewGuid()}/documents/opaque", viewer)).StatusCode);
        var denied = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/trips/{trip}/documents/opaque")
        { Content = new ByteArrayContent([1]) };
        denied.Headers.Add("Origin", Origin);
        denied.Headers.Add(Http.CsrfHeader, viewer.Csrf);
        denied.Headers.Add("Cookie", $"{Http.SessionCookie}={viewer.Token}; {Http.CsrfCookie}={viewer.Csrf}");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.SendAsync(denied)).StatusCode);
    }

    [TestMethod]
    public async Task Invites_expire_and_are_single_use_and_recovery_is_owner_verified()
    {
        using var factory = new Factory();
        var owner = await Bootstrap(factory);
        var session = Session(factory, owner);
        var trip = owner.Get("tripId");
        var expired = await Invite(factory, session, trip, "viewer");
        factory.Clock.Advance(TimeSpan.FromMinutes(61));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "POST", "/api/v1/auth/accept-invite", body: new { token = expired.Get("token"), displayName = "Synthetic" })).StatusCode);
        var invite = await Invite(factory, session, trip, "viewer");
        await Redeem(factory, invite.Get("token"), "Synthetic member");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "POST", "/api/v1/auth/accept-invite", body: new { token = invite.Get("token"), displayName = "Synthetic" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "POST", "/api/v1/auth/recovery", body: new { token = TokenService.NewToken() })).StatusCode);
        var recovery = await Send(factory, "POST", "/api/v1/auth/recovery", body: new { token = owner.Get("recoveryToken") });
        Assert.AreEqual(HttpStatusCode.OK, recovery.StatusCode);
        var recovered = await Body(recovery);
        Assert.AreNotEqual(owner.Get("recoveryToken"), recovered.Get("recoveryToken"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(factory, "GET", $"/api/v1/trips/{trip}", session)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Send(factory, "GET", $"/api/v1/trips/{trip}", Session(factory, recovered))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "POST", "/api/v1/auth/recovery", body: new { token = owner.Get("recoveryToken") })).StatusCode);
    }

    [TestMethod]
    public async Task Membership_isolation_last_owner_and_revision()
    {
        using var factory = new Factory();
        var owner = await Bootstrap(factory);
        var session = Session(factory, owner);
        var trip = owner.Get("tripId");
        var otherTrip = TokenService.NewId();
        var otherUser = TokenService.NewId();
        var now = Http.Stamp(factory.Clock.GetUtcNow());
        await factory.Gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES (?,?,0,?)", [otherUser, "Synthetic other", now], default);
        await factory.Gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES (?,?,?,?,?)", [otherTrip, "other-family", "Synthetic other", now, now], default);
        await factory.Gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES (?,?, 'owner',?)", [otherTrip, otherUser, now], default);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(factory, "GET", $"/api/v1/trips/{otherTrip}", session)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(factory, "DELETE", $"/api/v1/trips/{trip}/members/{owner.Get("userId")}", session)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(factory, "PUT", $"/api/v1/trips/{trip}/members/{owner.Get("userId")}", session, new { role = "viewer" })).StatusCode);
        var invite = await Invite(factory, session, trip, "editor");
        var member = await Redeem(factory, invite.Get("token"), "Synthetic member");
        var memberSession = Session(factory, member);
        Assert.AreEqual(HttpStatusCode.OK, (await Send(factory, "PUT", $"/api/v1/trips/{trip}/members/{member.Get("userId")}", session, new { role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(factory, "PATCH", $"/api/v1/trips/{trip}/content", memberSession, new { title = "No", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Send(factory, "PATCH", $"/api/v1/trips/{trip}/content", session, new { title = "Stale", revision = 9 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Send(factory, "DELETE", $"/api/v1/trips/{trip}/members/{member.Get("userId")}", session)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Send(factory, "GET", $"/api/v1/trips/{trip}", memberSession)).StatusCode);
        Assert.AreEqual(0, (await Body(await Send(factory, "GET", "/api/v1/trips", memberSession))).GetProperty("trips").GetArrayLength());
    }

    [TestMethod]
    public async Task Migration_repeatability_failure_and_safe_gateway_contract()
    {
        using var factory = new Factory();
        factory.Gateway.Migrate();
        factory.Gateway.Migrate();
        var owner = await Bootstrap(factory);
        var trip = owner.Get("tripId");
        var session = Session(factory, owner);
        var count = (await factory.Gateway.Query("SELECT COUNT(*) AS count FROM schema_migrations", [], default)).First!.Value.Number("count");
        long[] baseline = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        var migrations = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "migrations"), "*.sql")
            .Select(file => long.Parse(Path.GetFileName(file).Split('_')[0], System.Globalization.CultureInfo.InvariantCulture)).Order().ToArray();
        Assert.AreEqual(migrations.Length, migrations.Distinct().Count());
        var expected = migrations.Concat(baseline).Distinct().Order().ToArray();
        Assert.AreEqual((long)expected.Length, count);
        var versions = (await factory.Gateway.Query("SELECT version FROM schema_migrations ORDER BY version", [], default)).Rows
            .Select(row => row.Number("version")).ToArray();
        CollectionAssert.AreEqual(expected, versions);
        var tokenHash = (await factory.Gateway.Query("SELECT token_hash FROM sessions", [], default)).First!.Value.Text("token_hash");
        Assert.AreNotEqual(session.Token, tokenHash);
        var command = (await factory.Gateway.Query("SELECT display_name, session_hash, recovery_hash FROM auth_commands", [], default)).First!.Value;
        Assert.IsNull(command.OptionalText("display_name"));
        Assert.IsNull(command.OptionalText("session_hash"));
        Assert.IsNull(command.OptionalText("recovery_hash"));
        factory.Gateway.Available = false;
        var failed = await Send(factory, "GET", $"/api/v1/trips/{trip}", session);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        StringAssert.Contains(await failed.Content.ReadAsStringAsync(), "unavailable");
        var handler = new StubHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri(TravelOptions.DefaultGateway) };
        var gateway = new WorkerGateway(http);
        await gateway.Query("SELECT ? AS value", ["sentinel"], default);
        Assert.AreEqual("http://travel-data.internal/query", handler.Url);
        Assert.AreEqual("""{"sql":"SELECT ? AS value","params":["sentinel"]}""", handler.Body);
        await gateway.Health(default);
        Assert.AreEqual("http://travel-data.internal/health", handler.Url);
        await gateway.PutDocument("opaque.key", [1, 2], default);
        Assert.AreEqual("http://travel-data.internal/documents/opaque.key", handler.Url);
        Assert.AreEqual("application/octet-stream", handler.ContentType);
        Assert.IsNull(await gateway.GetDocument("missing", default));
    }

    [TestMethod]
    public async Task Public_health_checks_the_gateway_without_requiring_a_session()
    {
        using var factory = new Factory();
        using var client = factory.Client();
        var response = await client.GetAsync("/healthz");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("no-store", response.Headers.CacheControl!.ToString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("/api/healthz")).StatusCode);
        factory.Gateway.Available = false;
        response = await client.GetAsync("/healthz");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void Configuration_requires_a_bootstrap_secret()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = "" });
        builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
        using var services = builder.Services.BuildServiceProvider();
        var error = Assert.ThrowsExactly<OptionsValidationException>(() => services.GetRequiredService<IOptions<TravelOptions>>().Value);
        Assert.IsTrue(error.Failures.Any(failure => failure.Contains("Travel:BootstrapSecret", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Telemetry_is_safe_and_propagates_w3c_context()
    {
        using var factory = new Factory();
        var owner = await Bootstrap(factory);
        var session = Session(factory, owner);
        var trip = owner.Get("tripId");
        var activities = new ConcurrentQueue<Activity>();
        var metrics = new ConcurrentQueue<(string Name, string? Operation)>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is Observability.Source or "Microsoft.AspNetCore" or "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => activities.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(activityListener);
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == Observability.Source) listener.EnableMeasurementEvents(instrument);
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            string? operation = null;
            foreach (var tag in tags) if (tag.Key == "operation") operation = tag.Value?.ToString();
            metrics.Enqueue((instrument.Name, operation));
        });
        meterListener.Start();
        using var client = factory.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/trips/{trip}?token=sentinel-token&name=sentinel-name");
        request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
        request.Headers.Add("traceparent", "00-11111111111111111111111111111111-2222222222222222-01");
        var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(activities.Any(activity => activity.Source.Name == Observability.Source && activity.OperationName == "http.request" &&
            activity.TraceId.ToString() == "11111111111111111111111111111111"));
        var sanitizer = new SafeActivityProcessor();
        foreach (var activity in activities)
        {
            sanitizer.OnEnd(activity);
            var content = activity.DisplayName + string.Join("|", activity.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"));
            Assert.IsFalse(content.Contains("sentinel", StringComparison.OrdinalIgnoreCase), content);
            Assert.IsFalse(content.Contains(trip, StringComparison.OrdinalIgnoreCase), content);
            Assert.IsFalse(content.Contains(session.Token, StringComparison.OrdinalIgnoreCase), content);
        }
        Assert.IsTrue(metrics.Any(metric => metric.Name == "travel.request.count" && metric.Operation == "trip.read"));
        Assert.IsTrue(factory.Logs.Any(log => log.Contains("trip.read", StringComparison.Ordinal)));
        Assert.IsFalse(factory.Logs.Any(log => log.Contains("sentinel", StringComparison.OrdinalIgnoreCase) || log.Contains(session.Token, StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Concurrent_invite_replay_and_disposable_backup_restore()
    {
        using var factory = new Factory();
        var owner = await Bootstrap(factory);
        var session = Session(factory, owner);
        var trip = owner.Get("tripId");
        var invite = await Invite(factory, session, trip, "viewer");
        var attempts = await Task.WhenAll(
            Send(factory, "POST", "/api/v1/auth/accept-invite", body: new { token = invite.Get("token"), displayName = "Synthetic first" }),
            Send(factory, "POST", "/api/v1/auth/accept-invite", body: new { token = invite.Get("token"), displayName = "Synthetic second" }));
        Assert.AreEqual(1, attempts.Count(result => result.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, attempts.Count(result => result.StatusCode == HttpStatusCode.Forbidden));
        using var restored = new TestGateway();
        factory.Gateway.BackupTo(restored);
        var access = (await restored.Query(Sql.Session, [TokenService.Hash(session.Token), Http.Stamp(factory.Clock.GetUtcNow())], default)).First;
        Assert.AreEqual(owner.Get("userId"), access!.Value.Text("user_id"));
        var trips = await restored.Query(Sql.Trips, [owner.Get("userId")], default);
        Assert.AreEqual(trip, trips.First!.Value.Text("id"));
        var hashes = await restored.Query("SELECT token_hash FROM sessions", [], default);
        Assert.IsFalse(hashes.Rows.Any(row => row.Text("token_hash") == session.Token));
    }

    [TestMethod]
    public async Task Gateway_spans_share_trace_and_never_contain_document_keys()
    {
        var handler = new StubHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri(TravelOptions.DefaultGateway) };
        var gateway = new WorkerGateway(http);
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => spans.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(listener);
        using var parent = new Activity("synthetic-edge").SetIdFormat(ActivityIdFormat.W3C).Start();
        await gateway.Query("SELECT ? AS value", ["sentinel-token"], default);
        await gateway.Health(default);
        await gateway.PutDocument("sentinel-document", [1], default);
        await gateway.GetDocument("sentinel-document", default);
        parent.Stop();
        var data = spans.Where(activity => activity.OperationName == "data.gateway").ToArray();
        Assert.AreEqual(4, data.Length);
        Assert.IsTrue(data.All(activity => activity.TraceId == parent.TraceId));
        Assert.IsTrue(data.All(activity => !string.Join("|", activity.TagObjects).Contains("sentinel", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Document_existence_uses_escaped_HEAD_and_records_safe_outcomes()
    {
        var handler = new StubHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri(TravelOptions.DefaultGateway) };
        var gateway = new WorkerGateway(http);
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => spans.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(listener);
        using var parent = new Activity("synthetic-document-existence").SetIdFormat(ActivityIdFormat.W3C).Start();
        handler.Status = HttpStatusCode.NoContent;
        Assert.IsTrue(await gateway.DocumentExists("private key/part?", default));
        Assert.AreEqual("HEAD", handler.Method);
        Assert.AreEqual("http://travel-data.internal/documents/private%20key%2Fpart%3F", handler.Url);
        handler.Status = HttpStatusCode.NotFound;
        Assert.IsFalse(await gateway.DocumentExists("missing", default));
        handler.Status = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.DocumentExists("private failure", default));
        handler.Throw = true;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => gateway.DocumentExists("private transport", default));
        parent.Stop();
        var data = spans.Where(activity => activity.OperationName == "data.gateway" && activity.GetTagItem("operation") as string == "document_exists").ToArray();
        CollectionAssert.AreEqual(new[] { "ok", "not_found", "failure", "failure" }, data.Select(activity => activity.GetTagItem("outcome") as string).ToArray());
        Assert.IsTrue(data.All(activity => activity.TraceId == parent.TraceId));
        Assert.IsTrue(data.All(activity => !string.Join("|", activity.TagObjects).Contains("private", StringComparison.Ordinal)));
    }

    private static async Task<JsonElement> Bootstrap(Factory factory)
    {
        var response = await Send(factory, "POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic owner", tripTitle = "Synthetic trip", tripSlug = "synthetic" }, secret: Secret);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return await Body(response);
    }

    private static async Task<JsonElement> Invite(Factory factory, SessionData session, string trip, string role)
    {
        var response = await Send(factory, "POST", "/api/v1/auth/invites", session, new { tripId = trip, role });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return await Body(response);
    }

    private static async Task<JsonElement> Redeem(Factory factory, string token, string name)
    {
        var response = await Send(factory, "POST", "/api/v1/auth/accept-invite", body: new { token, displayName = name });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return await Body(response);
    }

    private static SessionData Session(Factory factory, JsonElement element) => new(element.Get("sessionId"), element.Get("csrfToken"), element.Get("userId"), factory.Sessions[element.Get("sessionId")]);

    private static async Task<HttpResponseMessage> Send(Factory factory, string method, string path, SessionData? session = null, object? body = null,
        string origin = Origin, bool csrf = true, string? csrfValue = null, string? secret = null)
    {
        using var client = factory.Client();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (origin.Length != 0) request.Headers.Add("Origin", origin);
        if (session is not null)
        {
            request.Headers.Add("Cookie", $"{Http.SessionCookie}={factory.Sessions[session.Id]}; {Http.CsrfCookie}={session.Csrf}");
            if (csrf) request.Headers.Add(Http.CsrfHeader, csrfValue ?? session.Csrf);
        }
        if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            foreach (var cookie in cookies)
                if (cookie.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal))
                {
                    var value = cookie.Split(';')[0].Split('=', 2)[1];
                    if (session is not null) factory.Sessions[session.Id] = value;
                    else
                    {
                        var data = await response.Content.ReadAsStringAsync();
                        if (data.StartsWith("{", StringComparison.Ordinal))
                        {
                            using var json = JsonDocument.Parse(data);
                            if (json.RootElement.TryGetProperty("sessionId", out var id)) factory.Sessions[id.GetString()!] = value;
                        }
                    }
                }
        return response;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonElement>());

    private sealed record SessionData(string Id, string Csrf, string UserId, string Token);

    private sealed class Factory(bool configureSecret = true) : WebApplicationFactory<Program>
    {
        public TestGateway Gateway { get; } = new();
        public TestClock Clock { get; } = new();
        public Dictionary<string, string> Sessions { get; } = [];
        public ConcurrentQueue<string> Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = configureSecret ? Secret : "",
                ["Travel:AllowedOrigins:0"] = Origin
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IWorkerGateway>();
                services.AddSingleton<IWorkerGateway>(Gateway);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
                services.AddSingleton<ILoggerProvider>(new CaptureLogs(Logs));
            });
        }

        public HttpClient Client() => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) Gateway.Dispose();
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? Body { get; private set; }
        public string? ContentType { get; private set; }
        public string? Method { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Throw { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri!.AbsoluteUri;
            Method = request.Method.Method;
            if (Throw) throw new HttpRequestException("private transport sentinel");
            if (request.Content is not null)
            {
                Body = await request.Content.ReadAsStringAsync(cancellationToken);
                ContentType = request.Content.Headers.ContentType?.MediaType;
            }
            if (Url.EndsWith("/missing", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(Status) { Content = new StringContent("""{"success":true,"results":[]}""") };
        }
    }

    private sealed class CaptureLogs(ConcurrentQueue<string> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(logs);
        public void Dispose() { }
    }

    private sealed class CaptureLogger(ConcurrentQueue<string> logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Enqueue(formatter(state, exception));
    }
}

internal static class JsonExtensions
{
    public static string Get(this JsonElement element, string key) => element.GetProperty(key).GetString()!;
}
