using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Azure.Tests;

[TestClass]
public sealed class TravelHttpTests
{
    private const string Secret = "synthetic-azure-bootstrap-secret-for-test-only";
    private const string Origin = "https://travel.test";

    [TestMethod]
    public async Task Managed_pipeline_initializes_and_exports_traces_and_metrics_without_hosting()
    {
        var spans = new ConcurrentQueue<Activity>();
        var metrics = new ConcurrentQueue<string>();
        var reader = new BaseExportingMetricReader(new CaptureMetrics(metrics));
        await using var pipeline = Pipeline(new Gateway(), configure: services =>
        {
            services.AddOpenTelemetry().WithTracing(tracing => tracing.AddProcessor(new CaptureSpans(spans)))
                .WithMetrics(measurements => measurements.AddReader(reader));
        });
        var functions = new TravelHttp(pipeline);
        var request = Request("GET", "/api/v1/auth/session?booking=synthetic-private-sentinel");
        request.Request.Headers["traceparent"] = "00-11111111111111111111111111111111-2222222222222222-01";
        await functions.Api(request.Request);
        Assert.AreEqual(401, request.Response.StatusCode);
        Assert.IsTrue(spans.Any(span => span.OperationName == "azure.request" && span.TraceId.ToString() == "11111111111111111111111111111111"));
        Assert.IsTrue(spans.Any(span => span.OperationName == "http.request" && span.GetTagItem("operation") as string == "auth.session"));
        Assert.IsTrue(reader.Collect());
        Assert.IsTrue(metrics.Any(metric => metric.Contains("travel.request.count|operation=auth.session|outcome=unauthorized", StringComparison.Ordinal)));
        Assert.IsTrue(metrics.Any(metric => metric.Contains("travel.request.duration|operation=auth.session|outcome=unauthorized", StringComparison.Ordinal)));
        Assert.IsFalse(string.Join("\n", spans.Select(span => $"{span.DisplayName}|{string.Join("|", span.TagObjects)}").Concat(metrics))
            .Contains("synthetic-private-sentinel", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Managed_api_and_mcp_spans_honor_w3c_without_private_headers()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => spans.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(listener);
        await using var pipeline = Pipeline(new Gateway());
        var functions = new TravelHttp(pipeline);
        const string trace = "11111111111111111111111111111111";
        const string edge = "2222222222222222";
        const string sentinel = "synthetic-azure-private-sentinel";

        var api = Request("GET", "/api/v1/auth/session?booking=" + sentinel);
        api.Request.Headers["traceparent"] = $"00-{trace}-{edge}-01";
        api.Request.Headers["tracestate"] = "vendor=" + sentinel;
        api.Request.Headers["Authorization"] = "Bearer " + sentinel;
        await functions.Api(api.Request);
        Assert.AreEqual(401, api.Response.StatusCode);
        var managed = spans.Single(span => span.OperationName == "azure.request");
        var request = spans.Single(span => span.OperationName == "http.request");
        Assert.AreEqual(trace, managed.TraceId.ToString());
        Assert.AreEqual(edge, managed.ParentSpanId.ToString());
        Assert.AreEqual(managed.SpanId, request.ParentSpanId);
        Assert.AreEqual("auth.session", request.GetTagItem("operation"));
        Assert.AreEqual("unauthorized", request.GetTagItem("outcome"));
        Assert.AreEqual("unauthorized", managed.GetTagItem("outcome"));

        var mcp = Request("POST", "/api/mcp", """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        mcp.Request.Headers["traceparent"] = $"00-{trace}-{edge}-01";
        await functions.AzureMcp(mcp.Request);
        Assert.AreEqual(401, mcp.Response.StatusCode);
        managed = spans.Where(span => span.OperationName == "azure.request").Last();
        var protocol = spans.Single(span => span.OperationName == "mcp.request");
        Assert.AreEqual(trace, managed.TraceId.ToString());
        Assert.AreEqual(managed.SpanId, protocol.ParentSpanId);
        Assert.AreEqual("mcp.ping", protocol.GetTagItem("operation"));
        Assert.AreEqual("unauthorized", protocol.GetTagItem("outcome"));
        Assert.IsFalse(string.Join("\n", spans.Select(span => $"{span.DisplayName}|{span.TraceStateString}|" +
            string.Join("|", span.TagObjects.Select(tag => $"{tag.Key}={tag.Value}")))).Contains(sentinel, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Anonymous_routes_are_wired_and_preserve_api_and_mcp_errors()
    {
        var gateway = new Gateway();
        await using var pipeline = Pipeline(gateway);
        var functions = new TravelHttp(pipeline);
        var session = Request("GET", "/api/v1/auth/session");
        Assert.IsInstanceOfType<EmptyResult>(await functions.Api(session.Request));
        Assert.AreEqual(401, session.Response.StatusCode);
        Assert.AreEqual("no-store", session.Response.Headers.CacheControl.ToString());
        Assert.AreEqual("unauthorized", Body(session).GetProperty("error").GetProperty("code").GetString());
        Assert.AreEqual(0, gateway.Queries);

        var alias = Request("POST", "/api/v1/mcp", """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        await functions.Api(alias.Request);
        Assert.AreEqual(401, alias.Response.StatusCode);
        Assert.AreEqual("unauthorized", Body(alias).GetProperty("error").GetProperty("code").GetString());

        var mcp = Request("POST", "/mcp", """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        await functions.Mcp(mcp.Request);
        Assert.AreEqual(401, mcp.Response.StatusCode);
        Assert.AreEqual("2.0", Body(mcp).GetProperty("jsonrpc").GetString());
        Assert.AreEqual(-32001, Body(mcp).GetProperty("error").GetProperty("code").GetInt32());
        Assert.AreEqual("Authorization, Cookie", mcp.Response.Headers.Vary.ToString());
        Assert.AreEqual(0, gateway.Queries);

        var azureMcp = Request("POST", "/api/mcp", """{"jsonrpc":"2.0","id":4,"method":"ping"}""");
        await functions.AzureMcp(azureMcp.Request);
        Assert.AreEqual(401, azureMcp.Response.StatusCode);
        Assert.AreEqual("2.0", Body(azureMcp).GetProperty("jsonrpc").GetString());
        Assert.AreEqual(-32001, Body(azureMcp).GetProperty("error").GetProperty("code").GetInt32());
        Assert.AreEqual("Authorization, Cookie", azureMcp.Response.Headers.Vary.ToString());
        Assert.AreEqual(0, gateway.Queries);

        var unknown = Request("GET", "/api/v1/not-a-route");
        await functions.Api(unknown.Request);
        Assert.AreEqual(401, unknown.Response.StatusCode);
    }

    [TestMethod]
    public async Task Azure_mcp_accepts_a_trip_scoped_bearer_without_cookies_or_csrf()
    {
        var gateway = new Gateway();
        await using var pipeline = Pipeline(gateway);
        var functions = new TravelHttp(pipeline);
        var bootstrap = Request("POST", "/api/v1/auth/bootstrap", """{"displayName":"Azure owner","tripTitle":"Azure trip","tripSlug":"azure-trip"}""");
        bootstrap.Request.Headers[Travel.Api.Http.BootstrapHeader] = Secret;
        bootstrap.Request.Headers.Origin = Origin;
        await functions.Api(bootstrap.Request);
        Assert.AreEqual(201, bootstrap.Response.StatusCode);
        var owner = Body(bootstrap);
        var trip = owner.GetProperty("tripId").GetString()!;
        var cookie = string.Join("; ", bootstrap.Response.Headers.SetCookie.Select(value => value!.Split(';')[0]));
        var grant = Request("POST", "/api/v1/mcp/authorizations", $$"""{"tripId":"{{trip}}","scope":"read"}""");
        grant.Request.Headers.Cookie = cookie;
        grant.Request.Headers[Travel.Api.Http.CsrfHeader] = owner.GetProperty("csrfToken").GetString();
        grant.Request.Headers.Origin = Origin;
        await functions.Api(grant.Request);
        Assert.AreEqual(201, grant.Response.StatusCode);
        var token = Body(grant).GetProperty("token").GetString()!;
        Assert.IsTrue(TokenService.IsToken(token));

        var list = Request("POST", "/api/mcp", """{"jsonrpc":"2.0","id":5,"method":"tools/list"}""");
        list.Request.Headers.Authorization = "Bearer " + token;
        await functions.AzureMcp(list.Request);
        Assert.AreEqual(200, list.Response.StatusCode);
        Assert.IsTrue(Body(list).GetProperty("result").GetProperty("tools").EnumerateArray()
            .Any(tool => tool.GetProperty("name").GetString() == "travel.get_trip"));

        var call = Request("POST", "/api/mcp", JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 6, method = "tools/call", @params = new { name = "travel.get_trip", arguments = new { tripId = trip } }
        }));
        call.Request.Headers.Authorization = "Bearer " + token;
        call.Request.Headers["MCP-Protocol-Version"] = "2025-11-25";
        await functions.AzureMcp(call.Request);
        Assert.AreEqual(200, call.Response.StatusCode);
        var result = Body(call).GetProperty("result");
        Assert.IsFalse(result.GetProperty("isError").GetBoolean());
        Assert.AreEqual(trip, result.GetProperty("structuredContent").GetProperty("tripId").GetString());
        Assert.AreEqual("Azure trip", result.GetProperty("structuredContent").GetProperty("title").GetString());
        Assert.AreEqual(0, call.Response.Headers.SetCookie.Count);

        var invalid = Request("POST", "/api/mcp", """{"jsonrpc":"2.0","id":7,"method":"tools/list"}""");
        invalid.Request.Headers.Authorization = "Bearer " + TokenService.NewToken();
        await functions.AzureMcp(invalid.Request);
        Assert.AreEqual(401, invalid.Response.StatusCode);
        Assert.AreEqual(-32001, Body(invalid).GetProperty("error").GetProperty("code").GetInt32());
    }

    [TestMethod]
    public async Task Shared_pipeline_preserves_cookies_csrf_origin_and_route_values()
    {
        var gateway = new Gateway();
        await using var pipeline = Pipeline(gateway);
        var functions = new TravelHttp(pipeline);
        var bootstrap = Request("POST", "/api/v1/auth/bootstrap", """{"displayName":"Azure owner","tripTitle":"Azure trip","tripSlug":"azure-trip"}""");
        bootstrap.Request.ContentLength = null;
        bootstrap.Request.Headers[Travel.Api.Http.BootstrapHeader] = Secret;
        bootstrap.Request.Headers.Origin = Origin;
        var outerEndpoint = new Endpoint(null, EndpointMetadataCollection.Empty, "outer");
        bootstrap.SetEndpoint(outerEndpoint);
        bootstrap.Items["outer"] = "preserved";
        await functions.Api(bootstrap.Request);
        Assert.AreEqual(201, bootstrap.Response.StatusCode);
        var response = Body(bootstrap);
        var user = response.GetProperty("userId").GetString();
        var session = response.GetProperty("sessionId").GetString();
        var csrf = response.GetProperty("csrfToken").GetString()!;
        var cookies = bootstrap.Response.Headers.SetCookie.ToArray();
        Assert.AreEqual(2, cookies.Length);
        Assert.IsTrue(cookies.Any(value => value!.Contains(Travel.Api.Http.SessionCookie + "=", StringComparison.Ordinal) &&
            value.Contains("secure", StringComparison.OrdinalIgnoreCase) && value.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
            value.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase) && value.Contains("path=/", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(cookies.Any(value => value!.Contains(Travel.Api.Http.CsrfCookie + "=", StringComparison.Ordinal) &&
            !value.Contains("httponly", StringComparison.OrdinalIgnoreCase)));
        Assert.AreSame(outerEndpoint, bootstrap.GetEndpoint());
        Assert.AreEqual("preserved", bootstrap.Items["outer"]);
        Assert.IsNull(bootstrap.RequestServices);

        var cookie = string.Join("; ", cookies.Select(value => value!.Split(';')[0]));
        var authenticated = Request("GET", "/api/v1/auth/session?test=forwarded");
        authenticated.Request.Headers.Cookie = cookie;
        await functions.Api(authenticated.Request);
        Assert.AreEqual(200, authenticated.Response.StatusCode);
        Assert.AreEqual(user, Body(authenticated).GetProperty("userId").GetString());
        Assert.AreEqual(session, Body(authenticated).GetProperty("sessionId").GetString());
        Assert.AreEqual(csrf, Body(authenticated).GetProperty("csrfToken").GetString());

        var membership = Request("GET", "/api/v1/auth/session/trips");
        membership.Request.Headers.Cookie = cookie;
        await functions.Api(membership.Request);
        Assert.AreEqual(200, membership.Response.StatusCode);
        var row = Body(membership).GetProperty("trips").EnumerateArray().Single();
        CollectionAssert.AreEquivalent(new[] { "id", "role" }, row.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.AreEqual(response.GetProperty("tripId").GetString(), row.GetProperty("id").GetString());
        Assert.AreEqual("owner", row.GetProperty("role").GetString());

        var trip = response.GetProperty("tripId").GetString();
        var document = Request("PUT", $"/api/v1/trips/{trip}/documents/opaque", "private bytes");
        document.Request.ContentType = "application/octet-stream";
        document.Request.Headers.Cookie = cookie;
        document.Request.Headers[Travel.Api.Http.CsrfHeader] = csrf;
        document.Request.Headers.Origin = Origin;
        await functions.Api(document.Request);
        Assert.AreEqual(200, document.Response.StatusCode);
        Assert.AreEqual("opaque", Body(document).GetProperty("key").GetString());
        var download = Request("GET", $"/api/v1/trips/{trip}/documents/opaque");
        download.Request.Headers.Cookie = cookie;
        await functions.Api(download.Request);
        Assert.AreEqual(200, download.Response.StatusCode);
        Assert.AreEqual("application/octet-stream", download.Response.ContentType);
        download.Response.Body.Position = 0;
        using var reader = new StreamReader(download.Response.Body);
        Assert.AreEqual("private bytes", await reader.ReadToEndAsync());

        var wrongOrigin = Request("POST", "/api/v1/auth/invites", """{"tripId":"d6f85c40-29c4-4a7a-9e6b-e1b8036f29e9","role":"viewer"}""");
        wrongOrigin.Request.Headers.Cookie = cookie;
        wrongOrigin.Request.Headers[Travel.Api.Http.CsrfHeader] = csrf;
        wrongOrigin.Request.Headers.Origin = "https://wrong.test";
        await functions.Api(wrongOrigin.Request);
        Assert.AreEqual(403, wrongOrigin.Response.StatusCode);

        var noCsrf = Request("POST", "/api/v1/auth/invites", """{"tripId":"d6f85c40-29c4-4a7a-9e6b-e1b8036f29e9","role":"viewer"}""");
        noCsrf.Request.Headers.Cookie = cookie;
        noCsrf.Request.Headers.Origin = Origin;
        await functions.Api(noCsrf.Request);
        Assert.AreEqual(403, noCsrf.Response.StatusCode);

        var mcp = Request("POST", "/api/v1/mcp", """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        mcp.Request.Headers.Cookie = cookie;
        mcp.Request.Headers[Travel.Api.Http.CsrfHeader] = csrf;
        mcp.Request.Headers.Origin = Origin;
        mcp.Request.Headers["MCP-Protocol-Version"] = "2025-11-25";
        await functions.Api(mcp.Request);
        Assert.AreEqual(200, mcp.Response.StatusCode);
        Assert.AreEqual(1, Body(mcp).GetProperty("id").GetInt32());
        Assert.IsTrue(Body(mcp).TryGetProperty("result", out _));

        var root = Request("POST", "/mcp", """{"jsonrpc":"2.0","id":2,"method":"ping"}""");
        root.Request.Headers.Cookie = cookie;
        root.Request.Headers[Travel.Api.Http.CsrfHeader] = csrf;
        root.Request.Headers.Origin = Origin;
        await functions.Mcp(root.Request);
        Assert.AreEqual(200, root.Response.StatusCode);
        Assert.AreEqual(2, Body(root).GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task M03_dashboard_trip_and_lifecycle_routes_preserve_authentication_and_trip_isolation()
    {
        var gateway = new Gateway();
        await using var pipeline = Pipeline(gateway);
        var functions = new TravelHttp(pipeline);
        var anonymous = Request("GET", "/api/v1/trips");
        await functions.Api(anonymous.Request);
        Assert.AreEqual(401, anonymous.Response.StatusCode);

        var bootstrap = Request("POST", "/api/v1/auth/bootstrap", """{"displayName":"Azure owner","tripTitle":"Azure trip","tripSlug":"azure-trip"}""");
        bootstrap.Request.Headers[Travel.Api.Http.BootstrapHeader] = Secret;
        bootstrap.Request.Headers.Origin = Origin;
        await functions.Api(bootstrap.Request);
        Assert.AreEqual(201, bootstrap.Response.StatusCode);
        var owner = Body(bootstrap);
        var trip = owner.GetProperty("tripId").GetString()!;
        var cookie = string.Join("; ", bootstrap.Response.Headers.SetCookie.Select(value => value!.Split(';')[0]));
        var csrf = owner.GetProperty("csrfToken").GetString()!;

        async Task<DefaultHttpContext> Send(string method, string path, string? body = null, bool authenticated = true, bool validCsrf = true)
        {
            var context = Request(method, path, body);
            if (authenticated) context.Request.Headers.Cookie = cookie;
            if (method != "GET")
            {
                context.Request.Headers.Origin = Origin;
                if (validCsrf) context.Request.Headers[Travel.Api.Http.CsrfHeader] = csrf;
            }
            await functions.Api(context.Request);
            return context;
        }

        var health = await Send("GET", "/api/v1/health");
        Assert.AreEqual(200, health.Response.StatusCode);
        Assert.AreEqual("ok", Body(health).GetProperty("status").GetString());
        var dashboard = await Send("GET", "/api/v1/trips");
        Assert.AreEqual(200, dashboard.Response.StatusCode);
        Assert.AreEqual(trip, Body(dashboard).GetProperty("trips")[0].GetProperty("id").GetString());
        var read = await Send("GET", $"/api/v1/trips/{trip}");
        Assert.AreEqual(200, read.Response.StatusCode);
        Assert.AreEqual(trip, Body(read).GetProperty("id").GetString());
        Assert.AreEqual("owner", Body(read).GetProperty("role").GetString());
        var inaccessible = await Send("GET", $"/api/v1/trips/{Guid.NewGuid():D}");
        Assert.AreEqual(404, inaccessible.Response.StatusCode);
        Assert.AreEqual("not_found", Body(inaccessible).GetProperty("error").GetProperty("code").GetString());
        var wrongCsrf = await Send("POST", $"/api/v1/trips/{trip}/archive", """{"revision":1}""", validCsrf: false);
        Assert.AreEqual(403, wrongCsrf.Response.StatusCode);
        var afterDenied = await Send("GET", $"/api/v1/trips/{trip}");
        Assert.AreEqual("unscheduled", Body(afterDenied).GetProperty("state").GetString());

        var archive = await Send("POST", $"/api/v1/trips/{trip}/archive", """{"revision":1}""");
        Assert.AreEqual(200, archive.Response.StatusCode);
        Assert.AreEqual("archived", Body(archive).GetProperty("state").GetString());
        Assert.AreEqual(2, Body(archive).GetProperty("revision").GetInt64());
        var archived = await Send("GET", "/api/v1/trips");
        Assert.AreEqual(trip, Body(archived).GetProperty("archived")[0].GetProperty("id").GetString());
        var restore = await Send("POST", $"/api/v1/trips/{trip}/restore", """{"revision":2}""");
        Assert.AreEqual(200, restore.Response.StatusCode);
        Assert.AreEqual("unscheduled", Body(restore).GetProperty("state").GetString());
        Assert.AreEqual(3, Body(restore).GetProperty("revision").GetInt64());
    }

    [TestMethod]
    public async Task Persistence_failure_is_explicit_and_does_not_affect_liveness()
    {
        var gateway = new Gateway { Available = false };
        await using var pipeline = Pipeline(gateway);
        var functions = new TravelHttp(pipeline);
        var health = Request("GET", "/healthz");
        await functions.Readiness(health.Request);
        Assert.AreEqual(503, health.Response.StatusCode);
        Assert.AreEqual("unavailable", Body(health).GetProperty("error").GetProperty("code").GetString());

        var bootstrap = Request("POST", "/api/v1/auth/bootstrap", """{"displayName":"Azure owner"}""");
        bootstrap.Request.Headers[Travel.Api.Http.BootstrapHeader] = Secret;
        await functions.Api(bootstrap.Request);
        Assert.AreEqual(503, bootstrap.Response.StatusCode);
        Assert.AreEqual("unavailable", Body(bootstrap).GetProperty("error").GetProperty("code").GetString());
        Assert.AreEqual(0, bootstrap.Response.Headers.SetCookie.Count);

        var mcp = Request("POST", "/mcp", """{"jsonrpc":"2.0","id":3,"method":"ping"}""");
        mcp.Request.Headers.Authorization = "Bearer " + TokenService.NewToken();
        await functions.Mcp(mcp.Request);
        Assert.AreEqual(503, mcp.Response.StatusCode);
        Assert.AreEqual(3, Body(mcp).GetProperty("id").GetInt32());
        Assert.AreEqual(-32000, Body(mcp).GetProperty("error").GetProperty("code").GetInt32());

        var transport = Request("GET", "/mcp");
        transport.Request.Headers.Cookie = Travel.Api.Http.SessionCookie + "=" + TokenService.NewToken();
        await functions.Mcp(transport.Request);
        Assert.AreEqual(503, transport.Response.StatusCode);
        Assert.AreEqual("unavailable", Body(transport).GetProperty("error").GetProperty("code").GetString());
        Assert.IsFalse(transport.Response.Headers.ContainsKey("Retry-After"));

        var feedback = Request("GET", "/api/v1/feedback");
        await functions.Api(feedback.Request);
        Assert.AreEqual(200, feedback.Response.StatusCode);
        Assert.IsFalse(Body(feedback).GetProperty("enabled").GetBoolean());
    }

    [TestMethod]
    public async Task Managed_readiness_checks_persistence_at_the_prefixed_route_and_preserves_the_direct_alias()
    {
        var gateway = new Gateway();
        await using var pipeline = Pipeline(gateway);
        var functions = new TravelHttp(pipeline);
        foreach (var path in new[] { "/api/healthz", "/healthz" })
        {
            gateway.Available = true;
            var ready = Request("GET", path);
            Assert.IsInstanceOfType<EmptyResult>(await functions.Readiness(ready.Request));
            Assert.AreEqual(path, ready.Request.Path.Value);
            Assert.AreEqual(200, ready.Response.StatusCode);
            Assert.AreEqual("no-store", ready.Response.Headers.CacheControl.ToString());
            Assert.AreEqual("ok", Body(ready).GetProperty("status").GetString());

            gateway.Available = false;
            var unavailable = Request("GET", path);
            await functions.Readiness(unavailable.Request);
            Assert.AreEqual(503, unavailable.Response.StatusCode);
            Assert.AreEqual("no-store", unavailable.Response.Headers.CacheControl.ToString());
            Assert.AreEqual("unavailable", Body(unavailable).GetProperty("error").GetProperty("code").GetString());
        }
        Assert.AreEqual(4, gateway.HealthChecks);
        Assert.AreEqual(0, gateway.Queries);
    }

    [TestMethod]
    public async Task Managed_readiness_limiter_does_not_consume_the_login_limiter_or_reach_persistence_when_rejected()
    {
        var gateway = new Gateway();
        await using var pipeline = Pipeline(gateway);
        var functions = new TravelHttp(pipeline);
        var rejected = false;
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var ready = Request("GET", attempt % 2 == 0 ? "/api/healthz" : "/healthz");
            await functions.Readiness(ready.Request);
            if (ready.Response.StatusCode == 429)
            {
                rejected = true;
                Assert.AreEqual("no-store", ready.Response.Headers.CacheControl.ToString());
                Assert.AreEqual("too_many_requests", Body(ready).GetProperty("error").GetProperty("code").GetString());
                Assert.IsTrue(gateway.HealthChecks < attempt + 1);
                break;
            }
            Assert.AreEqual(200, ready.Response.StatusCode);
        }
        Assert.IsTrue(rejected);
        Assert.IsTrue(gateway.HealthChecks is > 0 and < 64);
        var checksBeforeLogin = gateway.HealthChecks;

        var bootstrap = Request("POST", "/api/v1/auth/bootstrap", """{"displayName":"Azure owner"}""");
        bootstrap.Request.Headers[Travel.Api.Http.BootstrapHeader] = Secret;
        await functions.Api(bootstrap.Request);
        Assert.AreEqual(201, bootstrap.Response.StatusCode);
        Assert.AreEqual(checksBeforeLogin, gateway.HealthChecks);
        Assert.AreEqual(1, gateway.Queries);
    }

    [TestMethod]
    public async Task Collaboration_scan_pending_from_the_outer_pipeline_sets_retry_and_removes_cookies()
    {
        var gateway = new Gateway { Pending = true };
        await using var pipeline = Pipeline(gateway);
        var functions = new TravelHttp(pipeline);
        var request = Request("GET", "/mcp");
        request.Request.Headers.Cookie = Travel.Api.Http.SessionCookie + "=" + TokenService.NewToken();
        request.Response.Headers.SetCookie = "synthetic=stale";
        await functions.Mcp(request.Request);
        Assert.AreEqual(503, request.Response.StatusCode);
        Assert.AreEqual("1", request.Response.Headers.RetryAfter.ToString());
        Assert.AreEqual(0, request.Response.Headers.SetCookie.Count);
        Assert.AreEqual("unavailable", Body(request).GetProperty("error").GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task Missing_bootstrap_configuration_allows_anonymous_probes_but_not_bootstrap()
    {
        var gateway = new Gateway();
        await using var pipeline = Pipeline(gateway, includeSecret: false);
        var functions = new TravelHttp(pipeline);
        var session = Request("GET", "/api/v1/auth/session");
        await functions.Api(session.Request);
        Assert.AreEqual(401, session.Response.StatusCode);
        var alias = Request("POST", "/api/v1/mcp", """{"jsonrpc":"2.0","id":1,"method":"ping"}""");
        await functions.Api(alias.Request);
        Assert.AreEqual(401, alias.Response.StatusCode);
        var bootstrap = Request("POST", "/api/v1/auth/bootstrap", """{"displayName":"Azure owner"}""");
        bootstrap.Request.Headers[Travel.Api.Http.BootstrapHeader] = Secret;
        await functions.Api(bootstrap.Request);
        Assert.AreEqual(403, bootstrap.Response.StatusCode);
        Assert.AreEqual(0, gateway.Queries);
    }

    [TestMethod]
    public void Functions_routes_and_host_prefix_preserve_live_and_expose_both_mcp_paths()
    {
        var live = Trigger(typeof(Health), nameof(Health.Run));
        Assert.AreEqual("live", live.Route);
        Assert.AreEqual(AuthorizationLevel.Anonymous, live.AuthLevel);
        CollectionAssert.AreEqual(new[] { "get" }, live.Methods);
        Assert.AreEqual("v1/{*path}", Trigger(typeof(TravelHttp), nameof(TravelHttp.Api)).Route);
        Assert.AreEqual("mcp/{*path}", Trigger(typeof(TravelHttp), nameof(TravelHttp.Mcp)).Route);
        Assert.AreEqual("healthz", Trigger(typeof(TravelHttp), nameof(TravelHttp.Readiness)).Route);
        foreach (var method in new[] { nameof(TravelHttp.Api), nameof(TravelHttp.Mcp), nameof(TravelHttp.Readiness) })
        {
            Assert.AreEqual(AuthorizationLevel.Anonymous, Trigger(typeof(TravelHttp), method).AuthLevel);
            Assert.IsNotNull(typeof(TravelHttp).GetMethod(method)!.GetCustomAttribute<FunctionAttribute>());
        }
        Assert.IsNull(Trigger(typeof(TravelHttp), nameof(TravelHttp.Api)).Methods);
        Assert.IsNull(Trigger(typeof(TravelHttp), nameof(TravelHttp.Mcp)).Methods);
        Assert.IsNull(typeof(TravelHttp).GetMethod(nameof(TravelHttp.AzureMcp))!.GetCustomAttribute<FunctionAttribute>());
        using var host = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "host.json")));
        Assert.AreEqual("api", host.RootElement.GetProperty("extensions").GetProperty("http").GetProperty("routePrefix").GetString());
    }

    [TestMethod]
    public async Task Indexed_worker_metadata_registers_canonical_routes_once()
    {
        var metadata = await new GeneratedFunctionMetadataProvider().GetFunctionMetadataAsync(AppContext.BaseDirectory);
        var routes = new Dictionary<string, string>();
        foreach (var function in metadata)
        {
            var trigger = function.RawBindings!.Select(binding => JsonSerializer.Deserialize<JsonElement>(binding))
                .Single(binding => binding.GetProperty("type").GetString() == "httpTrigger");
            Assert.AreEqual("Anonymous", trigger.GetProperty("authLevel").GetString());
            Assert.IsTrue(routes.TryAdd(function.Name!, trigger.GetProperty("route").GetString()!));
        }
        foreach (var route in new[] { "Health:live", "Api:v1/{*path}", "Mcp:mcp/{*path}", "Readiness:healthz" })
            Assert.IsTrue(routes.Select(value => value.Key + ":" + value.Value).Contains(route), route);
        Assert.AreEqual(routes.Count, routes.Values.Distinct().Count());
    }

    [TestMethod]
    public async Task Liveness_keeps_its_existing_non_cacheable_response()
    {
        var services = new ServiceCollection();
        services.AddFunctionsWorkerDefaults();
        using var provider = services.BuildServiceProvider();
        var request = new LivenessRequest(new LivenessContext(provider));
        var response = await new Health().Run(request, default);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("no-store", response.Headers.GetValues("Cache-Control").Single());
        response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(response.Body);
        Assert.AreEqual("alive", body.RootElement.GetProperty("status").GetString());
        var revision = typeof(Health).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+').Last();
        if (revision is not null && System.Text.RegularExpressions.Regex.IsMatch(revision, "^[0-9a-fA-F]{64}$"))
            Assert.AreEqual(revision.ToLowerInvariant(), body.RootElement.GetProperty("buildId").GetString());
        else
            Assert.AreEqual(JsonValueKind.Null, body.RootElement.GetProperty("buildId").ValueKind);
    }

    private static HttpTriggerAttribute Trigger(Type type, string method) => type.GetMethod(method)!.GetParameters()[0]
        .GetCustomAttribute<HttpTriggerAttribute>()!;

    private static TravelApiPipeline Pipeline(Gateway gateway, bool includeSecret = true, Action<IServiceCollection>? configure = null)
    {
        var values = new Dictionary<string, string?> { ["Travel:AllowedOrigins:0"] = Origin };
        if (includeSecret) values["Travel:BootstrapSecret"] = Secret;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new TravelApiPipeline(configuration, new Environment(), services =>
        {
            services.RemoveAll<IWorkerGateway>();
            services.AddSingleton<IWorkerGateway>(gateway);
            configure?.Invoke(services);
        });
    }

    private static DefaultHttpContext Request(string method, string target, string? body = null)
    {
        var context = new DefaultHttpContext();
        var parts = target.Split('?', 2);
        context.Request.Method = method;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("travel.test");
        context.Request.Path = parts[0];
        if (parts.Length == 2) context.Request.QueryString = new QueryString("?" + parts[1]);
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Request.ContentType = "application/json";
        }
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static JsonElement Body(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        return JsonSerializer.Deserialize<JsonElement>(reader.ReadToEnd());
    }

    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Travel.Azure.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class CaptureSpans(ConcurrentQueue<Activity> spans) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity activity) => spans.Enqueue(activity);
    }

    private sealed class CaptureMetrics(ConcurrentQueue<string> metrics) : BaseExporter<Metric>
    {
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new List<string>();
                    foreach (var tag in point.Tags) tags.Add($"{tag.Key}={tag.Value}");
                    metrics.Enqueue($"{metric.Name}|{string.Join("|", tags)}");
                }
            return ExportResult.Success;
        }
    }

    private sealed class Gateway : IWorkerGateway
    {
        public bool Available { get; set; } = true;
        public bool Pending { get; set; }
        public int Queries { get; private set; }
        public int HealthChecks { get; private set; }
        private string? sessionHash, sessionId, userId, csrfHash, tripId, grantHash;
        private long tripRevision = 1;
        private string? archivedAt;
        private readonly Dictionary<string, byte[]> documents = [];

        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
        {
            Queries++;
            if (Pending) throw new CollaborationScanPendingException();
            if (!Available) throw new DataUnavailableException();
            if (sql == Sql.Bootstrap)
            {
                userId = (string)parameters[1]!;
                tripId = (string)parameters[2]!;
                sessionHash = (string)parameters[4]!;
                sessionId = (string)parameters[5]!;
                csrfHash = (string)parameters[6]!;
                return Task.FromResult(Rows(new { id = parameters[0] }));
            }
            if (sql == Sql.Session && sessionHash == (string)parameters[0]!)
                return Task.FromResult(Rows(new { id = sessionId, user_id = userId, csrf_hash = csrfHash, is_owner = true }));
            if (sql == Sql.Memberships && userId == (string)parameters[0]!)
                return Task.FromResult(Rows(new { id = tripId, role = "owner" }));
            if (sql == Sql.Member && tripId == (string)parameters[0]!)
                return Task.FromResult(Rows(new { role = "owner" }));
            if (sql.StartsWith("INSERT INTO mcp_grants", StringComparison.Ordinal))
            {
                grantHash = (string)parameters[4]!;
                return Task.FromResult(Rows(new { id = parameters[0], expires_at = parameters[7] }));
            }
            if (sql.Contains("FROM mcp_grants g", StringComparison.Ordinal) && grantHash == (string)parameters[0]!)
                return Task.FromResult(Rows(new { actor_id = userId, trip_id = tripId, scope = "read", session_id = sessionId,
                    csrf_hash = csrfHash, is_owner = true }));
            if (sql.Contains("FROM trips t JOIN trip_members m", StringComparison.Ordinal) &&
                userId == (string)parameters[0]! && (parameters.Length == 1 || tripId == (string)parameters[1]!))
                return Task.FromResult(Rows(new { id = tripId, title = "Azure trip", slug = "azure-trip", revision = tripRevision, role = "owner",
                    archived_at = archivedAt }));
            if (sql.StartsWith("INSERT INTO m03_commands(id,kind,actor_id,trip_id,revision,created_at)", StringComparison.Ordinal) &&
                tripId == (string)parameters[3]! && (parameters[4] is null || tripRevision == (long)parameters[4]!) &&
                (parameters[1] is "trip_archive" && archivedAt is null || parameters[1] is "trip_restore" && archivedAt is not null))
            {
                archivedAt = parameters[1] is "trip_archive" ? (string)parameters[5]! : null;
                tripRevision++;
                return Task.FromResult(Rows(new { trip_id = tripId }));
            }
            if (sql == Sql.Document)
                return Task.FromResult(Rows(new { object_key = parameters[0] + "." + parameters[1] }));
            if (sql == Sql.SaveDocument)
                return Task.FromResult(Rows(new { key = parameters[1] }));
            if (sql == Sql.Health) return Task.FromResult(Rows(new { ok = 1 }));
            return Task.FromResult(new QueryResult([]));
        }

        public Task<bool> Health(CancellationToken cancellationToken)
        {
            HealthChecks++;
            return Task.FromResult(Available);
        }
        public Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken) =>
            Task.FromResult(documents.GetValueOrDefault(key));
        public Task<bool> DocumentExists(string key, CancellationToken cancellationToken) => Task.FromResult(documents.ContainsKey(key));
        public Task PutDocument(string key, byte[] content, CancellationToken cancellationToken)
        {
            documents[key] = content;
            return Task.CompletedTask;
        }

        private static QueryResult Rows(object row) => new([JsonSerializer.SerializeToElement(row)]);
    }

    private sealed class LivenessContext(IServiceProvider services) : FunctionContext
    {
        public override string InvocationId => "";
        public override string FunctionId => "";
        public override TraceContext TraceContext => throw new NotSupportedException();
        public override BindingContext BindingContext => throw new NotSupportedException();
        public override Microsoft.Azure.Functions.Worker.RetryContext RetryContext => null!;
        public override IServiceProvider InstanceServices { get; set; } = services;
        public override FunctionDefinition FunctionDefinition => throw new NotSupportedException();
        public override IDictionary<object, object> Items { get; set; } = new Dictionary<object, object>();
        public override IInvocationFeatures Features => throw new NotSupportedException();
        public override CancellationToken CancellationToken => default;
    }

    private sealed class LivenessRequest(FunctionContext context) : HttpRequestData(context)
    {
        public override Stream Body => Stream.Null;
        public override HttpHeadersCollection Headers { get; } = new();
        public override IReadOnlyCollection<IHttpCookie> Cookies => [];
        public override Uri Url => new("https://travel.test/api/live");
        public override IEnumerable<ClaimsIdentity> Identities => [];
        public override string Method => "GET";
        public override HttpResponseData CreateResponse() => new LivenessResponse(FunctionContext);
    }

    private sealed class LivenessResponse(FunctionContext context) : HttpResponseData(context)
    {
        public override HttpStatusCode StatusCode { get; set; }
        public override HttpHeadersCollection Headers { get; set; } = new();
        public override Stream Body { get; set; } = new MemoryStream();
        public override HttpCookies Cookies { get; } = new LivenessCookies();
    }

    private sealed class LivenessCookies : HttpCookies
    {
        public override void Append(string name, string value) { }
        public override void Append(IHttpCookie cookie) { }
        public override IHttpCookie CreateNew() => throw new NotSupportedException();
    }
}
