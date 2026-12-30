using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-tripit-bootstrap-test-only";
    private const string Protection = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    [TestMethod]
    public void OAuth_signature_matches_rfc_vector_and_encodes_request_parameters()
    {
        var uri = new Uri("http://photos.example.net/photos?file=vacation.jpg&size=original");
        var token = new TripItToken("nnch734d00sl2jdk", "pfkkdhi9sl3r4s00");
        var header = TripItOAuth.Header(HttpMethod.Get, uri, "dpf43f3p2l4k3l03", "kd94hf93k423kf44", token,
            DateTimeOffset.FromUnixTimeSeconds(1191242096), "kllo9940pd9333jh");
        StringAssert.Contains(header, "oauth_signature=\"tR3%2BTy81lMeYAr%2FFid0kMTYa%2FWM%3D\"");
        Assert.AreEqual("%21%2A%27%28%29~", TripItOAuth.Encode("!*'()~"));
        var query = TripItOAuth.Header(HttpMethod.Post, new Uri("https://api.tripit.com/oauth/request_token"), "consumer", "secret",
            null, DateTimeOffset.FromUnixTimeSeconds(1), "nonce");
        StringAssert.Contains(query, "oauth_nonce=\"nonce\"");
        Assert.IsFalse(query.Contains("oauth_token=", StringComparison.Ordinal));
        Assert.IsFalse(query.Contains("secret", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Synthetic_provider_flow_authorizes_owner_only_and_selects_reviewable_drafts()
    {
        var handler = new Handler();
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var editor = await factory.Member(owner, "editor");
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await factory.Send("POST", path + "/authorization")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", path + "/authorization", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("POST", $"/api/v1/trips/{Guid.NewGuid()}/integrations/tripit/authorization", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", path + "/drafts", owner, new { providerTripId = "100" })).StatusCode);
        var start = await factory.Send("POST", path + "/authorization", owner);
        Assert.AreEqual(HttpStatusCode.Created, start.StatusCode, await start.Content.ReadAsStringAsync());
        var bindingCookie = start.Headers.GetValues("Set-Cookie").Single(header => header.StartsWith(TripItRegistration.CookiePrefix, StringComparison.Ordinal));
        StringAssert.Contains(bindingCookie, "path=/");
        StringAssert.Contains(bindingCookie, "max-age=600");
        StringAssert.Contains(bindingCookie, "samesite=lax");
        StringAssert.Contains(bindingCookie, "secure");
        StringAssert.Contains(bindingCookie, "httponly");
        var authorization = await Body(start);
        var uri = new Uri(authorization.Get("authorizationUrl"));
        Assert.AreEqual("www.tripit.com", uri.Host);
        var callback = new Uri(Query(uri.Query, "oauth_callback"));
        var state = Query(callback.Query, "state");
        Assert.IsTrue(TokenService.IsToken(state));
        var callbackPath = callback.PathAndQuery;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("GET", callbackPath, origin: "")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("GET", callbackPath + "&oauth_token=request-token", origin: "", sendCorrelation: false)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("GET", callbackPath + "&oauth_token=request-token", origin: "", correlation: TokenService.NewToken())).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("GET", callbackPath + "&oauth_token=wrong", origin: "")).StatusCode);
        var complete = await factory.Send("GET", callbackPath + "&oauth_token=request-token", origin: "");
        Assert.AreEqual(HttpStatusCode.OK, complete.StatusCode, await complete.Content.ReadAsStringAsync());
        Assert.IsTrue((await Body(complete)).GetProperty("authorized").GetBoolean());
        var command = (await factory.Gateway.Query("SELECT token,secret FROM tripit_callback_commands", [], default)).First!.Value;
        Assert.AreEqual("", command.Text("token"));
        Assert.AreEqual("", command.Text("secret"));
        var clearedCookie = complete.Headers.GetValues("Set-Cookie").Single(header => header.StartsWith(TripItRegistration.CookiePrefix, StringComparison.Ordinal));
        StringAssert.Contains(clearedCookie, "expires=Thu, 01 Jan 1970");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("GET", callbackPath + "&oauth_token=request-token", origin: "")).StatusCode);
        var status = await Body(await factory.Send("GET", path + "/status", owner));
        Assert.IsTrue(status.GetProperty("authorized").GetBoolean());
        var trips = await Body(await factory.Send("GET", path + "/trips", owner));
        Assert.AreEqual("100", trips.GetProperty("trips")[0].Get("id"));
        Assert.AreEqual(2, trips.GetProperty("maxPage").GetInt32());
        var single = await factory.Send("GET", path + "/objects/note/110", owner);
        Assert.AreEqual(HttpStatusCode.OK, single.StatusCode);
        Assert.AreEqual("110", (await Body(single)).GetProperty("NoteObject").Get("id"));
        var preview = await factory.Send("GET", path + "/trips/100", owner);
        Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode, await preview.Content.ReadAsStringAsync());
        var snapshot = await Body(preview);
        Assert.AreEqual("TripItApi", snapshot.GetProperty("source").Get("type"));
        Assert.AreEqual("100", snapshot.GetProperty("source").Get("reference"));
        Assert.AreEqual(12, snapshot.GetProperty("items").GetArrayLength());
        Assert.AreEqual("Flight", Item(snapshot, "101").Get("kind"));
        Assert.AreEqual("Suggested", Item(snapshot, "101").GetProperty("title").Get("status"));
        Assert.AreEqual("Unverified", Item(snapshot, "101").GetProperty("status").Get("status"));
        Assert.AreEqual("2027-04-02T01:30:00Z", Item(snapshot, "101").GetProperty("time").Get("startsAtUtc"));
        Assert.AreEqual("Lodging", Item(snapshot, "102").Get("kind"));
        Assert.AreEqual("GroundTransport", Item(snapshot, "103").Get("kind"));
        Assert.AreEqual("GroundTransport", Item(snapshot, "104").Get("kind"));
        Assert.AreEqual("GroundTransport", Item(snapshot, "105").Get("kind"));
        Assert.AreEqual("GroundTransport", Item(snapshot, "106").Get("kind"));
        Assert.AreEqual("Itinerary", Item(snapshot, "107").Get("kind"));
        Assert.AreEqual("Itinerary", Item(snapshot, "108").Get("kind"));
        Assert.AreEqual("Itinerary", Item(snapshot, "109").Get("kind"));
        Assert.AreEqual("Unknown", Item(snapshot, "110").Get("kind"));
        Assert.IsTrue(Item(snapshot, "112").GetProperty("cancelled").GetBoolean());
        Assert.IsTrue(snapshot.GetProperty("warnings").EnumerateArray().Any(item => item.GetString() == "missing_object_title:note"));
        Assert.IsTrue(snapshot.GetProperty("warnings").EnumerateArray().Any(item => item.GetString() == "missing_object_time:note"));
        Assert.IsTrue(snapshot.GetProperty("warnings").EnumerateArray().Any(item => item.GetString() == "provider_warning"));
        Assert.AreEqual(0, await factory.Count("tripit_drafts"));
        var selected = await factory.Send("POST", path + "/drafts", owner, new { providerTripId = "100" });
        Assert.AreEqual(HttpStatusCode.Created, selected.StatusCode, await selected.Content.ReadAsStringAsync());
        var body = await Body(selected);
        Assert.IsFalse(body.GetProperty("committed").GetBoolean());
        Assert.AreEqual(1, await factory.Count("tripit_drafts"));
        Assert.AreEqual(0, await factory.Count("trip_imports"));
        Assert.AreEqual(0, await factory.Count("sources"));
        Assert.AreEqual(0, await factory.Count("reservations"));
        var saved = await Body(await factory.Send("GET", path + "/drafts/100", owner));
        Assert.AreEqual(Item(snapshot, "101").Get("key"), Item(saved.GetProperty("draft"), "101").Get("key"));
        var stored = (await factory.Gateway.Query("SELECT token,secret FROM tripit_state WHERE kind='access'", [], default)).First!.Value;
        Assert.AreNotEqual("access-token", stored.Text("token"));
        Assert.AreNotEqual("access-secret", stored.Text("secret"));
        var stateRows = (await factory.Gateway.Query("SELECT token,secret FROM tripit_state", [], default)).Rows;
        Assert.IsTrue(stateRows.All(row => row.Text("token") != "access-token" && row.Text("secret") != "access-secret"));
        var repeat = await factory.Send("POST", path + "/drafts", owner, new { providerTripId = "100" });
        Assert.AreEqual(HttpStatusCode.Created, repeat.StatusCode);
        Assert.AreEqual(1, await factory.Count("tripit_drafts"));
        var discard = await factory.Send("DELETE", path + "/drafts/100", owner);
        Assert.AreEqual(HttpStatusCode.OK, discard.StatusCode);
        Assert.AreEqual(0, await factory.Count("tripit_drafts"));
        var revoke = await factory.Send("DELETE", path + "/authorization", owner);
        Assert.AreEqual(HttpStatusCode.OK, revoke.StatusCode);
        var revoked = await Body(revoke);
        Assert.IsTrue(revoked.GetProperty("revoked").GetBoolean());
        Assert.AreEqual("revoked", revoked.Get("providerRevocation"));
        Assert.AreEqual(0, await factory.Count("tripit_state"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("GET", path + "/trips", owner)).StatusCode);
        Assert.IsTrue(handler.Calls.All(call => call.Method is "GET" or "POST" && (call.Method != "POST" || call.Path.StartsWith("/oauth/", StringComparison.Ordinal))));
        Assert.IsTrue(handler.Calls.Where(call => call.Path.StartsWith("/v1/", StringComparison.Ordinal)).All(call => call.Header.Contains("oauth_token=\"access-token\"", StringComparison.Ordinal)));
        Assert.IsTrue(handler.Calls.All(call => !call.Header.Contains("access-secret", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Public_callback_is_rate_limited_before_validation()
    {
        await using var factory = await Factory.Start(new Handler());
        for (var index = 0; index < 30; index++)
            Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("GET", TripItRegistration.CallbackPath, origin: "")).StatusCode);
        var rejected = await factory.Send("GET", TripItRegistration.CallbackPath, origin: "");
        Assert.AreEqual(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.AreEqual("too_many_requests", (await Body(rejected)).GetProperty("error").Get("code"));
    }

    [TestMethod]
    public async Task Throttling_denied_missing_fields_and_provider_errors_are_visible_and_redacted()
    {
        var handler = new Handler();
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        var start = await Body(await factory.Send("POST", path + "/authorization", owner));
        var callback = new Uri(Query(new Uri(start.Get("authorizationUrl")).Query, "oauth_callback"));
        await factory.Send("GET", callback.PathAndQuery + "&oauth_token=request-token", origin: "");
        handler.Failure = HttpStatusCode.TooManyRequests;
        var throttle = await factory.Send("GET", path + "/trips", owner);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, throttle.StatusCode);
        var failure = await Body(throttle);
        Assert.AreEqual("tripit_throttled", failure.GetProperty("error").Get("code"));
        Assert.AreEqual(37, failure.GetProperty("error").GetProperty("retryAfter").GetInt32());
        Assert.AreEqual("37", throttle.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.IsFalse((await throttle.Content.ReadAsStringAsync()).Contains("private-provider-sentinel", StringComparison.Ordinal));
        handler.Failure = HttpStatusCode.Forbidden;
        var denied = await factory.Send("GET", path + "/trips/100", owner);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.AreEqual("tripit_access_denied", (await Body(denied)).GetProperty("error").Get("code"));
        handler.Failure = HttpStatusCode.OK;
        handler.Error = true;
        var providerError = await factory.Send("GET", path + "/trips/100", owner);
        Assert.AreEqual(HttpStatusCode.BadGateway, providerError.StatusCode);
        Assert.AreEqual("tripit_provider_error", (await Body(providerError)).GetProperty("error").Get("code"));
        Assert.IsFalse((await providerError.Content.ReadAsStringAsync()).Contains("private-provider-sentinel", StringComparison.Ordinal));
        handler.Error = false;
        handler.Failure = HttpStatusCode.NotFound;
        var missing = await factory.Send("GET", path + "/trips/999", owner);
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.AreEqual("tripit_not_found", (await Body(missing)).GetProperty("error").Get("code"));
    }

    [TestMethod]
    public async Task OTel_has_only_allowlisted_operation_and_outcome_and_no_private_tags()
    {
        var handler = new Handler();
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var values = new List<(string Name, string[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == Observability.Source && instrument.Name.StartsWith("travel.tripit.", StringComparison.Ordinal))
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => values.Add((instrument.Name, tags.ToArray().Select(tag => tag.Key + "=" + tag.Value).ToArray())));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => values.Add((instrument.Name, tags.ToArray().Select(tag => tag.Key + "=" + tag.Value).ToArray())));
        listener.Start();
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        var start = await Body(await factory.Send("POST", path + "/authorization", owner));
        var callback = new Uri(Query(new Uri(start.Get("authorizationUrl")).Query, "oauth_callback"));
        await factory.Send("GET", callback.PathAndQuery + "&oauth_token=request-token", origin: "");
        await factory.Send("GET", path + "/trips", owner);
        Assert.IsTrue(values.Any(value => value.Name == "travel.tripit.count" && value.Tags.Contains("operation=oauth") && value.Tags.Contains("outcome=ok")));
        Assert.IsTrue(values.Any(value => value.Name == "travel.tripit.duration" && value.Tags.Contains("operation=read") && value.Tags.Contains("outcome=ok")));
        Assert.IsTrue(values.All(value => value.Tags.All(tag => tag.StartsWith("operation=", StringComparison.Ordinal) || tag.StartsWith("outcome=", StringComparison.Ordinal))));
    }

    [TestMethod]
    public async Task Optional_provider_revocation_failure_does_not_restore_local_tokens()
    {
        var handler = new Handler();
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        var start = await Body(await factory.Send("POST", path + "/authorization", owner));
        var callback = new Uri(Query(new Uri(start.Get("authorizationUrl")).Query, "oauth_callback"));
        await factory.Send("GET", callback.PathAndQuery + "&oauth_token=request-token", origin: "");
        handler.Failure = HttpStatusCode.ServiceUnavailable;
        var response = await factory.Send("DELETE", path + "/authorization", owner);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = await Body(response);
        Assert.IsTrue(result.GetProperty("revoked").GetBoolean());
        Assert.AreEqual("failed", result.Get("providerRevocation"));
        Assert.AreEqual("provider_revocation_failed", result.Get("warning"));
        Assert.AreEqual(0, await factory.Count("tripit_state"));
    }

    [TestMethod]
    public async Task Revoking_pending_authorization_discards_request_tokens()
    {
        var handler = new Handler();
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        await factory.Send("POST", path + "/authorization", owner);
        Assert.AreEqual(1, await factory.Count("tripit_state"));
        var revoke = await factory.Send("DELETE", path + "/authorization", owner);
        Assert.AreEqual(HttpStatusCode.OK, revoke.StatusCode);
        Assert.AreEqual(0, await factory.Count("tripit_state"));
        Assert.IsFalse(handler.Calls.Any(call => call.Path == "/oauth/revoke"));
    }

    [TestMethod]
    public async Task Revocation_during_callback_does_not_recreate_access_and_cleanup_is_bounded()
    {
        var handler = new Handler { PauseAccess = true };
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        var start = await Body(await factory.Send("POST", path + "/authorization", owner));
        var callback = new Uri(Query(new Uri(start.Get("authorizationUrl")).Query, "oauth_callback"));
        var pending = factory.Send("GET", callback.PathAndQuery + "&oauth_token=request-token", origin: "");
        await handler.AccessStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var revoke = await factory.Send("DELETE", path + "/authorization", owner);
        Assert.AreEqual(HttpStatusCode.OK, revoke.StatusCode, await revoke.Content.ReadAsStringAsync());
        handler.AccessRelease.SetResult();
        var completed = await pending;
        Assert.AreEqual(HttpStatusCode.Conflict, completed.StatusCode, await completed.Content.ReadAsStringAsync());
        Assert.AreEqual(0, await factory.Count("tripit_state"));
        Assert.AreEqual(1, handler.Calls.Count(call => call.Path == "/oauth/revoke"));
        Assert.IsFalse((await Body(await factory.Send("GET", path + "/status", owner))).GetProperty("authorized").GetBoolean());
        for (var index = 0; index < 60; index++)
            await factory.Gateway.Query("INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation) VALUES(?,?,?,?,?,?,?,?,?)",
                ["pending-" + index, owner.Trip, (await Body(await factory.Send("GET", "/api/v1/auth/session", owner))).Get("userId"),
                    "request", "synthetic", "synthetic", "2027-01-01T00:00:00Z", "2026-12-21T00:00:00Z", 0], default);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("DELETE", path + "/authorization", owner)).StatusCode);
        Assert.AreEqual(0, await factory.Count("tripit_state"));
    }

    [TestMethod]
    public async Task Revoked_initiating_session_cannot_complete_callback_even_with_correlation_cookie()
    {
        var handler = new Handler();
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        var start = await Body(await factory.Send("POST", path + "/authorization", owner));
        var callback = new Uri(Query(new Uri(start.Get("authorizationUrl")).Query, "oauth_callback"));
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("POST", "/api/v1/auth/logout", owner)).StatusCode);
        var completed = await factory.Send("GET", callback.PathAndQuery + "&oauth_token=request-token", origin: "");
        Assert.AreEqual(HttpStatusCode.Conflict, completed.StatusCode);
        Assert.AreEqual(1, await factory.Count("tripit_state"));
        Assert.IsFalse(handler.Calls.Any(call => call.Path == "/oauth/access_token"));
    }

    [TestMethod]
    public async Task Revocation_discards_selected_drafts_and_trip_delete_cascades_generation()
    {
        await using var factory = await Factory.Start(new Handler());
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        var start = await Body(await factory.Send("POST", path + "/authorization", owner));
        var callback = new Uri(Query(new Uri(start.Get("authorizationUrl")).Query, "oauth_callback"));
        await factory.Send("GET", callback.PathAndQuery + "&oauth_token=request-token", origin: "");
        Assert.AreEqual(HttpStatusCode.Created, (await factory.Send("POST", path + "/drafts", owner, new { providerTripId = "100" })).StatusCode);
        Assert.AreEqual(1, await factory.Count("tripit_drafts"));
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("DELETE", path + "/authorization", owner)).StatusCode);
        Assert.AreEqual(0, await factory.Count("tripit_drafts"));
        var user = (await Body(await factory.Send("GET", "/api/v1/auth/session", owner))).Get("userId");
        var trip = TokenService.NewId();
        const string now = "2026-12-21T00:00:00Z";
        await factory.Gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)",
            [trip, "tripit-cascade", "Synthetic cascade", now, now], default);
        await factory.Gateway.Query("INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES(?,?,1)", [trip, user], default);
        await factory.Gateway.Query("DELETE FROM trips WHERE id=?", [trip], default);
        Assert.AreEqual(0, (await factory.Gateway.Query("SELECT generation FROM tripit_generation WHERE trip_id=?", [trip], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Provider_validation_and_body_limits_are_measured_as_failures()
    {
        var handler = new Handler();
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        var start = await Body(await factory.Send("POST", path + "/authorization", owner));
        var callback = new Uri(Query(new Uri(start.Get("authorizationUrl")).Query, "oauth_callback"));
        await factory.Send("GET", callback.PathAndQuery + "&oauth_token=request-token", origin: "");
        var values = new List<(string Name, string[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) => { if (instrument.Meter.Name == Observability.Source && instrument.Name == "travel.tripit.count") meter.EnableMeasurementEvents(instrument); };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => values.Add((instrument.Name, tags.ToArray().Select(tag => tag.Key + "=" + tag.Value).ToArray())));
        listener.Start();
        handler.Error = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await factory.Send("GET", path + "/trips/100", owner)).StatusCode);
        handler.Error = false; handler.Failure = HttpStatusCode.Unauthorized;
        var denied = await factory.Send("GET", path + "/trips", owner);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.AreEqual("tripit_authorization_denied", (await Body(denied)).GetProperty("error").Get("code"));
        handler.Failure = HttpStatusCode.OK; handler.Oversized = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await factory.Send("GET", path + "/trips/100", owner)).StatusCode);
        handler.Oversized = false; handler.Invalid = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await factory.Send("GET", path + "/trips/100", owner)).StatusCode);
        Assert.IsTrue(values.Count(value => value.Tags.Contains("outcome=failure")) >= 3);
        Assert.IsTrue(values.Any(value => value.Tags.Contains("outcome=denied")));
        Assert.IsFalse(values.Any(value => value.Tags.Contains("outcome=ok")));
    }

    [TestMethod]
    [DataRow(2_000_000, false)]
    [DataRow(2_000_100, true)]
    public async Task Unknown_length_stream_rejects_only_after_the_byte_cap(int length, bool overflow)
    {
        var stream = new StreamingBody(length);
        var content = new StreamContent(stream);
        using var http = new HttpClient(new ResponseHandler(() => new(HttpStatusCode.OK) { Content = content }));
        var client = Provider(http);
        Assert.IsNull(content.Headers.ContentLength);

        if (overflow)
        {
            var exception = await Assert.ThrowsExactlyAsync<TripItException>(() =>
                client.GetTrip("100", new("synthetic-token", "synthetic-secret"), default));
            Assert.AreEqual(HttpStatusCode.BadGateway, exception.Status);
            Assert.AreEqual("tripit_invalid_response", exception.Code);
            Assert.AreEqual(2_000_001, stream.BytesRead);
        }
        else
        {
            var result = await client.GetTrip("100", new("synthetic-token", "synthetic-secret"), default);
            Assert.AreEqual("100", result.GetProperty("Trip").Get("id"));
            Assert.AreEqual(2_000_000, stream.BytesRead);
        }
    }

    [TestMethod]
    public async Task Stalled_stream_observes_the_explicit_body_deadline()
    {
        var stream = new StreamingBody(21, stallAtEnd: true);
        var content = new StreamContent(stream);
        using var http = new HttpClient(new ResponseHandler(() => new(HttpStatusCode.OK) { Content = content }))
        { Timeout = TimeSpan.FromMilliseconds(500) };
        var client = Provider(http);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.IsNull(content.Headers.ContentLength);

        var operation = client.GetTrip("100", new("synthetic-token", "synthetic-secret"), guard.Token);
        await stream.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var exception = await Assert.ThrowsExactlyAsync<TripItException>(() => operation);

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, exception.Status);
        Assert.AreEqual("tripit_timeout", exception.Code);
        Assert.AreEqual(21, stream.BytesRead);
        Assert.IsTrue(stream.CancellationObserved);
        Assert.IsFalse(guard.IsCancellationRequested);
    }

    [TestMethod]
    [DataRow(false, "oauth_token_secret=synthetic-secret")]
    [DataRow(true, "oauth_token_secret=synthetic-secret")]
    [DataRow(false, "oauth_token=synthetic-token")]
    [DataRow(true, "oauth_token=synthetic-token")]
    [DataRow(false, "oauth_token=&oauth_token_secret=synthetic-secret")]
    [DataRow(true, "oauth_token=synthetic-token&oauth_token_secret=%20")]
    [DataRow(false, "")]
    [DataRow(true, "")]
    public async Task OAuth_token_validation_rejects_missing_fields_without_success_telemetry(bool access, string body)
    {
        using var http = new HttpClient(new ResponseHandler(() => new(HttpStatusCode.OK) { Content = new StringContent(body) }));
        var client = Provider(http);
        var values = new List<(string Operation, string Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == Observability.Source && instrument.Name == "travel.tripit.count")
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var fields = tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value?.ToString());
            if (fields.TryGetValue("operation", out var operation) && operation == "oauth")
                values.Add((operation, fields["outcome"]!));
        });
        listener.Start();

        var exception = await Assert.ThrowsExactlyAsync<TripItException>(async () =>
        {
            if (access) await client.AccessToken(new("synthetic-request", "synthetic-secret"), default);
            else await client.RequestToken(default);
        });

        Assert.AreEqual(HttpStatusCode.BadGateway, exception.Status);
        Assert.AreEqual("tripit_invalid_response", exception.Code);
        Assert.HasCount(1, values);
        Assert.AreEqual(("oauth", "failure"), values[0]);
    }

    [TestMethod]
    public async Task Demoting_owner_clears_credentials_and_drafts()
    {
        var handler = new Handler();
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var next = await factory.Member(owner, "owner");
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        var start = await Body(await factory.Send("POST", path + "/authorization", owner));
        var callback = new Uri(Query(new Uri(start.Get("authorizationUrl")).Query, "oauth_callback"));
        await factory.Send("GET", callback.PathAndQuery + "&oauth_token=request-token", origin: "");
        await factory.Send("POST", path + "/drafts", owner, new { providerTripId = "100" });
        var member = (await Body(await factory.Send("GET", "/api/v1/auth/session", owner))).Get("userId");
        var changed = await factory.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{member}", next, new { role = "viewer" });
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode, await changed.Content.ReadAsStringAsync());
        Assert.AreEqual(0, await factory.Count("tripit_state"));
        Assert.AreEqual(0, await factory.Count("tripit_drafts"));
        Assert.AreEqual(0, (await factory.Gateway.Query(TripItStatement("Revoke"),
            ["generation", "access", owner.Trip, member, "2026-12-21T00:00:00Z", owner.Trip, member], default)).Rows.Count);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("GET", path + "/status", owner)).StatusCode);
        var restored = await factory.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{member}", next, new { role = "owner" });
        Assert.AreEqual(HttpStatusCode.OK, restored.StatusCode);
        Assert.IsFalse((await Body(await factory.Send("GET", path + "/status", owner))).GetProperty("authorized").GetBoolean());
    }

    [TestMethod]
    public async Task Ownership_loss_during_draft_selection_does_not_reactivate_a_stale_draft()
    {
        var handler = new Handler { PauseDraft = true };
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var next = await factory.Member(owner, "owner");
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        var start = await Body(await factory.Send("POST", path + "/authorization", owner));
        var callback = new Uri(Query(new Uri(start.Get("authorizationUrl")).Query, "oauth_callback"));
        await factory.Send("GET", callback.PathAndQuery + "&oauth_token=request-token", origin: "");
        var pending = factory.Send("POST", path + "/drafts", owner, new { providerTripId = "100" });
        await handler.DraftStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var member = (await Body(await factory.Send("GET", "/api/v1/auth/session", owner))).Get("userId");
        var change = $"/api/v1/trips/{owner.Trip}/members/{member}";
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("PUT", change, next, new { role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("PUT", change, next, new { role = "owner" })).StatusCode);
        handler.DraftRelease.SetResult();
        var selected = await pending;
        Assert.AreEqual(HttpStatusCode.Conflict, selected.StatusCode, await selected.Content.ReadAsStringAsync());
        Assert.AreEqual(0, await factory.Count("tripit_drafts"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await factory.Send("GET", path + "/drafts/100", owner)).StatusCode);
    }

    [TestMethod]
    [DataRow(false, 1, "revoke")]
    [DataRow(false, 2, "revoke")]
    [DataRow(true, 1, "revoke")]
    [DataRow(true, 2, "revoke")]
    [DataRow(false, 1, "demote")]
    [DataRow(false, 2, "demote")]
    [DataRow(true, 1, "demote")]
    [DataRow(true, 2, "demote")]
    [DataRow(false, 1, "replace")]
    [DataRow(false, 2, "replace")]
    [DataRow(true, 1, "replace")]
    [DataRow(true, 2, "replace")]
    public async Task Draft_pagination_rechecks_owner_and_credential_before_more_calls_and_return(bool select, int page, string change)
    {
        var handler = new Handler { PauseObjectPage = page };
        await using var factory = await Factory.Start(handler);
        var owner = await factory.Bootstrap();
        var next = change == "demote" ? await factory.Member(owner, "owner") : null;
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        var start = await Body(await factory.Send("POST", path + "/authorization", owner));
        var callback = new Uri(Query(new Uri(start.Get("authorizationUrl")).Query, "oauth_callback"));
        Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", callback.PathAndQuery + "&oauth_token=request-token", origin: "")).StatusCode);
        var pending = select ? factory.Send("POST", path + "/drafts", owner, new { providerTripId = "100" }) :
            factory.Send("GET", path + "/trips/100", owner);
        await handler.DraftStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (change == "revoke")
            Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("DELETE", path + "/authorization", owner)).StatusCode);
        else if (change == "demote")
        {
            var member = (await Body(await factory.Send("GET", "/api/v1/auth/session", owner))).Get("userId");
            var membership = $"/api/v1/trips/{owner.Trip}/members/{member}";
            Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("PUT", membership, next, new { role = "viewer" })).StatusCode);
        }
        else
        {
            handler.AccessToken = "replacement-token";
            handler.AccessSecret = "replacement-secret";
            var replacement = await Body(await factory.Send("POST", path + "/authorization", owner));
            var replacementCallback = new Uri(Query(new Uri(replacement.Get("authorizationUrl")).Query, "oauth_callback"));
            Assert.AreEqual(HttpStatusCode.OK, (await factory.Send("GET", replacementCallback.PathAndQuery + "&oauth_token=request-token", origin: "")).StatusCode);
        }
        handler.DraftRelease.SetResult();
        var response = await pending;
        Assert.AreEqual(change == "demote" ? HttpStatusCode.Forbidden : HttpStatusCode.Conflict, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Synthetic flight", StringComparison.Ordinal));
        Assert.AreEqual(page, handler.Calls.Count(call => call.Path.StartsWith("/v1/list/object/", StringComparison.Ordinal)));
        Assert.AreEqual(0, await factory.Count("tripit_drafts"));
    }

    [TestMethod]
    public async Task Targeted_invite_demotion_clears_remaining_private_state()
    {
        await using var factory = await Factory.Start(new Handler());
        var owner = await factory.Bootstrap();
        await factory.Member(owner, "owner");
        var member = (await Body(await factory.Send("GET", "/api/v1/auth/session", owner))).Get("userId");
        var path = $"/api/v1/trips/{owner.Trip}/integrations/tripit";
        for (var index = 0; index < 80; index++)
            await factory.Gateway.Query("INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation) VALUES(?,?,?,?,?,?,?,?,?)",
                ["pending-" + index, owner.Trip, member, "request", "synthetic", "synthetic", "2027-01-01T00:00:00Z", "2026-12-21T00:00:00Z", 0], default);
        var invitation = await factory.Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role = "viewer", targetUserId = member });
        Assert.AreEqual(HttpStatusCode.Created, invitation.StatusCode, await invitation.Content.ReadAsStringAsync());
        var accepted = await factory.Send("POST", "/api/v1/auth/accept-invite", owner, new { token = (await Body(invitation)).Get("token") });
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        Assert.AreEqual(owner.Token, accepted.Headers.GetValues("Set-Cookie")
            .Single(header => header.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal)).Split(';')[0].Split('=', 2)[1]);
        Assert.AreEqual(0, await factory.Count("tripit_state"));
        CollectionAssert.Contains(factory.Gateway.Statements, TripItStatement("DeleteOwnerState"));
        CollectionAssert.Contains(factory.Gateway.Statements, TripItStatement("DeleteOwnerDrafts"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("GET", path + "/status", owner)).StatusCode);
    }

    [TestMethod]
    public void Mapping_preserves_parent_ids_stable_segments_checkout_and_cancellation()
    {
        var value = JsonDocument.Parse("""
            {"Trip":{"id":"100","display_name":"Synthetic"},"AirObject":{"id":"101","is_cancelled":true,"Segment":[
              {"StartDateTime":{"date":"2027-04-02","time":"09:30","timezone":"Asia/Singapore","utc_offset":"+15:00"},"start_airport_code":"A","end_airport_code":"B"},
              {"StartDateTime":{"date":"2027-04-03","time":"10:30","timezone":"UTC"},"start_airport_code":"B","end_airport_code":"C"}]},
             "LodgingObject":{"id":"102","StartDateTime":{"date":"2027-04-02"},"EndDateTime":{"date":"2027-04-04"}}}
            """).RootElement;
        var draft = TripItDrafts.Map("100", value, DateTimeOffset.UtcNow);
        var flight = draft.Items.Where(item => item.Kind == "Flight").ToArray();
        Assert.AreEqual(2, flight.Length);
        Assert.IsTrue(flight.All(item => item.Cancelled && item.Status.Status == "Cancelled" && item.Status.Value == "cancelled" &&
            item.Reference.Value == "101" && item.ProviderObjectId == "101"));
        Assert.AreEqual("2027-04-02T01:30:00Z", flight[0].Time!.StartsAtUtc);
        var lodging = draft.Items.Single(item => item.Kind == "Lodging");
        Assert.AreEqual("2027-04-02", lodging.Time!.LocalStart);
        Assert.AreEqual("2027-04-04", lodging.Time.LocalEnd);
        var reversed = JsonSerializer.SerializeToElement(new { Trip = value.GetProperty("Trip"), AirObject = new
        { id = "101", is_cancelled = true, Segment = value.GetProperty("AirObject").GetProperty("Segment").EnumerateArray().Reverse().ToArray() } });
        var reordered = TripItDrafts.Map("100", reversed, DateTimeOffset.UtcNow);
        CollectionAssert.AreEquivalent(flight.Select(item => item.Key).ToArray(), reordered.Items.Where(item => item.Kind == "Flight").Select(item => item.Key).ToArray());
        Assert.IsTrue(draft.Warnings.Contains("missing_segment_id:air"));
        var added = JsonSerializer.SerializeToElement(new { Trip = value.GetProperty("Trip"), AirObject = new
        { id = "101", is_cancelled = true, Segment = value.GetProperty("AirObject").GetProperty("Segment").EnumerateArray().Append(JsonSerializer.SerializeToElement(new
        { StartDateTime = new { date = "2027-04-05" }, start_airport_code = "C", end_airport_code = "D" })).ToArray() } });
        var expanded = TripItDrafts.Map("100", added, DateTimeOffset.UtcNow);
        Assert.IsTrue(flight.All(item => expanded.Items.Any(next => next.Key == item.Key)));
    }

    [TestMethod]
    public void Normalized_keys_match_contract_and_provenance_is_stable()
    {
        Assert.AreEqual("D9A8014248C359A2387AFCD2D700F6804261AE58ECF1194FB63405103191658C", TripItDrafts.Key("100"));
        Assert.AreNotEqual(TripItDrafts.Key("100"), TripItDrafts.Key("101"));
    }

    private static string Query(string query, string key) => Uri.UnescapeDataString(query.TrimStart('?').Split('&').Single(part => part.StartsWith(key + "=", StringComparison.Ordinal)).Split('=', 2)[1]);
    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
    private static JsonElement Item(JsonElement draft, string reference) => draft.GetProperty("items").EnumerateArray()
        .Single(item => item.GetProperty("reference").Get("value") == reference);
    private static string TripItStatement(string name) => (string)typeof(TripItClient).Assembly.GetType("Travel.Api.Data.TripItSql")!
        .GetField(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;
    private static TripItClient Provider(HttpClient http) => new(http, Options.Create(new TravelOptions
    { TripIt = new() { Enabled = true, ConsumerKey = "consumer", ConsumerSecret = "consumer-secret" } }), TimeProvider.System);

    private sealed class Factory(WebApplication app, TestGateway gateway, HttpClient client) : IAsyncDisposable
    {
        public TestGateway Gateway { get; } = gateway;
        public static async Task<Factory> Start(Handler handler)
        {
            var gateway = new TestGateway();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin, ["Travel:TripIt:Enabled"] = "true",
                ["Travel:TripIt:ConsumerKey"] = "consumer", ["Travel:TripIt:ConsumerSecret"] = "consumer-secret",
                ["Travel:TripIt:CallbackUrl"] = "https://travel.test/api/v1/integrations/tripit/callback",
                ["Travel:TripIt:TokenProtectionKey"] = Protection, ["Travel:TripIt:RevocationUrl"] = "https://api.tripit.com/oauth/revoke"
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(gateway);
            builder.Services.AddHttpClient<TripItClient>().ConfigurePrimaryHttpMessageHandler(() => handler);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new(app, gateway, app.GetTestClient());
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", body: new { displayName = "Synthetic owner", tripTitle = "Synthetic trip", tripSlug = "synthetic" }, secret: Secret);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Auth(response);
        }

        public async Task<Session> Member(Session owner, string role)
        {
            var invite = await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role });
            var inviteBody = await Body(invite);
            var redeemed = await Send("POST", "/api/v1/auth/accept-invite", body: new { token = inviteBody.Get("token"), displayName = "Synthetic " + role });
            return await Auth(redeemed);
        }

        private readonly Dictionary<string, string> correlations = new(StringComparer.Ordinal);
        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, string origin = Origin,
            string? secret = null, string? correlation = null, bool sendCorrelation = true)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (origin.Length != 0) request.Headers.Add("Origin", origin);
            var cookies = new List<string>();
            if (session is not null)
            {
                cookies.Add($"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            if (sendCorrelation && path.StartsWith(TripItRegistration.CallbackPath, StringComparison.Ordinal) && path.Contains("state=", StringComparison.Ordinal))
            {
                var state = Query(path.Split('?', 2)[1], "state");
                var name = TripItRegistration.CookiePrefix + state;
                if (correlation is not null) cookies.Add(name + "=" + correlation);
                else if (correlations.TryGetValue(name, out var value)) cookies.Add(name + "=" + value);
            }
            if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
            if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
            var response = await client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
                foreach (var header in values.Where(value => value.StartsWith(TripItRegistration.CookiePrefix, StringComparison.Ordinal)))
                {
                    var parts = header.Split(';')[0].Split('=', 2);
                    correlations[parts[0]] = parts[1];
                }
            return response;
        }

        public async Task<int> Count(string table) => (int)(await Gateway.Query("SELECT COUNT(*) AS count FROM " + table, [], default)).First!.Value.Number("count");

        private static async Task<Session> Auth(HttpResponseMessage response)
        {
            var body = await Body(response);
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.Get("tripId"), cookie.Split(';')[0].Split('=', 2)[1], body.Get("csrfToken"));
        }

        public async ValueTask DisposeAsync() { client.Dispose(); await app.DisposeAsync(); Gateway.Dispose(); }
    }

    private sealed record Session(string Trip, string Token, string Csrf);

    private sealed class ResponseHandler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response());
    }

    private sealed class StreamingBody(int length, bool stallAtEnd = false) : Stream
    {
        private static readonly byte[] Prefix = Encoding.UTF8.GetBytes("""{"Trip":{"id":"100"}}""");
        public int BytesRead { get; private set; }
        public bool CancellationObserved { get; private set; }
        public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, length - BytesRead);
            for (var index = 0; index < count; index++)
            {
                var position = BytesRead + index;
                buffer[index] = position < Prefix.Length ? Prefix[position] : (byte)' ';
            }
            BytesRead += count;
            return count;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (BytesRead < length) return Read(buffer.Span);
            if (!stallAtEnd) return 0;
            Stalled.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancellationObserved = true;
                throw;
            }
            return 0;
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public List<(string Method, string Path, string Header)> Calls { get; } = [];
        public HttpStatusCode Failure { get; set; } = HttpStatusCode.OK;
        public bool Error { get; set; }
        public bool Invalid { get; set; }
        public bool Oversized { get; set; }
        public bool PauseAccess { get; set; }
        public bool PauseDraft { get; set; }
        public int? PauseObjectPage { get; set; }
        public string AccessToken { get; set; } = "access-token";
        public string AccessSecret { get; set; } = "access-secret";
        public TaskCompletionSource AccessStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AccessRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DraftStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DraftRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method.Method, path, request.Headers.Authorization?.ToString() ?? ""));
            if (Failure != HttpStatusCode.OK)
            {
                var error = new HttpResponseMessage(Failure) { Content = new StringContent("private-provider-sentinel") };
                if (Failure == HttpStatusCode.TooManyRequests) error.Headers.RetryAfter = new(TimeSpan.FromSeconds(37));
                return error;
            }
            if (Error) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"Error":{"description":"private-provider-sentinel"}}""") };
            if (Oversized) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 2_000_001)) };
            if (Invalid) return Text("{invalid");
            if (path == "/oauth/request_token") return Text("oauth_token=request-token&oauth_token_secret=request-secret");
            if (path == "/oauth/access_token")
            {
                if (PauseAccess) { AccessStarted.SetResult(); await AccessRelease.Task.WaitAsync(cancellationToken); }
                return Text("oauth_token=" + AccessToken + "&oauth_token_secret=" + AccessSecret);
            }
            if (path == "/oauth/revoke") return Text("");
            if (path.StartsWith("/v1/get/note/", StringComparison.Ordinal)) return Text("""{"NoteObject":{"id":"110","trip_id":"100","display_name":"Synthetic note"}}""");
            if (path.StartsWith("/v1/list/trip/", StringComparison.Ordinal)) return Text("""{"Trip":[{"id":"100","display_name":"Synthetic trip","start_date":"2027-04-02","end_date":"2027-04-04"}],"page_num":1,"max_page":2}""");
            if (path.StartsWith("/v1/get/trip/", StringComparison.Ordinal))
            {
                if (PauseDraft) { DraftStarted.SetResult(); await DraftRelease.Task.WaitAsync(cancellationToken); }
                if (request.RequestUri!.AbsolutePath.Contains("/include_objects/true", StringComparison.Ordinal)) return Text("""{"Error":{"description":"unexpected inline objects"}}""");
                return Text("""
                    {"Trip":{"id":"100","display_name":"Synthetic trip","start_date":"2027-04-02","end_date":"2027-04-04","primary_location":"Synthetic location"},
                     "LodgingObject":{"id":"102","trip_id":"100","display_name":"Synthetic hotel","StartDateTime":{"date":"2027-04-02","time":"15:00","timezone":"Asia/Singapore","utc_offset":"+08:00"}}}
                    """);
            }
            if (path.StartsWith("/v1/list/object/", StringComparison.Ordinal))
            {
                var page = path.Contains("/page_num/1/", StringComparison.Ordinal) ? 1 : 2;
                if (PauseObjectPage == page) { DraftStarted.SetResult(); await DraftRelease.Task.WaitAsync(cancellationToken); }
                return Text(page == 1 ?
                    """{"AirObject":{"id":"101","trip_id":"100","display_name":"Synthetic flight","Segment":{"id":"111","StartDateTime":{"date":"2027-04-02","time":"09:30:00","timezone":"Asia/Singapore","utc_offset":"+08:00"},"start_airport_code":"SFO","end_airport_code":"SIN"}},"CarObject":{"id":"103","trip_id":"100","display_name":"Synthetic car"},"ParkingObject":{"id":"104","display_name":"Synthetic parking"},"RailObject":{"id":"105","display_name":"Synthetic rail"},"TransportObject":{"id":"106","display_name":"Synthetic transfer"},"CruiseObject":{"id":"107","display_name":"Synthetic cruise"},"RestaurantObject":{"id":"108","display_name":"Synthetic restaurant"},"ActivityObject":{"id":"109","display_name":"Synthetic activity"},"NoteObject":{"id":"110","trip_id":"100","text":"private-provider-sentinel"},"max_page":2,"Warning":{"description":"private-provider-sentinel"}}""" :
                    """{"AirObject":{"id":"112","trip_id":"100","display_name":"Synthetic cancelled","is_cancelled":true},"max_page":2}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    }
}
