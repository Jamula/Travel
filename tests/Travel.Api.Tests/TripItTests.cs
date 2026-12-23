using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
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
        var authorization = await Body(start);
        var uri = new Uri(authorization.Get("authorizationUrl"));
        Assert.AreEqual("www.tripit.com", uri.Host);
        var callback = new Uri(Query(uri.Query, "oauth_callback"));
        var state = Query(callback.Query, "state");
        Assert.IsTrue(TokenService.IsToken(state));
        var callbackPath = callback.PathAndQuery;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("GET", callbackPath, origin: "")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("GET", callbackPath + "&oauth_token=wrong", origin: "")).StatusCode);
        var complete = await factory.Send("GET", callbackPath + "&oauth_token=request-token", origin: "");
        Assert.AreEqual(HttpStatusCode.OK, complete.StatusCode, await complete.Content.ReadAsStringAsync());
        Assert.IsTrue((await Body(complete)).GetProperty("authorized").GetBoolean());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await factory.Send("GET", callbackPath + "&oauth_token=request-token", origin: "")).StatusCode);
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
        Assert.AreEqual("Flight", snapshot.GetProperty("items")[1].Get("kind"));
        Assert.AreEqual("Suggested", snapshot.GetProperty("items")[1].GetProperty("title").Get("status"));
        Assert.AreEqual("Unverified", snapshot.GetProperty("items")[1].GetProperty("status").Get("status"));
        Assert.AreEqual("2027-04-02T01:30:00Z", snapshot.GetProperty("items")[1].GetProperty("time").Get("startsAtUtc"));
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
        Assert.AreEqual(snapshot.GetProperty("items")[1].Get("key"), saved.GetProperty("draft").GetProperty("items")[1].Get("key"));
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
    public void Normalized_keys_match_contract_and_provenance_is_stable()
    {
        Assert.AreEqual("D9A8014248C359A2387AFCD2D700F6804261AE58ECF1194FB63405103191658C", TripItDrafts.Key("100"));
        Assert.AreNotEqual(TripItDrafts.Key("100"), TripItDrafts.Key("101"));
    }

    private static string Query(string query, string key) => Uri.UnescapeDataString(query.TrimStart('?').Split('&').Single(part => part.StartsWith(key + "=", StringComparison.Ordinal)).Split('=', 2)[1]);
    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
    private static JsonElement Item(JsonElement draft, string reference) => draft.GetProperty("items").EnumerateArray()
        .Single(item => item.GetProperty("reference").Get("value") == reference);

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

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, string origin = Origin, string? secret = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (origin.Length != 0) request.Headers.Add("Origin", origin);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
            return await client.SendAsync(request);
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

    private sealed class Handler : HttpMessageHandler
    {
        public List<(string Method, string Path, string Header)> Calls { get; } = [];
        public HttpStatusCode Failure { get; set; } = HttpStatusCode.OK;
        public bool Error { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method.Method, path, request.Headers.Authorization?.ToString() ?? ""));
            if (Failure != HttpStatusCode.OK)
            {
                var error = new HttpResponseMessage(Failure) { Content = new StringContent("private-provider-sentinel") };
                if (Failure == HttpStatusCode.TooManyRequests) error.Headers.RetryAfter = new(TimeSpan.FromSeconds(37));
                return Task.FromResult(error);
            }
            if (Error) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"Error":{"description":"private-provider-sentinel"}}""") });
            if (path == "/oauth/request_token") return Task.FromResult(Text("oauth_token=request-token&oauth_token_secret=request-secret"));
            if (path == "/oauth/access_token") return Task.FromResult(Text("oauth_token=access-token&oauth_token_secret=access-secret"));
            if (path == "/oauth/revoke") return Task.FromResult(Text(""));
            if (path.StartsWith("/v1/get/note/", StringComparison.Ordinal)) return Task.FromResult(Text("""{"NoteObject":{"id":"110","trip_id":"100","display_name":"Synthetic note"}}"""));
            if (path.StartsWith("/v1/list/trip/", StringComparison.Ordinal)) return Task.FromResult(Text("""{"Trip":[{"id":"100","display_name":"Synthetic trip","start_date":"2027-04-02","end_date":"2027-04-04"}],"page_num":1,"max_page":2}"""));
            if (path.StartsWith("/v1/get/trip/", StringComparison.Ordinal))
                return Task.FromResult(Text("""
                    {"Trip":{"id":"100","display_name":"Synthetic trip","start_date":"2027-04-02","end_date":"2027-04-04","primary_location":"Synthetic location"},
                     "AirObject":{"id":"101","trip_id":"100","display_name":"Synthetic flight","Segment":{"id":"111","StartDateTime":{"date":"2027-04-02","time":"09:30:00","timezone":"Asia/Singapore","utc_offset":"+08:00"},"start_airport_code":"SFO","end_airport_code":"SIN"}},
                     "LodgingObject":{"id":"102","trip_id":"100","display_name":"Synthetic hotel","StartDateTime":{"date":"2027-04-02","time":"15:00","timezone":"Asia/Singapore","utc_offset":"+08:00"}},
                     "CarObject":{"id":"103","trip_id":"100","display_name":"Synthetic car"},"ParkingObject":{"id":"104","display_name":"Synthetic parking"},
                     "RailObject":{"id":"105","display_name":"Synthetic rail"},"TransportObject":{"id":"106","display_name":"Synthetic transfer"},
                     "CruiseObject":{"id":"107","display_name":"Synthetic cruise"},"RestaurantObject":{"id":"108","display_name":"Synthetic restaurant"},
                     "ActivityObject":{"id":"109","display_name":"Synthetic activity"},"NoteObject":{"id":"110","trip_id":"100","text":"private-provider-sentinel"}}
                    """));
            if (path.StartsWith("/v1/list/object/", StringComparison.Ordinal))
                return Task.FromResult(Text(path.Contains("/page_num/1/", StringComparison.Ordinal) ?
                    """{"AirObject":{"id":"101","trip_id":"100","display_name":"Synthetic flight","Segment":{"id":"111","StartDateTime":{"date":"2027-04-02","time":"09:30:00","timezone":"Asia/Singapore","utc_offset":"+08:00"},"start_airport_code":"SFO","end_airport_code":"SIN"}},"max_page":2,"Warning":{"description":"private-provider-sentinel"}}""" :
                    """{"AirObject":{"id":"112","trip_id":"100","display_name":"Synthetic cancelled","is_cancelled":true},"max_page":2}"""));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    }
}
