using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenTelemetry.Exporter;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class CoverageGapPlatformBranchesTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-bootstrap-secret-for-test-only-0001";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task Mcp_invoke_rejects_absent_and_invalid_tool_arguments()
    {
        await using var host = await PlatformHost.Start();
        var owner = await host.Bootstrap();
        var write = await host.Grant(owner, "write");
        var read = await host.Grant(owner, "read");
        var trip = owner.Trip;

        Assert.AreEqual(-32602, (await host.Tool(read, "travel.get_trip", new { tripId = trip, note = "extra" })).Code);
        Assert.AreEqual(-32004, (await host.Tool(read, "travel.get_trip", new { tripId = Guid.NewGuid().ToString("D") })).Code);

        foreach (var arguments in new object[]
        {
            new { tripId = trip, sourceKey = 1 },
            new { tripId = trip, sourceKey = "bad key" },
            new { tripId = trip, sourceKey = "" },
            new { tripId = trip, prompt = 1 },
            new { tripId = trip, prompt = new string('p', 501) }
        })
            Assert.AreEqual(-32602, (await host.Tool(read, "travel.suggest_itinerary", arguments)).Code, arguments.ToString());

        var raw = new (string Name, string Json)[]
        {
            ("travel.update_trip", $$"""{"tripId":"{{trip}}","title":"Renamed","revision":1}"""),
            ("travel.update_trip", $$"""{"tripId":"{{trip}}","title":"Renamed","revision":1,"idempotencyKey":"bad key"}"""),
            ("travel.update_trip", $$"""{"tripId":"{{trip}}","title":" ","revision":1,"idempotencyKey":"title-blank"}"""),
            ("travel.update_trip", $$"""{"tripId":"{{trip}}","title":"{{new string('t', 121)}}","revision":1,"idempotencyKey":"title-long"}"""),
            ("travel.update_trip", $$"""{"tripId":"{{trip}}","revision":1,"idempotencyKey":"title-missing"}"""),
            ("travel.update_trip", $$"""{"tripId":"{{trip}}","title":"Renamed","revision":0,"idempotencyKey":"revision-zero"}"""),
            ("travel.update_trip", $$"""{"tripId":"{{trip}}","title":"Renamed","revision":"1","idempotencyKey":"revision-text"}"""),
            ("travel.update_trip", $$"""{"tripId":"{{trip}}","title":"Renamed","revision":1.5,"idempotencyKey":"revision-fraction"}"""),
            ("travel.approve_action", $$"""{"tripId":"{{trip}}","target":"hotel","idempotencyKey":"action-missing"}"""),
            ("travel.approve_action", $$"""{"tripId":"{{trip}}","action":"fly","target":"hotel","idempotencyKey":"action-unknown"}"""),
            ("travel.approve_action", $$"""{"tripId":"{{trip}}","action":"booking","idempotencyKey":"target-missing"}"""),
            ("travel.approve_action", $$"""{"tripId":"{{trip}}","action":"booking","target":"bad target","idempotencyKey":"target-shape"}"""),
            ("travel.approve_action", $$"""{"tripId":"{{trip}}","action":"booking","target":"hotel","decision":1,"idempotencyKey":"decision-number"}"""),
            ("travel.approve_action", $$"""{"tripId":"{{trip}}","action":"booking","target":"hotel","decision":"hold","idempotencyKey":"decision-unknown"}"""),
            ("travel.approve_action", $$"""{"tripId":"{{trip}}","action":"booking","target":"hotel","approved":"yes","idempotencyKey":"approved-text"}"""),
            ("travel.approve_action", $$"""{"tripId":"{{trip}}","action":"booking","target":"hotel","decision":"approve","approved":true,"idempotencyKey":"approved-and-decision"}"""),
            ("travel.approve_action", $$"""{"tripId":"{{trip}}","action":"booking","target":"hotel","decision":"approve","approvalId":"{{Guid.NewGuid():D}}","idempotencyKey":"approval-on-approve"}"""),
            ("travel.approve_action", $$"""{"tripId":"{{trip}}","action":"booking","target":"hotel","decision":"reject","approvalId":"not-a-guid","idempotencyKey":"approval-invalid"}"""),
            ("travel.external_action", $$"""{"tripId":"{{trip}}","action":"booking","target":"hotel","idempotencyKey":"external-missing"}"""),
            ("travel.external_action", $$"""{"tripId":"{{trip}}","action":"booking","target":"hotel","approvalId":"not-a-guid","idempotencyKey":"external-invalid"}""")
        };
        foreach (var (name, json) in raw)
            Assert.AreEqual(-32602, (await host.ToolRaw(write, name, json)).Code, name + " " + json);
    }

    [TestMethod]
    public async Task Mcp_invoke_covers_snapshot_version_and_idempotent_races()
    {
        await using var host = await PlatformHost.Start();
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, "read");
        var write = await host.Grant(owner, "write");
        var trip = owner.Trip;

        host.Script.Override = (sql, _) => IsTripLookup(sql) ? None : null;
        Assert.AreEqual(-32004, (await host.Tool(read, "travel.get_trip", new { tripId = trip })).Code);
        host.Script.Override = (sql, _) => sql.Contains("atomic_snapshot", StringComparison.Ordinal) ? None : null;
        Assert.AreEqual(-32004, (await host.Tool(read, "travel.suggest_itinerary", new { tripId = trip })).Code);

        host.Script.Override = (sql, _) => sql.Contains("atomic_snapshot", StringComparison.Ordinal)
            ? Rows(Suggestion("1", atomic: null, includeVersion: false)) : null;
        Assert.AreEqual(-32004, (await host.Tool(read, "travel.suggest_itinerary", new { tripId = trip, sourceKey = "template" })).Code);

        var versions = new Queue<string>(["9", "1"]);
        host.Script.Override = (sql, _) =>
        {
            if (sql.Contains("atomic_snapshot", StringComparison.Ordinal)) return Rows(Suggestion("1", atomic: 0));
            if (sql.Contains("AS version FROM trips", StringComparison.Ordinal)) return Rows(new { version = versions.Dequeue() });
            return null;
        };
        var retried = await host.Tool(read, "travel.suggest_itinerary", new { tripId = trip, prompt = "museum" });
        Assert.AreEqual(HttpStatusCode.OK, retried.Status);
        Assert.AreEqual("suggested", retried.Structured.GetProperty("status").GetString());
        Assert.AreEqual(0, versions.Count);

        host.Script.Override = (sql, _) => sql.Contains("atomic_snapshot", StringComparison.Ordinal)
            ? Rows(Suggestion("1", atomic: true)) : null;
        var atomic = await host.Tool(read, "travel.suggest_itinerary", new { tripId = trip });
        Assert.AreEqual("suggested", atomic.Structured.GetProperty("status").GetString());
        Assert.AreEqual("stale", atomic.Structured.GetProperty("suggestions")[0].GetProperty("sourceStatus").GetString());

        var title = "Renamed";
        const long revision = 1L;
        var fingerprint = Fingerprint("travel.update_trip", trip, title, revision, null, null, null, "approve");
        var finds = 0;
        host.Script.Override = (sql, _) =>
        {
            if (sql.Contains("FROM mcp_commands WHERE actor_id=? AND trip_id=? AND request_key=?", StringComparison.Ordinal))
            {
                finds++;
                return finds == 1 ? None : Rows(new { id = "cmd", tool = "travel.update_trip", fingerprint, result = "{\"tripId\":\"synthetic\"}" });
            }
            if (sql.StartsWith("INSERT INTO mcp_commands", StringComparison.Ordinal)) return None;
            return null;
        };
        var replay = await host.Tool(write, "travel.update_trip", new { tripId = trip, title, revision, idempotencyKey = "race-match" });
        Assert.AreEqual(HttpStatusCode.OK, replay.Status);
        Assert.AreEqual("synthetic", replay.Structured.GetProperty("tripId").GetString());

        finds = 0;
        host.Script.Override = (sql, _) =>
        {
            if (!sql.Contains("FROM mcp_commands WHERE actor_id=? AND trip_id=? AND request_key=?", StringComparison.Ordinal))
                return sql.StartsWith("INSERT INTO mcp_commands", StringComparison.Ordinal) ? None : null;
            finds++;
            if (finds == 1) return None;
            return Rows(new { id = "cmd", tool = "travel.approve_action", fingerprint, result = "{\"ok\":true}" });
        };
        Assert.AreEqual(-32009, (await host.Tool(write, "travel.update_trip", new { tripId = trip, title, revision, idempotencyKey = "race-tool" })).Code);

        finds = 0;
        host.Script.Override = (sql, _) =>
        {
            if (!sql.Contains("FROM mcp_commands WHERE actor_id=? AND trip_id=? AND request_key=?", StringComparison.Ordinal))
                return sql.StartsWith("INSERT INTO mcp_commands", StringComparison.Ordinal) ? None : null;
            finds++;
            return finds == 1 ? None : Rows(new { id = "cmd", tool = "travel.update_trip", fingerprint = "different", result = "{\"ok\":true}" });
        };
        Assert.AreEqual(-32009, (await host.Tool(write, "travel.update_trip", new { tripId = trip, title, revision, idempotencyKey = "race-fingerprint" })).Code);

        host.Script.Override = (sql, _) => sql.Contains("mcp_commands", StringComparison.Ordinal) ? None : null;
        Assert.AreEqual(-32009, (await host.Tool(write, "travel.update_trip", new { tripId = trip, title, revision, idempotencyKey = "race-empty" })).Code);
        Assert.AreEqual(-32003, (await host.Tool(write, "travel.external_action", new
        {
            tripId = trip, action = "booking", target = "hotel", approvalId = Guid.NewGuid().ToString("D"), idempotencyKey = "race-external"
        })).Code);
    }

    [TestMethod]
    public async Task Mcp_oauth_validate_keys_discovery_and_store_cover_remaining_branches()
    {
        using var signer = new Signer("RS256");
        var rejected = new OauthFixture(signer, (_, _) => Task.FromResult(Json(new { keys = new[] { signer.Jwk("key") } })), pinned: true);
        rejected.Options.McpOAuthIssuers[0].Algorithms = ["ES256"];
        Assert.IsNull(await rejected.Validate(signer.Token("key", "read")));

        var keysEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseKeys = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timed = new OauthFixture(signer, async (uri, _) =>
        {
            if (!uri.Contains("/.well-known/", StringComparison.Ordinal))
            {
                keysEntered.TrySetResult();
                await releaseKeys.Task;
            }
            return uri.Contains("/.well-known/", StringComparison.Ordinal)
                ? Json(new { issuer = OauthFixture.Issuer, jwks_uri = OauthFixture.Keys })
                : Json(new { keys = new[] { signer.Jwk("key") } });
        });
        var expiring = signer.Token("key", "read", expiry: timed.Clock.GetUtcNow().AddSeconds(1).ToUnixTimeSeconds());
        var slow = timed.Validate(expiring);
        await keysEntered.Task;
        timed.Clock.Advance(TimeSpan.FromSeconds(2));
        releaseKeys.SetResult();
        Assert.IsNull(await slow);

        foreach (var claims in new Dictionary<string, object?>[]
        {
            new() { ["exp"] = null },
            new() { ["nbf"] = timed.Clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds() },
            new() { ["nbf"] = "later" },
            new() { ["iat"] = timed.Clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds() },
            new() { ["iat"] = false },
            new() { ["azp"] = 1 },
            new() { ["azp"] = " " },
            new() { ["aud"] = new[] { Origin, Origin } }
        })
            Assert.IsNull(await timed.Validate(signer.Token("key", "read", claims: claims)));

        var headerCases = new Dictionary<string, object?>[]
        {
            new() { ["alg"] = "HS256" },
            new() { ["kid"] = "" },
            new() { ["kid"] = new string('k', 257) },
            new() { ["crit"] = new[] { "b64" } },
            new() { ["b64"] = false },
            new() { ["jku"] = "https://issuer.test/keys" },
            new() { ["x5c"] = new[] { "synthetic" } }
        };
        foreach (var headers in headerCases)
            Assert.IsNull(await timed.Validate(signer.Token("key", "read", headers: headers)));

        var invalidDocuments = new Func<string, HttpResponseMessage>[]
        {
            _ => Raw("{\"keys\":[{\"kty\":\"RSA\",\"kty\":\"RSA\"}]}"),
            _ => Json(new { keys = new object[] { 1, "text" } }),
            _ => Json(new { keys = new[] { new { kty = "RSA", kid = "a\nb", n = "abc", e = "AQAB" } } }),
            _ => Json(new { keys = new[] { new { kty = "oct", kid = "key" } } }),
            _ => Json(new { keys = new[] { new { kty = "RSA", kid = "key", alg = 1, n = "abc", e = "AQAB" } } }),
            _ => Json(new { keys = new[] { new { kty = "EC", kid = "key", crv = "P-256", x = "aa", y = "bb" } } })
        };
        foreach (var document in invalidDocuments)
        {
            var fixture = new OauthFixture(signer, (uri, _) => Task.FromResult(document(uri)), pinned: true);
            Assert.IsNull(await fixture.Validate(signer.Token("key", "read")));
        }

        using var ec = new Signer("ES256");
        var genericEc = new OauthFixture(ec, (_, _) => Task.FromResult(Json(new { keys = new[] { ec.Jwk("key", algorithm: null, use: null) } })), pinned: true);
        Assert.AreEqual("read", (await genericEc.Validate(ec.Token("key", "read")))!.Scope);

        var refresh = new OauthFixture(signer, (uri, _) => Task.FromResult(uri.EndsWith("/missing", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Json(new { keys = new[] { signer.Jwk("old") } })), pinned: true);
        Assert.AreEqual("read", (await refresh.Validate(signer.Token("old", "read")))!.Scope);
        refresh.Handler = (_, _) => Task.FromResult(Raw("not-json"));
        Assert.IsNull(await refresh.Validate(signer.Token("missing", "read")));
        refresh.Handler = (_, _) => Task.FromResult(Json(new { }));
        Assert.IsNull(await refresh.Validate(signer.Token("other", "read")));

        await FillKeyCache(signer, expireOne: false);
        await FillKeyCache(signer, expireOne: true);

        var discovery = new OauthFixture(signer, (uri, _) => Task.FromResult(uri.Contains("/.well-known/", StringComparison.Ordinal)
            ? Json(new { issuer = OauthFixture.Issuer, jwks_uri = OauthFixture.Keys })
            : Json(new { keys = new[] { signer.Jwk("key") } })));
        Assert.AreEqual("read", (await discovery.Validate(signer.Token("key", "read")))!.Scope);
        var cached = await discovery.Discover(OauthFixture.Issuer, new Uri("https://issuer.test/other-keys"));
        Assert.AreEqual(OauthFixture.Keys, cached!.AbsoluteUri);
        var cooled = await discovery.Discover(OauthFixture.Issuer, new Uri(OauthFixture.Keys));
        Assert.IsNull(cooled);
        Assert.IsNull(await discovery.Discover(OauthFixture.Issuer, new Uri(OauthFixture.Keys)));

        var loopback = new OauthFixture(signer, (uri, _) => Task.FromResult(uri.Contains("/.well-known/", StringComparison.Ordinal)
            ? Json(new { issuer = "http://127.0.0.1:9", jwks_uri = "http://127.0.0.1:9/keys" })
            : Json(new { keys = new[] { signer.Jwk("key") } })));
        loopback.Options.McpAuthorizationServers = ["http://127.0.0.1:9", "http://example.test", "https://issuer.test"];
        Assert.IsNull(await loopback.Discover("http://example.test", null));
        loopback.Environment.EnvironmentName = "Production";
        Assert.IsNull(await loopback.Discover("http://127.0.0.1:9", null));
        loopback.Environment.EnvironmentName = "Development";
        Assert.AreEqual("http://127.0.0.1:9/keys", (await loopback.Discover("http://127.0.0.1:9", null))!.AbsoluteUri);

        var root = new OauthFixture(signer, (uri, _) => Task.FromResult(uri.Contains("/.well-known/", StringComparison.Ordinal)
            ? Json(new { issuer = "https://issuer.test", jwks_uri = "https://issuer.test/keys" })
            : Json(new { keys = new[] { signer.Jwk("key") } })));
        root.Options.McpAuthorizationServers = ["https://issuer.test"];
        Assert.AreEqual("https://issuer.test/keys", (await root.Discover("https://issuer.test", null))!.AbsoluteUri);

        var failed = new OauthFixture(signer, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        Assert.IsNull(await failed.Discover(OauthFixture.Issuer, null));
        Assert.AreEqual("read", (await discovery.Validate(signer.Token("key", "read")))!.Scope);
        discovery.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        Assert.AreEqual(OauthFixture.Keys, (await discovery.Discover(OauthFixture.Issuer, new Uri("https://issuer.test/rotated")))!.AbsoluteUri);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrent = new OauthFixture(signer, async (uri, cancellation) =>
        {
            if (uri.Contains("/.well-known/", StringComparison.Ordinal))
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(cancellation);
            }
            return uri.Contains("/.well-known/", StringComparison.Ordinal)
                ? Json(new { issuer = OauthFixture.Issuer, jwks_uri = OauthFixture.Keys })
                : Json(new { keys = new[] { signer.Jwk("key") } });
        });
        var first = concurrent.Discover(OauthFixture.Issuer, null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = concurrent.Discover(OauthFixture.Issuer, null);
        finish.SetResult();
        Assert.AreEqual(OauthFixture.Keys, (await first)!.AbsoluteUri);
        Assert.AreEqual(OauthFixture.Keys, (await second)!.AbsoluteUri);
    }

    [TestMethod]
    public async Task Multi_trip_settings_templates_clone_and_members_cover_absent_and_denied_branches()
    {
        Assert.AreEqual("upcoming", MultiTripService.State(new DateOnly(2026, 12, 22), new DateOnly(2026, 12, 23), null, "UTC",
            new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero)));
        Assert.AreEqual("past", MultiTripService.State(new DateOnly(2026, 12, 19), new DateOnly(2026, 12, 20), null, "Pacific/Honolulu",
            new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero)));
        Assert.AreEqual("active", MultiTripService.State(new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 22), null, "Not/AZone",
            new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero)));

        await using var host = await PlatformHost.Start();
        var owner = await host.Bootstrap();
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var missing = Guid.NewGuid().ToString("D");

        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner, new { revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner, new
        {
            revision = 2, title = "Owner trip", startDate = "2026-12-21", endDate = "2026-12-22", budget = 10.00m,
            currency = "USD", timeZone = "UTC", preferences = new { pace = "relaxed" }
        })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { revision = 3, preferences = (object?)null, startDate = (string?)null, endDate = (string?)null })).StatusCode);
        foreach (var body in new object[]
        {
            new { revision = 4, endDate = "2026-12-20", startDate = "2026-12-21" },
            new { revision = 0 },
            new { revision = 4, currency = "usd" },
            new { revision = 4, timeZone = "Not/AZone" },
            new { revision = 4, budget = -1 },
            new { revision = 4, preferences = new { secretNote = "hidden" } },
            new { revision = 4, note = "extra" }
        })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner, body)).StatusCode, JsonSerializer.Serialize(body));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.SendJson("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            """{"revision":4,"startDate":"2026-12-21","endDate":null}""")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.SendJson("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            """{"revision":4,"startDate":null,"endDate":null,"preferences":null}""")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", viewer, new { revision = 4 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/trips/{missing}/settings", owner, new { revision = 1 })).StatusCode);
        host.Script.Override = (sql, _) => IsTripLookup(sql) ? None : null;
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner, new { revision = 4 })).StatusCode);
        host.Script.Override = null;

        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/templates/{missing}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/templates/not-a-guid", owner, new { name = "Missing" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", $"/api/v1/templates/{missing}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/templates/{missing}/trips", owner, new { title = "Missing", slug = "missing-template" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", "/api/v1/trips/from-template", owner, new { templateId = missing, title = "Missing", slug = "missing-clone" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/templates", owner, new { entries = new[] { new { title = "Museum" } } })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/templates", owner, new
        {
            name = "Both", entries = new[] { new { title = "Museum" } }, itinerary = new[] { new { title = "Museum" } }
        })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/templates", owner, new
        {
            name = "Bad entry", entries = new[] { new { title = "", dayOffset = -1, sortOrder = 10001, note = "extra" } }
        })).StatusCode);

        var created = await host.Send("POST", "/api/v1/templates", owner, new { name = "Reusable", entries = new[] { new { title = "Museum", dayOffset = 0, sortOrder = 1 } } });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var template = (await host.Body(created)).GetProperty("id").GetString()!;
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/templates/{template}", owner, new { entries = new[] { new { title = "Gallery", dayOffset = 1, sortOrder = 1 } } })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/templates/{template}/trips", owner, new { title = "Bad", slug = "Bad Slug" })).StatusCode);

        host.Templates.Failure = new DataUnavailableException();
        var rolled = await host.Send("POST", $"/api/v1/templates/{template}/trips", owner, new { title = "Rolled", slug = "rolled-back" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, rolled.StatusCode);
        Assert.AreEqual(0L, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM trips WHERE slug=?", ["rolled-back"], default)).First!.Value.Number("n"));
        host.Templates.Failure = new InvalidOperationException("synthetic");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Send("POST", "/api/v1/trips/from-template/" + template, owner,
            new { title = "Rolled", slug = "rolled-again" })).StatusCode);
        host.Templates.Failure = null;
        host.Templates.ReadNull = true;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/template", owner, new { name = "From trip" })).StatusCode);
        host.Templates.ReadNull = false;
        host.Templates.ReadInvalid = true;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/template", owner, new { name = "From trip" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/template", editor, new { name = "Denied" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{missing}/template", owner, new { name = "Missing" })).StatusCode);

        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/members", viewer, new { userId = editor.UserId, role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{editor.UserId}", editor, new { role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{editor.UserId}", owner, new { role = "admin" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/not-a-guid", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PUT", $"/api/v1/trips/{missing}/members/{editor.UserId}", owner, new { role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{editor.UserId}", owner, new { role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{editor.UserId}", owner, new { role = "owner" })).StatusCode);

        var context = new DefaultHttpContext { RequestServices = host.Services };
        context.Items[typeof(Principal)] = new Principal(owner.UserId, "session", "csrf", true);
        var direct = await new MultiTripService(host.Script, host.Clock).Member(owner.Trip, editor.UserId, "viewer", "other", context, default);
        Assert.AreEqual(409, Assert.IsInstanceOfType<IStatusCodeHttpResult>(direct).StatusCode);
    }

    [TestMethod]
    public async Task Reliability_retry_covers_guard_and_notification_results()
    {
        await using var host = await PlatformHost.Start();
        var owner = await host.Bootstrap();
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var missing = Guid.NewGuid().ToString("D");
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{missing}/reminders/{missing}/retry", owner, new { attempt = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{missing}/retry", viewer, new { attempt = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/not-a-guid/retry", owner, new { attempt = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{missing}/retry", owner, new { attempt = 0 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{missing}/retry", owner, new { attempt = 1, extra = true })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{missing}/retry", owner, new { attempt = 1 })).StatusCode);

        foreach (var status in new[]
        {
            TravelNotificationStatus.Unavailable, TravelNotificationStatus.Rejected, TravelNotificationStatus.Timeout,
            TravelNotificationStatus.Failed, TravelNotificationStatus.Accepted
        })
        {
            host.Delivery.Error = null;
            host.Delivery.Plan = _ => Task.FromResult(new TravelNotificationResult(status));
            var scheduled = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
                new { key = "status-" + status, kind = "deadline", message = "Synthetic reminder", dueAt = "2026-12-21T12:00:00Z" }));
            var id = scheduled.GetProperty("id").GetString()!;
            if (status == TravelNotificationStatus.Accepted)
            {
                var dispatched = (await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/dispatch", owner))).GetProperty("reminders")[0];
                Assert.AreEqual("accepted", dispatched.GetProperty("state").GetString());
                var duplicate = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
                Assert.AreEqual("accepted", duplicate.GetProperty("state").GetString());
                continue;
            }
            var failed = (await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/dispatch", owner))).GetProperty("reminders")[0];
            Assert.AreEqual("failed", failed.GetProperty("state").GetString());
            Assert.AreEqual(status == TravelNotificationStatus.Failed ? "provider_failure" : status.ToString().ToLowerInvariant(), failed.GetProperty("failure").GetString());
            host.Delivery.Plan = _ => Task.FromResult(new TravelNotificationResult(TravelNotificationStatus.Accepted));
            var retried = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 1 }));
            Assert.AreEqual("accepted", retried.GetProperty("state").GetString());
            var mismatched = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{id}/retry", owner, new { attempt = 9 });
            Assert.AreEqual(HttpStatusCode.OK, mismatched.StatusCode);
        }

        host.Delivery.Plan = _ => throw new TimeoutException();
        var timeout = await ScheduleAndDispatch(host, owner, "throw-timeout");
        Assert.AreEqual("timeout", timeout.GetProperty("failure").GetString());
        host.Delivery.Plan = _ => throw new HttpRequestException("synthetic");
        Assert.AreEqual("unavailable", (await ScheduleAndDispatch(host, owner, "throw-http")).GetProperty("failure").GetString());
        host.Delivery.Plan = _ => throw new TravelNotificationException();
        Assert.AreEqual("provider_failure", (await ScheduleAndDispatch(host, owner, "throw-provider")).GetProperty("failure").GetString());
        host.Delivery.Plan = _ => throw new DataUnavailableException();
        Assert.AreEqual("unavailable", (await ScheduleAndDispatch(host, owner, "throw-data")).GetProperty("failure").GetString());
        host.Delivery.Plan = _ => throw new OperationCanceledException();
        Assert.AreEqual("timeout", (await ScheduleAndDispatch(host, owner, "throw-cancel")).GetProperty("failure").GetString());

        host.Delivery.Plan = _ => Task.FromResult(new TravelNotificationResult(TravelNotificationStatus.Rejected));
        var future = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key = "future", kind = "deadline", message = "Synthetic reminder", dueAt = "2026-12-22T12:00:00Z" }));
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{future.GetProperty("id").GetString()}/retry", owner)).StatusCode);

        var submitting = await ScheduleAndDispatch(host, owner, "submitting");
        var submittingId = submitting.GetProperty("id").GetString()!;
        await host.Gateway.Query("UPDATE m07_reminders SET state='submitting', attempts=attempts+1, claimed_at=COALESCE(claimed_at,'2026-12-21T12:00:00Z') WHERE id=?", [submittingId], default);
        var submittingRetry = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{submittingId}/retry", owner, new { attempt = 1 }));
        Assert.AreEqual("submitting", submittingRetry.GetProperty("state").GetString());

        host.Delivery.Plan = _ => Task.FromResult(new TravelNotificationResult(TravelNotificationStatus.Failed));
        var raced = await ScheduleAndDispatch(host, owner, "raced");
        var racedId = raced.GetProperty("id").GetString()!;
        var flipped = 0;
        host.Script.Override = (sql, _) =>
        {
            if (sql.Contains("WHERE r.trip_id=? AND r.id=?", StringComparison.Ordinal) && Interlocked.Increment(ref flipped) == 1)
                host.Gateway.Query("UPDATE m07_reminders SET state='accepted', last_failure=NULL WHERE id=?", [racedId], default).GetAwaiter().GetResult();
            return null;
        };
        var racedResponse = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/{racedId}/retry", owner, new { attempt = 1 });
        if (racedResponse.StatusCode == HttpStatusCode.OK)
            Assert.AreEqual("accepted", (await host.Body(racedResponse)).GetProperty("state").GetString());
        else
            Assert.AreEqual(HttpStatusCode.Conflict, racedResponse.StatusCode);
    }

    [TestMethod]
    public async Task Collaboration_missing_message_revision_conflict_and_identity_links()
    {
        var mapped = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        mapped.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        var app = mapped.Build();
        Collaboration.MapCollaboration(app);
        Collaboration.MapCollaboration(app.MapGroup("/grouped"));
        await app.DisposeAsync();

        await using var host = await PlatformHost.Start();
        var owner = await host.Bootstrap();
        var other = await host.User("Other", "editor", owner, owner.Trip);
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var missing = Guid.NewGuid().ToString("D");
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages/{missing}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages/not-a-guid", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{missing}", owner, new { body = "Missing", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{missing}", viewer, new { body = "Denied", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/suggestions", owner, new { body = "Kind", kind = "message" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner, new { body = "bad\u0007text" })).StatusCode);

        var created = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner, new { body = "Synthetic note", revision = 1, idempotencyKey = "message-1" }));
        var message = created.GetProperty("id").GetString()!;
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{message}", owner,
            new { body = "Stale", revision = 9, idempotencyKey = "message-stale" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{message}", owner,
            new { body = "Kind", kind = "suggestion", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", owner,
            new { title = "Stale title", revision = 99, idempotencyKey = "trip-stale" })).StatusCode);

        host.Script.Override = (sql, _) => sql.Contains("FROM collaboration_conflicts WHERE command_id=?", StringComparison.Ordinal) ? None : null;
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{message}", owner,
            new { body = "Still stale", revision = 9, idempotencyKey = "message-conflict-row" })).StatusCode);
        host.Script.Override = (sql, _) => IsCollaborationWrite(sql) ? None : null;
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner,
            new { body = "Unstored", revision = 1, idempotencyKey = "message-null" })).StatusCode);
        host.Script.Override = null;

        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner, new { provider = "Bad", proof = "synthetic-proof" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner, new { provider = "synthetic", proof = " " })).StatusCode);
        host.Identity.Next = null;
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner, new { provider = "synthetic", proof = "synthetic-proof" })).StatusCode);
        host.Identity.Next = new ExternalIdentity("other", "synthetic-subject");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner, new { provider = "synthetic", proof = "synthetic-proof" })).StatusCode);
        host.Identity.Next = new ExternalIdentity("synthetic", " ");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner, new { provider = "synthetic", proof = "synthetic-proof" })).StatusCode);
        host.Identity.Next = new ExternalIdentity("synthetic", new string('s', 257));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner, new { provider = "synthetic", proof = "synthetic-proof" })).StatusCode);

        host.Identity.Next = new ExternalIdentity("synthetic", "subject-one");
        Assert.AreEqual(HttpStatusCode.Created, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner, new { provider = "synthetic", proof = "synthetic-proof" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner, new { provider = "synthetic", proof = "synthetic-proof" })).StatusCode);
        host.Identity.Next = new ExternalIdentity("synthetic", "subject-two");
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner, new { provider = "synthetic", proof = "synthetic-proof" })).StatusCode);
        host.Identity.Next = new ExternalIdentity("synthetic", "subject-one");
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", "/api/v1/auth/external-identities/link", other, new { provider = "synthetic", proof = "synthetic-proof" })).StatusCode);
        host.Script.Override = (sql, _) => sql.Contains("INSERT INTO external_identity_commands", StringComparison.Ordinal) ? None : null;
        host.Identity.Next = new ExternalIdentity("other-provider", "subject-three");
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", "/api/v1/auth/external-identities/link", owner, new { provider = "other-provider", proof = "synthetic-proof" })).StatusCode);
        host.Script.Override = null;
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("DELETE", "/api/v1/auth/external-identities/Bad", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("DELETE", "/api/v1/auth/external-identities/missing", owner)).StatusCode);
    }

    [TestMethod]
    public async Task Itinerary_editor_normalizes_optional_fields_and_revision_conflicts()
    {
        await using var host = await PlatformHost.Start();
        var owner = await host.Bootstrap();
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var missing = Guid.NewGuid().ToString("D");
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{missing}/itinerary/entry", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/missing entry", owner, new { title = "Museum", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/itinerary", viewer, new { title = "Denied" })).StatusCode);

        var created = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/itinerary", owner, new
        {
            title = "Museum", kind = "activity", status = "optional", startsAtUtc = "2026-12-21T15:00:00Z",
            endsAtUtc = "2026-12-21T16:00:00Z", timeZone = "UTC", position = 1, idempotencyKey = "itinerary-create"
        }));
        var key = created.GetProperty("key").GetString()!;
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{key}", owner, new { title = "Gallery", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{key}", owner, new
        {
            revision = 2, kind = "meal", status = "unverified", localDate = "2026-12-21", startsAtUtc = "2026-12-21T17:00:00Z",
            endsAtUtc = "2026-12-21T18:00:00Z", timeZone = "UTC", position = 2, dateOnly = false
        })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", $"/api/v1/trips/{owner.Trip}/itinerary/{key}", owner,
            new { revision = 3, localDate = "2026-12-22", startsAtUtc = (string?)null, dateOnly = true })).StatusCode);

        foreach (var body in new object[]
        {
            new { revision = 4, title = "" },
            new { revision = 4, title = "bad\u0007title" },
            new { revision = 4, title = new string('t', 161) },
            new { revision = 4, kind = "Bad" },
            new { revision = 4, status = "booked" },
            new { revision = 4, position = -1 },
            new { revision = 4, timeZone = "" },
            new { revision = 4, timeZone = new string('z', 101) },
            new { revision = 4, startsAtUtc = "not-a-time", timeZone = "UTC", dateOnly = false },
            new { revision = 4, startsAtUtc = "2026-12-21T18:00:00Z", endsAtUtc = "2026-12-21T17:00:00Z", timeZone = "UTC", dateOnly = false },
            new { revision = 4, localDate = "not-a-date", dateOnly = true },
            new { revision = 4, note = "extra" },
            new { revision = 0 },
            new { revision = 4, idempotencyKey = "bad key" },
            new { revision = 4, key = "different-key" }
        })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{key}", owner, body)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{missing}", owner, new { title = "Missing", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{key}", owner, new { title = "Stale", revision = 1 })).StatusCode);

        var dated = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/itinerary/entries", owner, new
        {
            title = "Walk", localDate = "2026-12-23", dateOnly = true, idempotencyKey = "date-only"
        }));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/entries/{dated.GetProperty("key").GetString()}", owner,
            new { revision = 1, localDate = "2026-12-23", startsAtUtc = "2026-12-23T12:00:00Z" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{key}", owner,
            new { revision = 4, status = "confirmed" })).StatusCode);

        await host.Gateway.Query("INSERT INTO m08_import_drafts(id,trip_id,actor_id,source,created_at,updated_at,revision,state,payload) VALUES(?,?,?,?,?,?,?,?,?)",
            [missing, owner.Trip, owner.UserId, "synthetic", "2026-12-21T12:00:00Z", "2026-12-21T12:00:00Z", 1, "draft", "{}"], default);
        await host.Gateway.Query("INSERT INTO m08_import_records(trip_id,record_key,draft_id,import_id,payload) VALUES(?,?,?,?,?)",
            [owner.Trip, key, missing, missing, "{\"sourceTimeZone\":\"UTC\"}"], default);
        await host.Gateway.Query("UPDATE itinerary_entries SET local_date=? WHERE trip_id=? AND key=?", ["not-a-date", owner.Trip, key], default);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{key}", owner, new { revision = 4, title = "Preserved" })).StatusCode);
        await host.Gateway.Query("UPDATE itinerary_entries SET local_date=? WHERE trip_id=? AND key=?", ["2026-12-21", owner.Trip, key], default);

        var commands = 0;
        host.Script.Override = (sql, _) =>
        {
            if (sql.StartsWith("WITH command", StringComparison.Ordinal)) return None;
            if (!sql.Contains("FROM m02_itinerary_commands WHERE", StringComparison.Ordinal)) return null;
            return Interlocked.Increment(ref commands) == 1 ? None : Rows(new { id = "cmd", entry_id = key, operation = "edit", fingerprint = "different" });
        };
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{key}", owner,
            new { revision = 4, title = "Race", idempotencyKey = "itinerary-race" })).StatusCode);
        var reads = 0;
        host.Script.Override = (sql, _) =>
        {
            if (sql.Contains("m02_itinerary_commands", StringComparison.Ordinal)) return None;
            if (sql.Contains("source_time_zone", StringComparison.Ordinal) && Interlocked.Increment(ref reads) > 1) return None;
            return null;
        };
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/itinerary/{key}", owner,
            new { revision = 4, title = "Gone", idempotencyKey = "itinerary-gone" })).StatusCode);
    }

    [TestMethod]
    public void Oidc_registration_covers_disabled_invalid_provider_and_callback_branches()
    {
        Assert.IsFalse(OidcService.ValidProvider(""));
        Assert.IsFalse(OidcService.ValidProvider("Bad"));
        Assert.IsFalse(OidcService.ValidProvider(new string('a', 65)));
        Assert.IsTrue(OidcService.ValidProvider("synthetic.provider"));
        Assert.AreEqual(".Travel.Oidc.Link.synthetic", OidcService.LinkCookie("synthetic"));
        Assert.AreEqual(".Travel.Oidc.Link.synthetic.flow", OidcService.LinkCookie("synthetic", "flow"));

        using var disabled = BuildOidc(new OidcOptions { Enabled = false }, "Development");
        Assert.IsNull(disabled.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(OidcRegistration.SchemeName("oidc")).Authority);

        foreach (var environment in new[] { "Development", "Production" })
        {
            using var provider = BuildOidc(new OidcOptions
            {
                Enabled = true,
                Providers = new Dictionary<string, OidcProviderOptions>(StringComparer.Ordinal)
                {
                    ["skip"] = new() { Enabled = false, Authority = "https://skip.travel.test", ClientId = "skip", ClientSecret = "synthetic-client-secret" },
                    ["oidc"] = Provider("https://id.travel.test", Origin + OidcService.CallbackPath, "https://issuer.travel.test", "client_secret_post", null),
                    ["query"] = Provider("http://127.0.0.1:9", Origin + "/callback", null, "client_secret_basic", "get")
                }
            }, environment);
            var monitor = provider.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>();
            var oidc = monitor.Get(OidcRegistration.SchemeName("oidc"));
            var query = monitor.Get(OidcRegistration.SchemeName("query"));
            Assert.AreEqual(OidcService.CallbackPath, oidc.CallbackPath.Value);
            Assert.AreEqual(OidcService.ProviderCallback("query"), query.CallbackPath.Value);
            Assert.AreEqual(environment != "Development", oidc.CorrelationCookie.SecurePolicy == CookieSecurePolicy.Always);
            ExerciseOidcCallback(oidc, "https://issuer.travel.test");
            ExerciseOidcCallback(query, "http://127.0.0.1:9");
        }

        using var mismatched = BuildOidc(new OidcOptions
        {
            Enabled = true,
            Provider = "oidc",
            Authority = "https://id.travel.test",
            ClientId = "synthetic-client",
            ClientSecret = "synthetic-client-secret",
            RedirectUri = Origin + "/other-callback"
        }, "Development");
        Assert.AreEqual(OidcService.ProviderCallback("oidc"), mismatched.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(OidcRegistration.SchemeName("oidc")).CallbackPath.Value);
    }

    [TestMethod]
    public async Task Manual_reservation_change_covers_invalid_conflict_and_replay_branches()
    {
        await using var host = await PlatformHost.Start();
        var owner = await host.Bootstrap();
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var missing = Guid.NewGuid().ToString("D");
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{missing}/reservation-editor", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reservations/missing", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", viewer, new { title = "Hotel", category = "lodging" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", owner, new { title = "Hotel", category = "lodging", key = "manual-key" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", owner, new { title = "Hotel", category = "lodging", revision = 2 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", owner, new { title = "", category = "lodging" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", owner, new { title = "Hotel", category = "lodging", status = "confirmed" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", owner, new { title = "Hotel", category = "lodging", note = "extra" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", owner,
            new { title = "Hotel", category = "lodging", startsAtUtc = "2026-12-21T18:00:00Z", endsAtUtc = "2026-12-21T17:00:00Z", timeZone = "UTC" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", owner,
            new { title = "Hotel", category = "lodging", startsAtUtc = "2026-12-21T18:00:00Z" })).StatusCode);

        var created = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", owner,
            new { title = "Hotel", category = "lodging", status = "optional", idempotencyKey = "reservation-1" }));
        var key = created.GetProperty("key").GetString()!;
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/reservations/{missing}", owner, new { title = "Hotel", category = "lodging", revision = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/reservations/{key}", owner,
            new { title = "Hotel", category = "lodging", revision = 1, idempotencyKey = "edit-key" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/reservations/{key}", owner,
            new { title = "Hotel", category = "lodging", revision = 9 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/reservations/{key}", owner,
            new { title = "Hotel", category = "lodging", revision = 1, key = "other-key" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/reservations/{key}", owner,
            new { title = "Gallery", category = "activity", revision = 1, status = "unverified" })).StatusCode);

        string? captured = null;
        var selects = 0;
        host.Script.Override = (sql, parameters) =>
        {
            if (sql.Contains("INSERT INTO m02_reservation_create_commands", StringComparison.Ordinal))
            {
                captured = parameters[4]?.ToString();
                return None;
            }
            if (!sql.Contains("FROM m02_reservation_create_commands WHERE", StringComparison.Ordinal)) return null;
            if (Interlocked.Increment(ref selects) == 1) return None;
            return Rows(new { id = "cmd", fingerprint = captured, result = "{\"key\":\"replayed\"}" });
        };
        var replay = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", owner,
            new { title = "Replay", category = "lodging", idempotencyKey = "reservation-replay" }));
        Assert.AreEqual("replayed", replay.GetProperty("key").GetString());
        selects = 0;
        host.Script.Override = (sql, _) =>
        {
            if (sql.Contains("INSERT INTO m02_reservation_create_commands", StringComparison.Ordinal)) return None;
            if (!sql.Contains("FROM m02_reservation_create_commands WHERE", StringComparison.Ordinal)) return null;
            return Interlocked.Increment(ref selects) == 1 ? None : Rows(new { id = "cmd", fingerprint = "different", result = "{\"key\":\"nope\"}" });
        };
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reservations", owner,
            new { title = "Conflict", category = "lodging", idempotencyKey = "reservation-conflict" })).StatusCode);
    }

    [TestMethod]
    public async Task Integrations_and_observability_cover_public_failure_branches_without_private_data()
    {
        Assert.IsNull(IntegrationContracts.ParseKind(null));
        Assert.IsNull(IntegrationContracts.ParseKind("sms"));
        Assert.AreEqual(IntegrationKind.CreditCard, IntegrationContracts.ParseKind("credit-card"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => IntegrationContracts.Status((IntegrationEventStatus)99));
        Assert.ThrowsExactly<FormatException>(() => IntegrationContracts.ParseStatus("booked"));
        Assert.IsFalse(IntegrationContracts.ValidReference(null));
        Assert.IsFalse(IntegrationContracts.ValidReference("bad reference"));
        Assert.IsTrue(IntegrationContracts.ValidReference("synthetic-source"));
        Assert.AreEqual(IntegrationFailure.InvalidRequest, IntegrationContracts.SuggestionFailure(new(IntegrationKind.Email, "provider", IntegrationSuggestionType.Benefit)));
        Assert.AreEqual(IntegrationFailure.InvalidRequest, IntegrationContracts.SuggestionFailure(new(IntegrationKind.Loyalty, "provider", (IntegrationSuggestionType)99)));
        Assert.IsNull(IntegrationContracts.SuggestionFailure(new(IntegrationKind.CreditCard, "provider", IntegrationSuggestionType.Credit)));
        Assert.IsNull(IntegrationTelemetry.Start((IntegrationKind)99, "ingest"));
        Assert.IsNull(IntegrationTelemetry.Start(IntegrationKind.Email, "unknown"));
        IntegrationTelemetry.Finish(null, "ok");
        IntegrationTelemetry.Retry(null, IntegrationFailure.Timeout);
        using (var activity = new Activity("integration.ingest"))
        {
            activity.Start();
            IntegrationTelemetry.Finish(activity, "ok");
            IntegrationTelemetry.Retry(activity, IntegrationFailure.Unavailable);
        }

        var gateway = new TestGateway();
        var credentials = new MemoryCredentials();
        var adapter = new ScriptedAdapter();
        var service = new IntegrationService(gateway, credentials, [adapter], new TestClock(), new IntegrationRetryPolicy(1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var delivery = Delivery(now, "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        Assert.IsFalse((await service.IngestAsync("not a trip", delivery)).Succeeded);
        Assert.IsFalse((await service.IngestAsync(Guid.NewGuid().ToString("D"), delivery)).Succeeded);
        await gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,?,?)", ["owner", "Owner", 1, now.ToString("O")], default);
        await gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,?,?)", ["editor", "Editor", 0, now.ToString("O")], default);
        await gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)", ["trip", "synthetic", "Synthetic", now.ToString("O"), now.ToString("O")], default);
        await gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?,?,?)", ["trip", "owner", "owner", now.ToString("O")], default);
        await gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?,?,?)", ["trip", "editor", "editor", now.ToString("O")], default);
        Assert.AreEqual(IntegrationFailure.CredentialUnavailable, (await service.IngestAsync("trip", delivery)).Failure);
        credentials.Add("provider");
        Assert.AreEqual(IntegrationFailure.InvalidSignature, (await service.IngestAsync("trip", delivery with { Signature = "hmac-sha256:" + new string('A', 64) })).Failure);
        var signed = delivery with { Signature = IntegrationSignature.Sign(credentials.Current!, delivery.Event) };
        Assert.IsTrue((await service.IngestAsync("trip", signed)).Succeeded);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await service.FetchAsync("trip", "editor", IntegrationKind.Email, "provider", credentials.Current!.Id)).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await service.FetchAsync("trip", "owner", IntegrationKind.Email, "bad id", credentials.Current.Id)).Failure);
        adapter.Events = null;
        Assert.AreEqual(IntegrationFailure.InvalidResponse, (await service.FetchAsync("trip", "owner", IntegrationKind.Email, "provider", credentials.Current.Id)).Failure);
        adapter.Events = [];
        adapter.Throw = new TimeoutException();
        Assert.AreEqual(IntegrationFailure.Timeout, (await service.FetchAsync("trip", "owner", IntegrationKind.Email, "provider", credentials.Current.Id)).Failure);
        adapter.Throw = new HttpRequestException("synthetic");
        Assert.AreEqual(IntegrationFailure.Unavailable, (await service.FetchAsync("trip", "owner", IntegrationKind.Email, "provider", credentials.Current.Id)).Failure);
        Assert.IsTrue((await service.RevokeAsync("trip", "owner", IntegrationKind.Email, "provider", credentials.Current.Id)).Succeeded);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await service.SelectFallbackAsync("trip", "owner", IntegrationKind.Email,
            new("provider", "bad source", now, true))).Failure);
        Assert.AreEqual(IntegrationFailure.Forbidden, (await service.StateAsync("trip", "missing-user", IntegrationKind.Email, "provider")).Failure);
        Assert.AreEqual(IntegrationFailure.NotFound, (await service.StateAsync("trip", "owner", IntegrationKind.Email, "missing")).Failure);
        Assert.AreEqual(IntegrationFailure.InvalidRequest, (await service.SuggestAsync("trip", "owner", new(IntegrationKind.Email, "provider", IntegrationSuggestionType.Benefit))).Failure);

        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Observability.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        try
        {
            foreach (var status in new[] { 200, 400, 401, 403, 404, 409, 418, 429, 500, 503 })
            {
                var context = new DefaultHttpContext();
                context.Response.StatusCode = status;
                await Observability.AzureRequest(context, () => Task.CompletedTask);
            }
            var failed = new DefaultHttpContext();
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Observability.AzureRequest(failed, () => throw new InvalidOperationException("synthetic")));
            var cancelled = new DefaultHttpContext();
            cancelled.RequestAborted = new CancellationToken(true);
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => Observability.AzureRequest(cancelled, () => throw new OperationCanceledException()));
        }
        finally { listener.Dispose(); }

        await Observability.AzureRequest(new DefaultHttpContext(), () => Task.CompletedTask);
        Assert.IsFalse(Observability.AllowedTag("operation", null));
        Assert.IsFalse(Observability.AllowedTag("operation", "private-operation"));
        Assert.IsTrue(Observability.AllowedTag("operation", "integration.email.ingest"));
        Assert.IsFalse(Observability.AllowedTag("outcome", 1));
        Assert.IsTrue(Observability.AllowedTag("outcome", "unknown"));
        Assert.IsFalse(Observability.AllowedTag("http.response.status_code", 99));
        Assert.IsTrue(Observability.AllowedTag("http.response.status_code", 204));
        Assert.IsFalse(Observability.AllowedTag("other", "value"));
        var exporter = new OtlpExporterOptions();
        Observability.ConfigureExporter(exporter, new Uri("http://travel-otel.internal"), "traces");
        Observability.ConfigureExporter(exporter, new Uri("https://otel.example.test"), "metrics");
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Observability.ConfigureExporter(exporter, new Uri("https://otel.example.test"), "spans"));
        Observability.DataResult(null, "not-an-operation", "not-an-outcome");
        gateway.Dispose();
    }

    private static async Task FillKeyCache(Signer signer, bool expireOne)
    {
        var fixture = new OauthFixture(signer, (_, _) => Task.FromResult(Json(new { keys = new[] { signer.Jwk("key") } })), pinned: true);
        fixture.Options.McpAuthorizationServers = Enumerable.Range(0, 34).Select(index => $"https://issuer{index}.test").ToArray();
        fixture.Options.McpOAuthIssuers = Enumerable.Range(0, 34).Select(index => new McpOAuthIssuerOptions
        {
            Issuer = $"https://issuer{index}.test", JwksUri = $"https://issuer{index}.test/keys"
        }).ToArray();
        for (var index = 0; index < 32; index++)
        {
            if (expireOne && index == 31)
            {
                fixture.Handler = (uri, _) => Task.FromResult(uri.Contains("issuer31", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json(new { keys = new[] { signer.Jwk("key") } }));
                Assert.IsNull(await fixture.Validate(signer.Token("key", "read", issuer: fixture.Options.McpOAuthIssuers[index].Issuer)));
                fixture.Clock.Advance(TimeSpan.FromSeconds(31));
                fixture.Handler = (_, _) => Task.FromResult(Json(new { keys = new[] { signer.Jwk("key") } }));
                continue;
            }
            Assert.AreEqual("read", (await fixture.Validate(signer.Token("key", "read", issuer: fixture.Options.McpOAuthIssuers[index].Issuer)))!.Scope);
        }
        Assert.AreEqual("read", (await fixture.Validate(signer.Token("key", "read", issuer: fixture.Options.McpOAuthIssuers[32].Issuer)))!.Scope);
        Assert.IsNull(await fixture.Validate(signer.Token("missing", "read", issuer: fixture.Options.McpOAuthIssuers[0].Issuer)));
    }

    private static async Task<JsonElement> ScheduleAndDispatch(PlatformHost host, Session owner, string key)
    {
        var scheduled = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders", owner,
            new { key, kind = "deadline", message = "Synthetic reminder", dueAt = "2026-12-21T12:00:00Z" }));
        var id = scheduled.GetProperty("id").GetString();
        var dispatched = await host.Body(await host.Send("POST", $"/api/v1/trips/{owner.Trip}/reminders/dispatch", owner));
        return dispatched.GetProperty("reminders").EnumerateArray().Single(item => item.GetProperty("id").GetString() == id);
    }

    private static bool IsTripLookup(string sql) =>
        sql.Contains("LEFT JOIN trip_settings s ON s.trip_id=t.id", StringComparison.Ordinal) &&
        sql.Contains("WHERE m.user_id=? AND t.id=?", StringComparison.Ordinal);

    private static bool IsCollaborationWrite(string sql) =>
        sql.Contains("INSERT INTO collaboration_commands", StringComparison.Ordinal) ||
        sql.Contains("collaboration_replay_markers m ON m.id=?", StringComparison.Ordinal);

    private static string Fingerprint(string tool, string trip, string? title, long? revision, string? action, string? target, string? approval, string decision) =>
        TokenService.Hash(JsonSerializer.Serialize(new { tool, trip, title, revision, action, target, approval, decision }, Web));

    private static QueryResult Rows(params object[] rows) => new(rows.Select(row => JsonSerializer.SerializeToElement(row)).ToArray());
    private static QueryResult None => new([]);
    private static object Suggestion(string? version, object? atomic, bool includeVersion = true) => new
    {
        title = "Museum", source_id = "source", source_reference = "synthetic-source", source_status = "suggested",
        source_type = "template", source_checked_at = "2026-12-21T11:00:00Z", source_stale = 0, source_max_age_seconds = 3600,
        position = 1, key = "entry-1", snapshot_version = includeVersion ? version : null, atomic_snapshot = atomic
    };

    private static ServiceProvider BuildOidc(OidcOptions options, string environment)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTravelOidc(options, new HostingEnvironment { EnvironmentName = environment, ApplicationName = "Travel.Api.Tests", ContentRootPath = AppContext.BaseDirectory, ContentRootFileProvider = new NullFileProvider() });
        return services.BuildServiceProvider();
    }

    private static OidcProviderOptions Provider(string authority, string redirect, string? issuer, string authentication, string? tokenMethod) => new()
    {
        Enabled = true, Authority = authority, Issuer = issuer, ClientId = "synthetic-client", ClientSecret = "synthetic-client-secret",
        RedirectUri = redirect, ClientAuthenticationMethod = authentication, TokenEndpointMethod = tokenMethod,
        AuthorizationEndpoint = authority + "/authorize", TokenEndpoint = authority + "/token", JwksUri = authority + "/jwks",
        ResponseMode = tokenMethod is null ? "form_post" : "query", Scopes = ["openid"]
    };

    private static void ExerciseOidcCallback(OpenIdConnectOptions options, string expectedIssuer)
    {
        var handler = new JwtSecurityTokenHandler();
        var context = TokenContext(options, handler, expectedIssuer, "synthetic-subject", SecurityAlgorithms.RsaSha256, signed: true);
        options.Events.OnTokenValidated(context).GetAwaiter().GetResult();
        Assert.IsFalse(context.Result?.Failure is not null);

        foreach (var (issuer, subject, algorithm, signed, principal) in new (string Issuer, string? Subject, string Algorithm, bool Signed, ClaimsPrincipal? Principal)[]
        {
            ("https://other.travel.test", "synthetic-subject", SecurityAlgorithms.RsaSha256, true, null),
            (expectedIssuer, "synthetic-subject", SecurityAlgorithms.RsaSha256, false, null),
            (expectedIssuer, "synthetic-subject", SecurityAlgorithms.HmacSha256, true, null),
            (expectedIssuer, null, SecurityAlgorithms.RsaSha256, true, new ClaimsPrincipal(new ClaimsIdentity())),
            (expectedIssuer, "", SecurityAlgorithms.RsaSha256, true, null),
            (expectedIssuer, " ", SecurityAlgorithms.RsaSha256, true, null),
            (expectedIssuer, new string('s', 257), SecurityAlgorithms.RsaSha256, true, null)
        })
        {
            var failed = TokenContext(options, handler, issuer, subject, algorithm, signed, principal);
            options.Events.OnTokenValidated(failed).GetAwaiter().GetResult();
            Assert.IsNotNull(failed.Result?.Failure);
        }
    }

    private static TokenValidatedContext TokenContext(OpenIdConnectOptions options, JwtSecurityTokenHandler handler, string issuer, string? subject,
        string algorithm, bool signed, ClaimsPrincipal? principal = null)
    {
        var claims = subject is null ? [] : new[] { new Claim("sub", subject) };
        if (principal is null && subject is not null) principal = new ClaimsPrincipal(new ClaimsIdentity(claims));
        principal ??= new ClaimsPrincipal(new ClaimsIdentity());
        var token = signed ? handler.ReadJwtToken(handler.WriteToken(new JwtSecurityToken(issuer, "synthetic-client", claims,
            DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5), new SigningCredentials(algorithm == SecurityAlgorithms.HmacSha256
                ? new SymmetricSecurityKey(Encoding.UTF8.GetBytes("synthetic-hmac-key-for-tests-only-0001")) : SigningKey(), algorithm))))
            : new JwtSecurityToken(issuer, "synthetic-client", claims);
        var context = new TokenValidatedContext(new DefaultHttpContext(), new AuthenticationScheme("travel-oidc", null, typeof(OpenIdConnectHandler)),
            options, principal, new AuthenticationProperties()) { SecurityToken = token };
        return context;
    }

    private static RsaSecurityKey SigningKey()
    {
        var rsa = RSA.Create(2048);
        return new RsaSecurityKey(rsa);
    }

    private static IntegrationDelivery Delivery(DateTimeOffset now, string credential = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa") =>
        new("provider", IntegrationKind.Email, credential, "event-1", 1, now, null, "synthetic");

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private static HttpResponseMessage Raw(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };

    private sealed class PlatformHost : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        public TestGateway Gateway { get; }
        public QueryScript Script { get; }
        public TestClock Clock { get; }
        public ScriptedDelivery Delivery { get; }
        public ScriptedIdentity Identity { get; }
        public ScriptedTemplates Templates { get; }
        public IServiceProvider Services => app.Services;

        private PlatformHost(WebApplication app, TestGateway gateway, QueryScript script, TestClock clock, ScriptedDelivery delivery, ScriptedIdentity identity, ScriptedTemplates templates)
        {
            this.app = app; client = app.GetTestClient(); Gateway = gateway; Script = script; Clock = clock; Delivery = delivery; Identity = identity; Templates = templates;
        }

        public static async Task<PlatformHost> Start()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin,
                ["Travel:UnattendedRemindersEnabled"] = "false", ["Travel:ReminderSchedulingSeconds"] = "0"
            });
            var gateway = new TestGateway();
            var script = new QueryScript(gateway);
            var clock = new TestClock();
            var delivery = new ScriptedDelivery();
            var identity = new ScriptedIdentity();
            var templates = new ScriptedTemplates();
            builder.Services.AddSingleton<ITravelNotificationDelivery>(delivery);
            builder.Services.AddSingleton<IExternalIdentityProvider>(identity);
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.AddMcp();
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(script);
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.RemoveAll<ITripTemplateItinerary>();
            builder.Services.AddSingleton<ITripTemplateItinerary>(templates);
            var app = builder.Build();
            app.UseTravelApi();
            app.MapMcp();
            await app.StartAsync();
            return new PlatformHost(app, gateway, script, clock, delivery, identity, templates);
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }

        public async Task<Session> User(string name, string role, Session owner, string trip)
        {
            var invite = await Body(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = trip, role }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", null, new { token = invite.GetProperty("token").GetString(), displayName = name });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }

        public async Task<Grant> Grant(Session session, string scope)
        {
            var response = await Send("POST", "/mcp/authorizations", session, new { tripId = session.Trip, scope });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            var body = await Body(response);
            return new(body.GetProperty("token").GetString()!);
        }

        public Task<RpcResponse> Tool(Grant grant, string name, object arguments) =>
            ToolRaw(grant, name, JsonSerializer.Serialize(arguments, Web));

        public async Task<RpcResponse> ToolRaw(Grant grant, string name, string arguments)
        {
            var json = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":" + arguments + "}}";
            using var response = await Post("/mcp", grant.Token, json);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return new(response.StatusCode, body, body.TryGetProperty("error", out var error) ? error.GetProperty("code").GetInt32() : 0);
        }

        public Task<HttpResponseMessage> SendJson(string method, string path, Session? session, string json) =>
            Send(method, path, session, new StringContent(json, Encoding.UTF8, "application/json"));

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session, object? body = null, bool bootstrap = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is HttpContent content) request.Content = content;
            else if (body is not null) request.Content = JsonContent.Create(body);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            request.Headers.Add("Origin", Origin);
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, Secret);
            return await client.SendAsync(request);
        }

        private async Task<HttpResponseMessage> Post(string path, string token, string json)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            request.Headers.Add("Authorization", "Bearer " + token);
            request.Headers.Add("Origin", Origin);
            return await client.SendAsync(request);
        }

        public async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("userId").GetString()!, cookie.Split(';')[0].Split('=', 2)[1], body.GetProperty("csrfToken").GetString()!,
                body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            Gateway.Dispose();
        }
    }

    private sealed class QueryScript(TestGateway inner) : IWorkerGateway
    {
        public Func<string, object?[], QueryResult?>? Override { get; set; }
        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken cancellationToken)
        {
            var custom = Override?.Invoke(sql, parameters);
            return custom is null ? inner.Query(sql, parameters, cancellationToken) : Task.FromResult(custom);
        }
        public Task<bool> Health(CancellationToken cancellationToken) => inner.Health(cancellationToken);
        public Task<bool> DocumentExists(string key, CancellationToken cancellationToken) => inner.DocumentExists(key, cancellationToken);
        public Task<byte[]?> GetDocument(string key, CancellationToken cancellationToken) => inner.GetDocument(key, cancellationToken);
        public Task PutDocument(string key, byte[] content, CancellationToken cancellationToken) => inner.PutDocument(key, content, cancellationToken);
    }

    private sealed class ScriptedDelivery : ITravelNotificationDelivery
    {
        public Func<TravelNotificationRequest, Task<TravelNotificationResult>>? Plan { get; set; }
        public Exception? Error { get; set; }
        public Task<TravelNotificationResult> SubmitAsync(TravelNotificationRequest request, CancellationToken token)
        {
            if (Error is not null) throw Error;
            return Plan is null ? Task.FromResult(new TravelNotificationResult(TravelNotificationStatus.Failed)) : Plan(request);
        }
    }

    private sealed class ScriptedIdentity : IExternalIdentityProvider
    {
        public ExternalIdentity? Next { get; set; }
        public Task<ExternalIdentity?> VerifyAsync(string provider, string proof, CancellationToken token) => Task.FromResult(Next);
    }

    private sealed class ScriptedTemplates : ITripTemplateItinerary
    {
        public Exception? Failure { get; set; }
        public bool ReadNull { get; set; }
        public bool ReadInvalid { get; set; }
        public Task<IReadOnlyList<TemplateEntry>> ReadAsync(string tripId, CancellationToken token) =>
            Task.FromResult(ReadNull ? null! : ReadInvalid ? new List<TemplateEntry> { new("", -1) } : (IReadOnlyList<TemplateEntry>)[]);
        public Task CopyAsync(string targetTripId, IReadOnlyList<TemplateEntry> entries, CancellationToken token)
        {
            if (Failure is not null) throw Failure;
            return Task.CompletedTask;
        }
    }

    private sealed record Session(string UserId, string Token, string Csrf, string Trip);
    private sealed record Grant(string Token);
    private sealed record RpcResponse(HttpStatusCode Status, JsonElement Body, int Code)
    {
        public JsonElement Structured => Body.GetProperty("result").GetProperty("structuredContent");
    }

    private sealed class OauthFixture : IHttpClientFactory
    {
        public const string Issuer = "https://issuer.test/tenant";
        public const string Keys = "https://issuer.test/keys";
        private static readonly MethodInfo ValidateMethod = typeof(McpJwtValidator).GetMethod("Validate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private static readonly MethodInfo DiscoverMethod = typeof(McpJwtValidator).GetMethod("Discover", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private readonly Lazy<McpJwtValidator> validator;
        public TravelOptions Options { get; } = new() { McpPublicOrigin = Origin, McpOAuthAudience = Origin, McpAuthorizationServers = [Issuer] };
        public TestClock Clock { get; } = new();
        public HostingEnvironment Environment { get; } = new() { EnvironmentName = "Development", ApplicationName = "Travel.Api.Tests", ContentRootPath = AppContext.BaseDirectory, ContentRootFileProvider = new NullFileProvider() };
        public Func<string, CancellationToken, Task<HttpResponseMessage>> Handler { get; set; }

        public OauthFixture(Signer signer, Func<string, CancellationToken, Task<HttpResponseMessage>> handler, bool pinned = false)
        {
            Handler = handler;
            if (pinned) Options.McpOAuthIssuers = [new() { Issuer = Issuer, JwksUri = Keys }];
            validator = new(() => new(Microsoft.Extensions.Options.Options.Create(Options), this, Clock, Environment));
            _ = signer;
        }

        public async Task<Token?> Validate(string value)
        {
            var task = (Task)ValidateMethod.Invoke(validator.Value, [value, "/mcp", CancellationToken.None])!;
            await task;
            var result = task.GetType().GetProperty("Result")!.GetValue(task);
            return result is null ? null : new(result.GetType().GetProperty("Scope")!.GetValue(result)!.ToString()!);
        }

        public async Task<Uri?> Discover(string issuer, Uri? failed)
        {
            var task = (Task)DiscoverMethod.Invoke(validator.Value, [issuer, Options, CancellationToken.None, failed])!;
            await task;
            return (Uri?)task.GetType().GetProperty("Result")!.GetValue(task);
        }

        public HttpClient CreateClient(string name) => new(new CapturingHandler((request, token) => Handler(request.RequestUri!.AbsoluteUri, token)), false) { Timeout = Timeout.InfiniteTimeSpan };
        private sealed class CapturingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
        }
    }

    private sealed record Token(string Scope);

    private sealed class Signer : IDisposable
    {
        private readonly string algorithm;
        private readonly RSA? rsa;
        private readonly ECDsa? ec;
        public Signer(string algorithm)
        {
            this.algorithm = algorithm;
            if (algorithm == "ES256") ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            else rsa = RSA.Create(2048);
        }
        public Dictionary<string, object?> Jwk(string kid, string? algorithm = "default", string? use = "sig")
        {
            var result = new Dictionary<string, object?> { ["kid"] = kid, ["kty"] = rsa is null ? "EC" : "RSA" };
            if (algorithm == "default") algorithm = this.algorithm;
            if (algorithm is not null) result["alg"] = algorithm;
            if (use is not null) result["use"] = use;
            if (rsa is not null)
            {
                var parameters = rsa.ExportParameters(false);
                result["n"] = Encode(parameters.Modulus!); result["e"] = Encode(parameters.Exponent!);
            }
            if (ec is not null)
            {
                var parameters = ec.ExportParameters(false);
                result["crv"] = "P-256"; result["x"] = Encode(parameters.Q.X!); result["y"] = Encode(parameters.Q.Y!);
            }
            return result;
        }
        public string Token(string kid, string? scope, string issuer = OauthFixture.Issuer, long? expiry = null, Dictionary<string, object?>? claims = null, Dictionary<string, object?>? headers = null)
        {
            var header = new Dictionary<string, object?> { ["alg"] = algorithm, ["kid"] = kid };
            if (headers is not null) foreach (var pair in headers) header[pair.Key] = pair.Value;
            var body = new Dictionary<string, object?> { ["iss"] = issuer, ["sub"] = "subject", ["aud"] = Origin, ["exp"] = expiry ?? new DateTimeOffset(2026, 12, 21, 12, 10, 0, TimeSpan.Zero).ToUnixTimeSeconds() };
            if (scope is not null) body["scope"] = scope;
            if (claims is not null) foreach (var claim in claims) body[claim.Key] = claim.Value;
            var data = Encode(JsonSerializer.SerializeToUtf8Bytes(header)) + "." + Encode(JsonSerializer.SerializeToUtf8Bytes(body));
            var signature = rsa is not null
                ? rsa.SignData(Encoding.ASCII.GetBytes(data), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                : ec!.SignData(Encoding.ASCII.GetBytes(data), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return data + "." + Encode(signature);
        }
        public void Dispose() { rsa?.Dispose(); ec?.Dispose(); }
        private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed class MemoryCredentials : IIntegrationCredentialStore
    {
        public IntegrationCredential? Current { get; private set; }
        public IntegrationCredential Add(string provider)
        {
            Current = new IntegrationCredential("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", provider, "synthetic-client-secret");
            return Current;
        }
        public Task<IntegrationCredential?> GetAsync(string provider, string credentialId, CancellationToken token) =>
            Task.FromResult(Current?.Provider == provider && Current.Id == credentialId ? Current : null);
    }

    private sealed class ScriptedAdapter : IIntegrationAdapter
    {
        public IntegrationKind Kind => IntegrationKind.Email;
        public string Provider => "provider";
        public IReadOnlyList<IntegrationEvent>? Events { get; set; } = [];
        public Exception? Throw { get; set; }
        public Task<IReadOnlyList<IntegrationEvent>> FetchAsync(IntegrationProviderRequest request, IntegrationCredential credential, IIntegrationProviderTransport transport, CancellationToken token)
        {
            if (Throw is not null) throw Throw;
            return Task.FromResult(Events!);
        }
    }
}
