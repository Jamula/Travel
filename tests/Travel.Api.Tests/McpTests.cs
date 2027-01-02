using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public async Task External_JWT_requires_a_live_exact_subject_grant_and_never_elevates_scope()
    {
        await using var host = await Host.Start(oauth: true, external: true, jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other");
        var grant = await host.Grant(owner, owner.Trip, "write");
        var token = host.OAuth.Jwt("subject-1", "travel:write");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip })).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("PUT", $"/mcp/authorizations/{grant.Id}/binding", null,
            new { issuer = "https://issuer.test/tenant", subject = "subject-1", proof = token })).StatusCode);
        var bound = await host.Send("PUT", $"/mcp/authorizations/{grant.Id}/binding", owner,
            new { issuer = "https://issuer.test/tenant", subject = "subject-1", proof = token });
        Assert.AreEqual(HttpStatusCode.OK, bound.StatusCode);
        Assert.IsFalse((await bound.Content.ReadAsStringAsync()).Contains("subject-1", StringComparison.Ordinal));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(token, "ping", new { })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(token, "travel.get_trip", new { tripId = other })).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Tool(host.OAuth.Jwt("subject-2", "travel:write"), "travel.get_trip", new { tripId = owner.Trip })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(host.OAuth.Jwt("subject-1", "travel:read"), "travel.update_trip",
            new { tripId = owner.Trip, title = "No", revision = 1, idempotencyKey = "no" })).Status);
        var approval = await host.Tool(token, "travel.approve_action", new { tripId = owner.Trip, action = "booking", target = "hotel", idempotencyKey = "approval" });
        Assert.AreEqual(HttpStatusCode.OK, approval.Status);
        var approvalId = approval.Structured.GetProperty("approvalId").GetString();
        var effect = await host.Tool(grant, "travel.external_action", new { tripId = owner.Trip, action = "booking", target = "hotel", approvalId, idempotencyKey = "effect" });
        Assert.AreEqual(HttpStatusCode.OK, effect.Status);
        Assert.AreEqual(1, host.Fake.Calls);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(token, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel", approvalId, idempotencyKey = "repeat" })).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/mcp/authorizations/{grant.Id}/binding", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(token, "ping", new { })).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(grant, "travel.get_trip", new { tripId = owner.Trip })).Status);
        await host.Send("PUT", $"/mcp/authorizations/{grant.Id}/binding", owner, new { issuer = "https://issuer.test/tenant", subject = "subject-1", proof = token });
        await host.Send("DELETE", $"/mcp/authorizations/{grant.Id}", owner);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(token, "ping", new { })).Status);
        var fresh = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", $"/mcp/authorizations/{fresh.Id}/binding", owner,
            new { issuer = "https://issuer.test/tenant", subject = "subject-1", proof = host.OAuth.Jwt("subject-1", "travel:read") })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(token, "travel.update_trip",
            new { tripId = owner.Trip, title = "No", revision = 1, idempotencyKey = "read-grant" })).Status);
        await host.Send("POST", "/api/v1/auth/logout", owner);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(token, "ping", new { })).Status);
    }

    [TestMethod]
    public async Task External_JWT_rejects_untrusted_or_malformed_tokens_and_preserves_viewer_denial()
    {
        await using var host = await Host.Start(oauth: true, external: true, jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var grant = await host.Grant(viewer, owner.Trip, "write");
        var valid = host.OAuth.Jwt("viewer", "travel:write");
        await host.Send("PUT", $"/mcp/authorizations/{grant.Id}/binding", viewer, new { issuer = "https://issuer.test/tenant", subject = "viewer", proof = valid });
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(valid, "travel.get_trip", new { tripId = owner.Trip })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(valid, "travel.update_trip",
            new { tripId = owner.Trip, title = "No", revision = 1, idempotencyKey = "viewer" })).Status);
        var invalid = new[]
        {
            host.OAuth.Jwt("viewer", "travel:write", issuer: "https://other.test/tenant"),
            host.OAuth.Jwt("viewer", "travel:write", audience: "https://other.test"),
            host.OAuth.Jwt("viewer", "travel:write", audience: "https://travel.test/other"),
            host.OAuth.Jwt("viewer", "travel:write", expiry: host.Clock.GetUtcNow().ToUnixTimeSeconds()),
            host.OAuth.Jwt("viewer", "travel:write", nbf: host.Clock.GetUtcNow().AddMinutes(1).ToUnixTimeSeconds()),
            host.OAuth.Jwt("viewer", "other:write"),
            host.OAuth.Jwt("viewer", "travel:write", algorithm: "HS256"),
            host.OAuth.Jwt("viewer", "travel:write", kid: "wrong"),
            host.OAuth.Jwt("viewer", "travel:write", wrongSignature: true),
            host.OAuth.Jwt("viewer", "travel:write", headers: new() { ["jku"] = "https://attacker.test/keys" }),
            host.OAuth.Jwt("viewer", "travel:write", headers: new() { ["crit"] = new[] { "unknown" } }),
            host.OAuth.Jwt("viewer", "travel:write", claims: new() { ["aud"] = new[] { "https://travel.test", "https://attacker.test" } }),
            "invalid.jwt.value"
        };
        foreach (var token in invalid)
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip })).Status);
        Assert.IsTrue(host.OAuth.Calls.All(uri => uri == "https://issuer.test/keys"));
        var wrongActor = await host.Send("PUT", $"/mcp/authorizations/{grant.Id}/binding", owner,
            new { issuer = "https://issuer.test/tenant", subject = "viewer", proof = valid });
        Assert.AreEqual(HttpStatusCode.NotFound, wrongActor.StatusCode);
    }

    [TestMethod]
    public async Task External_binding_creation_is_atomic_and_issuer_metadata_is_approved()
    {
        await using var host = await Host.Start(oauth: true, external: true);
        var owner = await host.Bootstrap();
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var grant = await host.Grant(owner, owner.Trip, "read", subject: "subject");
        var token = host.OAuth.Jwt("subject", "travel:read");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip })).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip })).Status);
        CollectionAssert.AreEqual(new[] { "https://issuer.test/.well-known/oauth-authorization-server/tenant", "https://issuer.test/keys" }, host.OAuth.Calls.ToArray());
        var conflict = await host.Send("POST", "/mcp/authorizations", viewer,
            new { tripId = owner.Trip, scope = "write", issuer = "https://issuer.test/tenant", subject = "subject", proof = token });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.IsFalse((await conflict.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("id", out _));
        var recovery = await host.Send("POST", "/api/mcp/authorizations", owner,
            new { tripId = owner.Trip, scope = "write", issuer = "https://issuer.test/tenant", subject = "subject", proof = token });
        Assert.AreEqual(HttpStatusCode.Conflict, recovery.StatusCode);
        var recoveryBody = await recovery.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(grant.Id, recoveryBody.GetProperty("id").GetString());
        Assert.IsFalse(recoveryBody.TryGetProperty("token", out _));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_grants WHERE revoked_at IS NULL", [], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_oauth_bindings", [], default)).First!.Value.Number("n"));
        var wrong = await host.Send("POST", "/mcp/authorizations", owner,
            new { tripId = owner.Trip, scope = "read", issuer = "https://unlisted.test", subject = "subject", proof = token });
        Assert.AreEqual(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/mcp/authorizations/{recoveryBody.GetProperty("id").GetString()}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(token, "ping", new { })).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(grant, "ping", new { })).Status);
        var viewerGrant = await host.Grant(viewer, owner.Trip, "read", subject: "subject");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(token, "travel.update_trip",
            new { tripId = owner.Trip, title = "No", revision = 1, idempotencyKey = "viewer" })).Status);
        Assert.IsNotNull(viewerGrant);
    }

    [TestMethod]
    public async Task Binding_rejects_non_objects_without_mutation_and_preserves_static_grants()
    {
        await using var host = await Host.Start(oauth: true, external: true, jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "read");
        var token = host.OAuth.Jwt("subject", "travel:read");
        var args = new { issuer = "https://issuer.test/tenant", subject = "subject", proof = token };
        var path = $"/mcp/authorizations/{grant.Id}/binding";
        foreach (var body in new object?[] { Array.Empty<object>(), new[] { args }, "text", 42, true, JsonSerializer.SerializeToElement<object?>(null) })
        {
            var response = await host.Send("PUT", path, owner, body);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.AreEqual(0, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_oauth_bindings", [], default)).First!.Value.Number("n"));
        }
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", "/mcp/authorizations", owner, Array.Empty<object>())).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", path, owner, args)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(token, "ping", new { })).Status);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("PUT", path, owner, Array.Empty<object>())).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(token, "ping", new { })).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", path, owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(token, "ping", new { })).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(grant, "ping", new { })).Status);
    }

    [TestMethod]
    public async Task Concurrent_bound_grant_retries_recover_the_same_id_without_orphans()
    {
        await using var host = await Host.Start(oauth: true, external: true, jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var proof = host.OAuth.Jwt("subject", "travel:read");
        var body = new { tripId = owner.Trip, scope = "read", issuer = "https://issuer.test/tenant", subject = "subject", proof };
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => host.Send("POST", "/mcp/authorizations", owner, body)));
        var created = attempts.Single(response => response.StatusCode == HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        foreach (var conflict in attempts.Where(response => response != created))
        {
            Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
            var recovered = await conflict.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(id, recovered.GetProperty("id").GetString());
            Assert.IsFalse(recovered.TryGetProperty("token", out _));
        }
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_grants", [], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_oauth_bindings", [], default)).First!.Value.Number("n"));
        Assert.AreEqual(0, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_grant_binding_requests", [], default)).First!.Value.Number("n"));
        host.Gateway.Migrate();
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_oauth_bindings", [], default)).First!.Value.Number("n"));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(proof, "ping", new { })).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/mcp/authorizations/{id}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(proof, "ping", new { })).Status);
    }

    [TestMethod]
    public async Task Cosmos_bound_grants_are_atomic_and_allow_only_the_actor_to_recover()
    {
        var store = new CosmosGatewayTests.FakeCosmosStore();
        var gateway = new CosmosGateway(store);
        var owner = TokenService.NewId(); var other = TokenService.NewId(); var trip = TokenService.NewId(); var session = TokenService.NewId();
        var now = "2026-12-21T00:00:00Z"; var expiry = "2027-01-01T00:00:00Z";
        var issuer = "https://issuer.test/tenant"; var hash = TokenService.Hash("subject");
        var bootstrap = await gateway.Query(Sql.Bootstrap, [TokenService.NewId(), owner, trip, TokenService.Hash("recovery"), TokenService.Hash("session"),
            session, TokenService.Hash("csrf"), "Owner", expiry, expiry, "Trip", "trip", TokenService.Hash("recovery"), now], default);
        Assert.AreEqual(trip, bootstrap.First!.Value.Text("trip_id"));
        var grant = TokenService.NewId();
        object?[] Args(string id, string actor, string secret) => [id, actor, trip, session, TokenService.Hash(secret), "read", now, expiry, actor, trip, session, actor, now,
            issuer, hash, issuer, hash, now, now];
        var bound = await gateway.Query(McpSqlText("GrantBound"), Args(grant, owner, "first"), default);
        Assert.AreEqual(grant, bound.First!.Value.Text("id"));
        var recovery = await gateway.Query(McpSqlText("BoundGrant"), [issuer, hash, owner, now, now], default);
        Assert.AreEqual(grant, recovery.First!.Value.Text("id"));
        Assert.AreEqual(0, (await gateway.Query(McpSqlText("BoundGrant"), [issuer, hash, other, now, now], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(McpSqlText("GrantBound"), Args(TokenService.NewId(), owner, "retry"), default)).Rows.Count);
        Assert.AreEqual(1, store.Snapshot().Count(item => item.Type == "grant"));
        Assert.AreEqual(1, (await gateway.Query(McpSqlText("ExternalAuthenticate"), [issuer, hash, now, now], default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(McpSqlText("Bind"), [issuer, hash, now, grant, owner, session, now, now, issuer, hash, now, now], default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(McpSqlText("Unbind"), [grant, owner, session, now, now], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(McpSqlText("ExternalAuthenticate"), [issuer, hash, now, now], default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(McpSqlText("Authenticate"), [TokenService.Hash("first"), now, now], default)).Rows.Count);
        Assert.AreEqual(1, (await gateway.Query(McpSqlText("Revoke"), [now, grant, owner], default)).Rows.Count);
        Assert.AreEqual(0, (await gateway.Query(McpSqlText("Authenticate"), [TokenService.Hash("first"), now, now], default)).Rows.Count);
    }

    private static string McpSqlText(string field) =>
        (string)typeof(MultiTrip).Assembly.GetType("Travel.Api.McpSql")!.GetField(field,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;

    [TestMethod]
    public async Task Binding_requires_cryptographic_subject_proof_and_cannot_hijack_an_existing_subject()
    {
        await using var host = await Host.Start(oauth: true, external: true, jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var ownerGrant = await host.Grant(owner, owner.Trip, "read", subject: "owner-subject");
        var viewerGrant = await host.Grant(viewer, owner.Trip, "read");
        var ownerProof = host.OAuth.Jwt("owner-subject", "travel:read");
        var viewerProof = host.OAuth.Jwt("viewer-subject", "travel:read");
        var wrongIssuer = host.OAuth.Jwt("owner-subject", "travel:read", issuer: "https://other.test/tenant");
        var wrongAudience = host.OAuth.Jwt("owner-subject", "travel:read", audience: "https://attacker.test");
        var wrongSignature = host.OAuth.Jwt("owner-subject", "travel:read", wrongSignature: true);
        var attempts = new object?[]
        {
            new { issuer = "https://issuer.test/tenant", subject = "owner-subject" },
            new { issuer = "https://issuer.test/tenant", subject = "owner-subject", proof = viewerProof },
            new { issuer = "https://issuer.test/tenant", subject = "owner-subject", proof = wrongIssuer },
            new { issuer = "https://issuer.test/tenant", subject = "owner-subject", proof = wrongAudience },
            new { issuer = "https://issuer.test/tenant", subject = "owner-subject", proof = wrongSignature },
            new { issuer = "https://issuer.test/tenant", subject = "owner-subject", proof = "invalid.jwt.value" }
        };
        foreach (var attempt in attempts)
        {
            var put = await host.Send("PUT", $"/mcp/authorizations/{viewerGrant.Id}/binding", viewer, attempt);
            Assert.AreEqual(HttpStatusCode.BadRequest, put.StatusCode);
            Assert.IsFalse((await put.Content.ReadAsStringAsync()).Contains(viewerProof, StringComparison.Ordinal));
        }
        var missing = await host.Send("POST", "/mcp/authorizations", viewer, new { tripId = owner.Trip, scope = "read",
            issuer = "https://issuer.test/tenant", subject = "owner-subject" });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        var mismatch = await host.Send("POST", "/mcp/authorizations", viewer, new { tripId = owner.Trip, scope = "read",
            issuer = "https://issuer.test/tenant", subject = "owner-subject", proof = viewerProof });
        Assert.AreEqual(HttpStatusCode.BadRequest, mismatch.StatusCode);
        var hijack = await host.Send("PUT", $"/mcp/authorizations/{viewerGrant.Id}/binding", viewer,
            new { issuer = "https://issuer.test/tenant", subject = "owner-subject", proof = ownerProof });
        Assert.AreEqual(HttpStatusCode.NotFound, hijack.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(ownerProof, "travel.get_trip", new { tripId = owner.Trip })).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Tool(viewerProof, "travel.get_trip", new { tripId = owner.Trip })).Status);
        var own = await host.Send("PUT", $"/mcp/authorizations/{viewerGrant.Id}/binding", viewer,
            new { issuer = "https://issuer.test/tenant", subject = "viewer-subject", proof = viewerProof });
        Assert.AreEqual(HttpStatusCode.OK, own.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(viewerProof, "travel.get_trip", new { tripId = owner.Trip })).Status);
        Assert.IsNotNull(ownerGrant);
    }

    [TestMethod]
    public async Task External_binding_proof_requires_the_live_exact_issuer_subject_and_expiry_without_replacing_a_live_binding()
    {
        const string issuer = "https://issuer.test/tenant";
        const string subject = "bound-subject";
        await using var host = await Host.Start(oauth: true, external: true, jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "read", subject: subject);
        var path = $"/mcp/authorizations/{grant.Id}/binding";
        var valid = host.OAuth.Jwt(subject, "travel:read");
        var other = host.OAuth.Jwt("different-subject", "travel:read", claims: new() { ["email"] = subject });
        var expired = host.OAuth.Jwt(subject, "travel:read", expiry: host.Clock.GetUtcNow().ToUnixTimeSeconds());
        var future = host.OAuth.Jwt(subject, "travel:read", nbf: host.Clock.GetUtcNow().AddSeconds(1).ToUnixTimeSeconds());
        var wrongIssuer = host.OAuth.Jwt(subject, "travel:read", issuer: "https://issuer.test/tenant/");
        var attempts = new object?[]
        {
            new { issuer, subject, proof = other },
            new { issuer, subject, proof = expired },
            new { issuer, subject, proof = future },
            new { issuer, subject, proof = wrongIssuer },
            new { issuer, subject, proof = host.OAuth.Jwt(subject, "travel:read", audience: "https://other.test") },
            new { issuer, subject, externalSubject = "different-subject", proof = valid },
            new { issuer, externalIssuer = "https://other.test/tenant", subject, proof = valid },
            new { issuer, subject, proof = "invalid.jwt.value" }
        };
        foreach (var attempt in attempts)
        {
            var put = await host.Send("PUT", path, owner, attempt);
            Assert.AreEqual(HttpStatusCode.BadRequest, put.StatusCode);
            Assert.IsFalse((await put.Content.ReadAsStringAsync()).Contains(valid, StringComparison.Ordinal));
            Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(valid, "travel.get_trip", new { tripId = owner.Trip })).Status);
        }
        var aliases = await host.Send("PUT", path, owner, new { issuer, externalIssuer = issuer, subject, externalSubject = subject, proof = valid });
        Assert.AreEqual(HttpStatusCode.OK, aliases.StatusCode);
        var staticGrant = await host.Grant(owner, owner.Trip, "read");
        var second = await host.Send("PUT", $"/mcp/authorizations/{staticGrant.Id}/binding", owner, new { issuer, subject, proof = valid });
        Assert.AreEqual(HttpStatusCode.NotFound, second.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(valid, "travel.get_trip", new { tripId = owner.Trip })).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(staticGrant, "travel.get_trip", new { tripId = owner.Trip })).Status);
    }

    [TestMethod]
    public async Task External_resource_audience_must_match_the_explicit_canonical_resource()
    {
        await using var host = await Host.Start(oauth: true, external: true, audience: "https://travel.test/api/mcp", jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "read", subject: "subject");
        var token = host.OAuth.Jwt("subject", "travel:read", audience: "https://travel.test/api/mcp");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(token, "ping", new { }, "/api/mcp")).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(token, "ping", new { }, "/mcp")).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(host.OAuth.Jwt("subject", "travel:read", audience: "https://travel.test"), "ping", new { }, "/api/mcp")).Status);
        foreach (var path in new[] { "/.well-known/oauth-protected-resource/mcp", "/api/.well-known/oauth-protected-resource/mcp", "/mcp/.well-known/oauth-protected-resource" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", path, null)).StatusCode, path);
        foreach (var path in new[] { "/.well-known/oauth-protected-resource", "/.well-known/oauth-protected-resource/api/mcp",
            "/api/.well-known/oauth-protected-resource", "/api/.well-known/oauth-protected-resource/api/mcp", "/api/mcp/.well-known/oauth-protected-resource" })
        {
            var metadata = await host.Send("GET", path, null);
            Assert.AreEqual(HttpStatusCode.OK, metadata.StatusCode, path);
            Assert.AreEqual("https://travel.test/api/mcp", (await metadata.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("resource").GetString(), path);
        }
        var direct = await host.Send("GET", "/mcp", null);
        Assert.AreEqual("Bearer", direct.Headers.WwwAuthenticate.ToString());
        var invalid = await host.Send("GET", "/mcp", token);
        Assert.AreEqual("Bearer error=\"invalid_token\"", invalid.Headers.WwwAuthenticate.ToString());
        var canonical = await host.Send("GET", "/api/mcp", null);
        Assert.AreEqual("Bearer resource_metadata=\"https://travel.test/api/mcp/.well-known/oauth-protected-resource\", scope=\"travel:read travel:write\"",
            canonical.Headers.WwwAuthenticate.ToString());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(grant, "ping", new { }, "/mcp")).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(grant, "ping", new { }, "/api/mcp")).Status);
    }

    [TestMethod]
    public async Task External_subject_binding_only_authenticates_the_exact_subject_on_advertised_MCP_routes()
    {
        await using var host = await Host.Start(oauth: true, external: true, jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "read", subject: "bound-subject");
        var proof = host.OAuth.Jwt("bound-subject", "travel:read");
        foreach (var path in new[] { "/mcp", "/api/mcp", "/MCP/", "/API/MCP/" })
        {
            Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(proof, "travel.get_trip", new { tripId = owner.Trip }, path)).Status, path);
        }
        var binding = await host.Send("PUT", $"/api/v1/mcp/authorizations/{grant.Id}/binding", owner,
            new { issuer = "https://issuer.test/tenant", subject = "bound-subject", proof });
        Assert.AreEqual(HttpStatusCode.OK, binding.StatusCode);
        foreach (var path in new[] { "/api/v1/mcp", "/api/v1/mcp/" })
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(proof, "ping", new { }, path)).Status, path);
            var request = new { jsonrpc = "2.0", id = 1, method = "ping" };
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("POST", path, owner, request, authorization: "Bearer " + proof)).StatusCode, path);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(grant, "ping", new { }, path)).Status, path);
            Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", path, owner, request, authorization: "Bearer " + grant.Token)).StatusCode, path);
            Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(owner, "ping", new { }, path)).Status, path);
        }
        var invalid = new[]
        {
            host.OAuth.Jwt("different-subject", "travel:read", claims: new() { ["email"] = "bound-subject", ["preferred_username"] = "bound-subject" }),
            host.OAuth.Jwt("bound-subject", "travel:read", claims: new() { ["sub"] = null }),
            host.OAuth.Jwt("bound-subject", "travel:read", claims: new() { ["sub"] = "" }),
            host.OAuth.Jwt("bound-subject", "travel:read", claims: new() { ["sub"] = " " }),
            host.OAuth.Jwt("bound-subject", "travel:read", claims: new() { ["sub"] = "bound-subject\n" }),
            host.OAuth.Jwt("bound-subject", "travel:read", claims: new() { ["sub"] = new string('x', 257) }),
            host.OAuth.Jwt("bound-subject", "travel:read", claims: new() { ["sub"] = 42 }),
            host.OAuth.Jwt("bound-subject", "travel:read", issuer: "https://issuer.test/tenant/"),
            host.OAuth.Jwt("bound-subject", "travel:read", expiry: host.Clock.GetUtcNow().ToUnixTimeSeconds())
        };
        foreach (var token in invalid)
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip })).Status);
        var unbound = await host.Send("PUT", $"/mcp/authorizations/{grant.Id}/binding", owner,
            new { issuer = "https://issuer.test/tenant", subject = "bound-subject", proof = invalid[0] });
        Assert.AreEqual(HttpStatusCode.BadRequest, unbound.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(proof, "travel.get_trip", new { tripId = owner.Trip })).Status);
    }

    [TestMethod]
    public async Task Per_issuer_token_audience_is_exact_while_resource_and_proof_path_stay_canonical()
    {
        const string canonical = "https://travel.test/api/mcp";
        const string tokenAudience = "11111111-2222-4333-8444-555555555555";
        await using var host = await Host.Start(oauth: true, external: true, audience: canonical, tokenAudience: tokenAudience, jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "read", subject: "subject");
        var token = host.OAuth.Jwt("subject", null, audience: tokenAudience, claims: new() { ["scp"] = "read" });
        Assert.AreEqual(HttpStatusCode.OK, (await host.Rpc(token, "ping", new { }, "/api/mcp")).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip }, "/api/mcp")).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(host.OAuth.Jwt("subject", "travel:read", audience: canonical), "ping", new { }, "/api/mcp")).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(host.OAuth.Jwt("subject", "travel:read", audience: "22222222-2222-4222-8222-222222222222"), "ping", new { }, "/api/mcp")).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Rpc(host.OAuth.Jwt("subject", "travel:read", claims: new() { ["aud"] = new[] { tokenAudience, canonical } }), "ping", new { }, "/api/mcp")).Status);
        var metadata = await host.Send("GET", "/api/mcp/.well-known/oauth-protected-resource", null);
        Assert.AreEqual(canonical, (await metadata.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("resource").GetString());
        var invalidProof = await host.Send("PUT", $"/mcp/authorizations/{grant.Id}/binding", owner,
            new { issuer = "https://issuer.test/tenant", subject = "subject", proof = host.OAuth.Jwt("subject", "travel:read", audience: canonical) });
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidProof.StatusCode);
        var validProof = await host.Send("PUT", $"/mcp/authorizations/{grant.Id}/binding", owner,
            new { issuer = "https://issuer.test/tenant", subject = "subject", proof = token });
        Assert.AreEqual(HttpStatusCode.OK, validProof.StatusCode);
        await using var uriHost = await Host.Start(oauth: true, external: true, audience: canonical, tokenAudience: "api://11111111-2222-4333-8444-555555555555", jwks: "https://issuer.test/keys");
        var uriOwner = await uriHost.Bootstrap();
        await uriHost.Grant(uriOwner, uriOwner.Trip, "read", subject: "subject");
        var uriToken = uriHost.OAuth.Jwt("subject", "travel:read", audience: "api://11111111-2222-4333-8444-555555555555");
        Assert.AreEqual(HttpStatusCode.OK, (await uriHost.Rpc(uriToken, "ping", new { }, "/api/mcp")).Status);
    }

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
        Assert.IsTrue(tools.All(tool => !string.IsNullOrWhiteSpace(tool.GetProperty("title").GetString()) &&
            tool.GetProperty("outputSchema").GetProperty("type").GetString() == "object" &&
            !tool.GetProperty("outputSchema").GetProperty("additionalProperties").GetBoolean()));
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
    public async Task ChatGPT_synthetic_connection_discovers_tools_and_reads_the_bound_trip_over_Azure_MCP()
    {
        const string endpoint = "/api/mcp";
        const string resource = "https://travel.test/api/mcp";
        await using var host = await Host.Start(oauth: true, external: true, audience: resource, jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var trip = await host.Create(owner, "m05-synthetic-chatgpt");
        await host.Grant(owner, trip, "read", subject: "synthetic-chatgpt-subject");
        var token = host.OAuth.Jwt("synthetic-chatgpt-subject", "travel:read", audience: resource);

        using var discovery = await host.Send("GET", "/api/mcp/.well-known/oauth-protected-resource", null);
        Assert.AreEqual(HttpStatusCode.OK, discovery.StatusCode);
        var metadata = await discovery.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(resource, metadata.GetProperty("resource").GetString());
        CollectionAssert.AreEqual(new[] { "https://issuer.test/tenant" }, metadata.GetProperty("authorization_servers").EnumerateArray().Select(value => value.GetString()).ToArray());
        CollectionAssert.AreEqual(new[] { "header" }, metadata.GetProperty("bearer_methods_supported").EnumerateArray().Select(value => value.GetString()).ToArray());
        CollectionAssert.AreEqual(new[] { "travel:read", "travel:write" }, metadata.GetProperty("scopes_supported").EnumerateArray().Select(value => value.GetString()).ToArray());

        using var anonymous = await host.Send("POST", endpoint, null, new { jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "synthetic-chatgpt", version = "1" } } });
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.AreEqual("Bearer resource_metadata=\"https://travel.test/api/mcp/.well-known/oauth-protected-resource\", scope=\"travel:read travel:write\"",
            anonymous.Headers.WwwAuthenticate.ToString());
        var anonymousBody = await anonymous.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(-32001, anonymousBody.GetProperty("error").GetProperty("code").GetInt32());

        var init = await host.Rpc(token, "initialize", new { protocolVersion = "2025-11-25", capabilities = new { },
            clientInfo = new { name = "synthetic-chatgpt", version = "1" } }, endpoint);
        Assert.AreEqual(HttpStatusCode.OK, init.Status);
        Assert.AreEqual("2.0", init.Body.GetProperty("jsonrpc").GetString());
        Assert.AreEqual("2025-11-25", init.Body.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.AreEqual("Travel", init.Body.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.AreEqual("1.0.0", init.Body.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString());
        Assert.AreEqual(HttpStatusCode.Accepted, (await host.Rpc(token, "notifications/initialized", new { }, endpoint, notification: true)).Status);

        var list = await host.Rpc(token, "tools/list", new { }, endpoint);
        Assert.AreEqual(HttpStatusCode.OK, list.Status);
        var tools = list.Body.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        CollectionAssert.AreEquivalent(new[] { "travel.get_trip", "travel.update_trip", "travel.suggest_itinerary",
            "travel.approve_action", "travel.external_action", "travel.send_feedback" }, tools.Select(tool => tool.GetProperty("name").GetString()).ToArray());
        var read = tools.Single(tool => tool.GetProperty("name").GetString() == "travel.get_trip");
        Assert.IsTrue(read.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        CollectionAssert.AreEqual(new[] { "tripId" }, read.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(value => value.GetString()).ToArray());

        var result = await host.Tool(token, "travel.get_trip", new { tripId = trip }, endpoint);
        Assert.AreEqual(HttpStatusCode.OK, result.Status);
        Assert.IsFalse(result.Body.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.AreEqual(trip, result.Structured.GetProperty("tripId").GetString());
        Assert.AreEqual("m05-synthetic-chatgpt", result.Structured.GetProperty("slug").GetString());
        Assert.AreEqual("m05-synthetic-chatgpt", result.Structured.GetProperty("title").GetString());
        Assert.AreEqual("owner", result.Structured.GetProperty("role").GetString());
        Assert.AreEqual(1, result.Structured.GetProperty("revision").GetInt32());
        var content = result.Body.GetProperty("result").GetProperty("content")[0];
        Assert.AreEqual("text", content.GetProperty("type").GetString());
        using var text = JsonDocument.Parse(content.GetProperty("text").GetString()!);
        Assert.AreEqual("m05-synthetic-chatgpt", text.RootElement.GetProperty("slug").GetString());
        Assert.AreEqual(trip, text.RootElement.GetProperty("tripId").GetString());
        Assert.IsFalse(result.Body.GetRawText().Contains(token, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ChatGPT_transport_with_Entra_style_scopes_and_token_audience_reads_only_the_bound_synthetic_trip()
    {
        const string endpoint = "/api/mcp";
        const string resource = "https://travel.test/api/mcp";
        const string issuer = "https://issuer.test/tenant";
        const string subject = "synthetic-chatgpt-subject";
        const string tokenAudience = "11111111-2222-4333-8444-555555555555";
        const string scope = "api://11111111-2222-4333-8444-555555555555/read";
        const string writeScope = "api://11111111-2222-4333-8444-555555555555/write";
        const string accept = "application/json, text/event-stream";
        const string version = "2025-11-25";
        await using var host = await Host.Start(oauth: true, external: true, audience: resource, jwks: "https://issuer.test/keys",
            tokenAudience: tokenAudience, entraScopes: true);
        var owner = await host.Bootstrap();
        var trip = await host.Create(owner, "m05-synthetic-chatgpt");
        var token = host.OAuth.Jwt(subject, null, audience: tokenAudience, claims: new() { ["scp"] = "read" });
        using var grant = await host.Send("POST", "/api/mcp/authorizations", owner, new { tripId = trip, scope = "read", issuer, subject, proof = token });
        Assert.AreEqual(HttpStatusCode.Created, grant.StatusCode, await grant.Content.ReadAsStringAsync());
        var grantBody = await grant.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("read", grantBody.GetProperty("scope").GetString());
        Assert.IsFalse(grantBody.GetRawText().Contains(token, StringComparison.Ordinal));

        using var anonymous = await host.Send("POST", endpoint, null, new { jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new { protocolVersion = version, capabilities = new { }, clientInfo = new { name = "synthetic-chatgpt", version = "1" } } }, accept: accept);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.AreEqual($"Bearer resource_metadata=\"https://travel.test/api/mcp/.well-known/oauth-protected-resource\", scope=\"{scope} {writeScope}\"",
            anonymous.Headers.WwwAuthenticate.ToString());
        using var discovery = await host.Send("GET", "/api/mcp/.well-known/oauth-protected-resource", null);
        Assert.AreEqual(HttpStatusCode.OK, discovery.StatusCode);
        var metadata = await discovery.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(resource, metadata.GetProperty("resource").GetString());
        CollectionAssert.AreEqual(new[] { scope, writeScope }, metadata.GetProperty("scopes_supported").EnumerateArray().Select(value => value.GetString()).ToArray());

        var init = await host.Rpc(token, "initialize", new { protocolVersion = version, capabilities = new { },
            clientInfo = new { name = "synthetic-chatgpt", version = "1" } }, endpoint, accept: accept);
        Assert.AreEqual(HttpStatusCode.OK, init.Status);
        Assert.AreEqual(version, init.Body.GetProperty("result").GetProperty("protocolVersion").GetString());
        var notification = await host.Rpc(token, "notifications/initialized", new { }, endpoint, notification: true, protocolVersion: version, accept: accept);
        Assert.AreEqual(HttpStatusCode.Accepted, notification.Status);
        var list = await host.Rpc(token, "tools/list", new { }, endpoint, protocolVersion: version, accept: accept);
        Assert.AreEqual(HttpStatusCode.OK, list.Status);
        var tools = list.Body.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        Assert.IsTrue(tools.Single(tool => tool.GetProperty("name").GetString() == "travel.get_trip")
            .GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        var read = await host.Tool(token, "travel.get_trip", new { tripId = trip }, endpoint, protocolVersion: version, accept: accept);
        Assert.AreEqual(HttpStatusCode.OK, read.Status);
        Assert.IsFalse(read.Body.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.AreEqual(trip, read.Structured.GetProperty("tripId").GetString());
        Assert.AreEqual("m05-synthetic-chatgpt", read.Structured.GetProperty("slug").GetString());
        Assert.AreEqual("owner", read.Structured.GetProperty("role").GetString());
        Assert.IsFalse(read.Body.GetRawText().Contains(token, StringComparison.Ordinal));
        var resourceToken = host.OAuth.Jwt(subject, null, audience: resource, claims: new() { ["scp"] = "read" });
        var wrongAudience = await host.Tool(resourceToken, "travel.get_trip", new { tripId = trip }, endpoint, protocolVersion: version, accept: accept);
        Assert.AreEqual(HttpStatusCode.Unauthorized, wrongAudience.Status);
        Assert.AreEqual(-32001, wrongAudience.Body.GetProperty("error").GetProperty("code").GetInt32());
        var write = await host.Tool(token, "travel.update_trip", new { tripId = trip, title = "No", revision = 1, idempotencyKey = "synthetic" },
            endpoint, protocolVersion: version, accept: accept);
        Assert.AreEqual(HttpStatusCode.Forbidden, write.Status);
        Assert.AreEqual(-32003, write.Body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.AreEqual(0, await host.Count("commands", trip));
        Assert.AreEqual(0, await host.Count("effects", trip));
    }

    [TestMethod]
    public async Task OAuth_discovery_is_opt_in_public_and_bound_to_the_explicit_origin()
    {
        await using var host = await Host.Start(oauth: true);
        host.Gateway.Statements.Clear();
        var cases = new Dictionary<string, string>
        {
            ["/.well-known/oauth-protected-resource"] = "/api/mcp",
            ["/.well-known/oauth-protected-resource/mcp"] = "/mcp",
            ["/.well-known/oauth-protected-resource/api/mcp"] = "/api/mcp",
            ["/api/.well-known/oauth-protected-resource"] = "/api/mcp",
            ["/api/.well-known/oauth-protected-resource/mcp"] = "/mcp",
            ["/api/.well-known/oauth-protected-resource/api/mcp"] = "/api/mcp",
            ["/mcp/.well-known/oauth-protected-resource"] = "/mcp",
            ["/api/mcp/.well-known/oauth-protected-resource"] = "/api/mcp"
        };
        foreach (var (path, resource) in cases)
        {
            using var response = await host.Send("GET", path, null, host: "attacker.test");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("no-store", response.Headers.CacheControl!.ToString());
            var metadata = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("https://travel.test" + resource, metadata.GetProperty("resource").GetString());
            CollectionAssert.AreEqual(new[] { "https://issuer.test/tenant" }, metadata.GetProperty("authorization_servers").EnumerateArray().Select(value => value.GetString()).ToArray());
            CollectionAssert.AreEqual(new[] { "header" }, metadata.GetProperty("bearer_methods_supported").EnumerateArray().Select(value => value.GetString()).ToArray());
            CollectionAssert.AreEqual(new[] { "travel:read", "travel:write" }, metadata.GetProperty("scopes_supported").EnumerateArray().Select(value => value.GetString()).ToArray());
            Assert.AreEqual("Travel MCP", metadata.GetProperty("resource_name").GetString());
        }
        Assert.AreEqual(0, host.Gateway.Statements.Count);
        var anonymous = await host.Rpc(null, "tools/list", new { });
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.Status);
        using var direct = await host.Send("GET", "/mcp", null, host: "attacker.test");
        Assert.AreEqual(HttpStatusCode.Unauthorized, direct.StatusCode);
        Assert.AreEqual("Bearer resource_metadata=\"https://travel.test/.well-known/oauth-protected-resource/mcp\", scope=\"travel:read travel:write\"",
            direct.Headers.WwwAuthenticate.ToString());
        using var azure = await host.Send("GET", "/api/mcp", null, host: "attacker.test");
        Assert.AreEqual("Bearer resource_metadata=\"https://travel.test/api/mcp/.well-known/oauth-protected-resource\", scope=\"travel:read travel:write\"",
            azure.Headers.WwwAuthenticate.ToString());
        foreach (var path in new[] { "/api/mcp/", "/API/MCP", "/Api/Mcp/" })
        {
            using var equivalent = await host.Send("GET", path, null, host: "attacker.test");
            Assert.AreEqual(HttpStatusCode.Unauthorized, equivalent.StatusCode);
            Assert.AreEqual(azure.Headers.WwwAuthenticate.ToString(), equivalent.Headers.WwwAuthenticate.ToString());
        }
        using var directEquivalent = await host.Send("GET", "/MCP/", null, host: "attacker.test");
        Assert.AreEqual(direct.Headers.WwwAuthenticate.ToString(), directEquivalent.Headers.WwwAuthenticate.ToString());
        using var invalid = await host.Send("POST", "/api/mcp", null, new { jsonrpc = "2.0", id = 1, method = "ping" },
            authorization: "Bearer " + TokenService.NewToken(), host: "attacker.test");
        Assert.AreEqual(HttpStatusCode.Unauthorized, invalid.StatusCode);
        Assert.AreEqual("Bearer error=\"invalid_token\", resource_metadata=\"https://travel.test/api/mcp/.well-known/oauth-protected-resource\", scope=\"travel:read travel:write\"",
            invalid.Headers.WwwAuthenticate.ToString());
        Assert.IsFalse(invalid.Headers.WwwAuthenticate.ToString().Contains("attacker.test", StringComparison.Ordinal));
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(grant, "travel.get_trip", new { tripId = owner.Trip })).Status);
    }

    [TestMethod]
    public async Task Static_tokens_remain_supported_without_advertising_an_unconfigured_OAuth_provider()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "read");
        using var discovery = await host.Send("GET", "/.well-known/oauth-protected-resource/api/mcp", null);
        Assert.AreEqual(HttpStatusCode.NotFound, discovery.StatusCode);
        using var alias = await host.Send("GET", "/api/mcp/.well-known/oauth-protected-resource", null);
        Assert.AreEqual(HttpStatusCode.NotFound, alias.StatusCode);
        using var anonymous = await host.Send("GET", "/mcp", null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.AreEqual("Bearer", anonymous.Headers.WwwAuthenticate.ToString());
        using var invalid = await host.Send("POST", "/mcp", null, new { jsonrpc = "2.0", id = 1, method = "ping" },
            authorization: "Basic ignored");
        Assert.AreEqual(HttpStatusCode.Unauthorized, invalid.StatusCode);
        Assert.AreEqual("Bearer error=\"invalid_token\"", invalid.Headers.WwwAuthenticate.ToString());
        using var oauthToken = await host.Send("POST", "/mcp", null, new { jsonrpc = "2.0", id = 1, method = "ping" },
            authorization: "Bearer opaque.oauth.token");
        Assert.AreEqual(HttpStatusCode.Unauthorized, oauthToken.StatusCode);
        using var supported = await host.Send("POST", "/mcp", null, new { jsonrpc = "2.0", id = 1, method = "ping" },
            authorization: "bEaReR   " + grant.Token, accept: "application/json, text/event-stream", contentType: "application/json; charset=utf-8");
        Assert.AreEqual(HttpStatusCode.OK, supported.StatusCode);
        using var quoted = await host.Send("POST", "/mcp", null, new { jsonrpc = "2.0", id = 1, method = "ping" },
            authorization: "Bearer " + grant.Token, contentType: "application/json; charset=\"utf-8\"");
        Assert.AreEqual(HttpStatusCode.OK, quoted.StatusCode);
        Assert.AreEqual("Bearer", (await host.Send("DELETE", "/mcp", null)).Headers.WwwAuthenticate.ToString());
    }

    [TestMethod]
    public async Task Transport_preserves_json_and_validates_request_identity_and_acceptable_media()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        using var standard = await host.Send("POST", "/mcp", owner, new { jsonrpc = "2.0", id = 1, method = "ping" },
            accept: "application/json, text/event-stream");
        Assert.AreEqual(HttpStatusCode.OK, standard.StatusCode);
        using var wrongContent = await host.Send("POST", "/mcp", owner, new { jsonrpc = "2.0", id = 1, method = "ping" },
            contentType: "application/jsonjunk");
        Assert.AreEqual(HttpStatusCode.BadRequest, wrongContent.StatusCode);
        using var unacceptable = await host.Send("POST", "/mcp", owner, new { jsonrpc = "2.0", id = 1, method = "ping" },
            accept: "application/json;q=0, text/event-stream");
        Assert.AreEqual(HttpStatusCode.NotAcceptable, unacceptable.StatusCode);
        using var excluded = await host.Send("POST", "/mcp", owner, new { jsonrpc = "2.0", id = 1, method = "ping" },
            accept: "application/json;q=0, */*");
        Assert.AreEqual(HttpStatusCode.NotAcceptable, excluded.StatusCode);
        using var wrongCharset = await host.Send("POST", "/mcp", owner, new { jsonrpc = "2.0", id = 1, method = "ping" },
            contentType: "application/json; charset=iso-8859-1");
        Assert.AreEqual(HttpStatusCode.BadRequest, wrongCharset.StatusCode);
        using var missingId = await host.Send("POST", "/mcp", owner, new { jsonrpc = "2.0", method = "ping" });
        Assert.AreEqual(HttpStatusCode.BadRequest, missingId.StatusCode);
        Assert.AreEqual(-32600, (await missingId.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetInt32());
        using var invalidOrigin = await host.Send("GET", "/mcp", owner, origin: "https://wrong.test");
        Assert.AreEqual(HttpStatusCode.Forbidden, invalidOrigin.StatusCode);
        using var unauthenticated = await host.Send("POST", "/mcp", null, new { jsonrpc = "2.0", id = 9, method = "ping" },
            contentType: "text/plain", accept: "text/plain");
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.AreEqual("Bearer", unauthenticated.Headers.WwwAuthenticate.ToString());
        Assert.AreEqual(9, (await unauthenticated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task Tool_output_schemas_describe_the_structured_results()
    {
        await using var host = await Host.Start(feedback: true);
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "write");
        var list = await host.Rpc(grant, "tools/list", new { });
        var schemas = list.Body.GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(tool => tool.GetProperty("name").GetString()!, tool => tool.GetProperty("outputSchema"));
        var trip = await host.Tool(grant, "travel.get_trip", new { tripId = owner.Trip });
        var update = await host.Tool(grant, "travel.update_trip", new { tripId = owner.Trip, title = "New title", revision = 1, idempotencyKey = "schema" });
        var suggestions = await host.Tool(grant, "travel.suggest_itinerary", new { tripId = owner.Trip });
        var approval = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "booking", target = "hotel", idempotencyKey = "approve-schema" });
        var external = await host.Tool(grant, "travel.external_action", new { tripId = owner.Trip, action = "booking", target = "hotel",
            approvalId = approval.Structured.GetProperty("approvalId").GetString(), idempotencyKey = "external-schema" });
        var rejection = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "payment", target = "hotel",
            decision = "reject", idempotencyKey = "reject-schema" });
        var feedback = await host.Tool(grant, "travel.send_feedback", new { kind = "General", title = "Synthetic feedback", details = "Synthetic public feedback.", publish = true });
        AssertOutput(schemas["travel.get_trip"], trip);
        AssertOutput(schemas["travel.update_trip"], update);
        AssertOutput(schemas["travel.suggest_itinerary"], suggestions);
        AssertOutput(schemas["travel.approve_action"], approval);
        AssertOutput(schemas["travel.approve_action"], rejection);
        AssertOutput(schemas["travel.external_action"], external);
        AssertOutput(schemas["travel.send_feedback"], feedback);
        Assert.AreEqual("uri", schemas["travel.send_feedback"].GetProperty("properties").GetProperty("issueUrl").GetProperty("format").GetString());
        Assert.AreEqual(JsonValueKind.Array, schemas["travel.get_trip"].GetProperty("properties").GetProperty("startDate").GetProperty("type").ValueKind);
    }

    [TestMethod]
    public void OAuth_configuration_rejects_unsafe_or_incomplete_discovery()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        var validator = new TravelOptionsValidator(builder.Environment, builder.Configuration);
        var valid = new TravelOptions
        {
            BootstrapSecret = "synthetic-bootstrap-secret-for-test-only-0001",
            McpPublicOrigin = "https://travel.test",
            McpAuthorizationServers = ["https://issuer.test/tenant"],
            McpOAuthScopes = ["travel:read"]
        };
        Assert.IsTrue(validator.Validate(null, valid).Succeeded);
        valid.McpPublicOrigin = "https://attacker.test@travel.test";
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpPublicOrigin = "https://travel.test/path";
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpPublicOrigin = "https://travel.test/?query";
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpPublicOrigin = "https://travel.test";
        valid.McpAuthorizationServers = ["https://issuer.test/tenant", "https://issuer.test/tenant"];
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpAuthorizationServers = ["https://issuer.test/tenant#fragment"];
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpAuthorizationServers = ["https://issuer.test/tenant"];
        valid.McpPublicOrigin = null;
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpPublicOrigin = "https://travel.test";
        valid.McpOAuthScopes = ["bad scope"];
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpOAuthScopes = ["travel:read\n"];
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpOAuthScopes = ["travel:read\r\n"];
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpOAuthScopes = ["travel:read"];
        valid.McpAuthorizationServers = [];
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpOAuthScopes = [];
        Assert.IsTrue(validator.Validate(null, valid).Succeeded);
        valid.McpOAuthAudience = "https://travel.test/api/mcp";
        valid.McpAuthorizationServers = ["https://issuer.test/tenant"];
        valid.McpOAuthIssuers = [new() { Issuer = "https://issuer.test/tenant", JwksUri = "https://keys.test/jwks", Algorithms = ["RS256"] }];
        Assert.IsTrue(validator.Validate(null, valid).Succeeded);
        foreach (var tokenAudience in new[] { "11111111-2222-4333-8444-555555555555", "api://11111111-2222-4333-8444-555555555555", "https://api.test/resource", "urn:travel:api" })
        {
            valid.McpOAuthIssuers[0].TokenAudience = tokenAudience;
            Assert.IsTrue(validator.Validate(null, valid).Succeeded, tokenAudience);
        }
        foreach (var tokenAudience in new[] { "*", "plain-name", "https://api.test/resource?query", "https://api.test/resource#fragment", "http://api.test", "https://user@api.test", "https://api.test/white space" })
        {
            valid.McpOAuthIssuers[0].TokenAudience = tokenAudience;
            Assert.IsTrue(validator.Validate(null, valid).Failed, tokenAudience);
        }
        valid.McpOAuthIssuers[0].TokenAudience = null;
        valid.McpOAuthAudience = "https://attacker.test/api/mcp";
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpOAuthAudience = "https://travel.test/api/mcp";
        valid.McpOAuthIssuers[0].JwksUri = "http://keys.test/jwks";
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpOAuthIssuers[0].JwksUri = "https://keys.test/jwks";
        valid.McpOAuthIssuers[0].Algorithms = ["HS256"];
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpOAuthIssuers[0].Algorithms = ["RS256"];
        valid.McpOAuthIssuers[0].Issuer = "https://unlisted.test";
        Assert.IsTrue(validator.Validate(null, valid).Failed);
        valid.McpOAuthIssuers[0].Issuer = "https://issuer.test/tenant";
        valid.McpOAuthAudience = null;
        Assert.IsTrue(validator.Validate(null, valid).Failed);
    }

    [TestMethod]
    public void OAuth_scope_mapping_requires_explicit_safe_names_and_fixed_grants()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        var validator = new TravelOptionsValidator(builder.Environment, builder.Configuration);
        var options = new TravelOptions
        {
            BootstrapSecret = "synthetic-bootstrap-secret-for-test-only-0001",
            McpPublicOrigin = "https://travel.test",
            McpAuthorizationServers = ["https://issuer.test/tenant"],
            McpOAuthAudience = "https://travel.test/api/mcp",
            McpOAuthScopes = ["travel:read", "custom.read"],
            McpOAuthIssuers = [new() { Issuer = "https://issuer.test/tenant", ScopeGrants = new(StringComparer.Ordinal) { ["custom.read"] = "read" } }]
        };
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        options.McpOAuthIssuers[0].ScopeGrants["custom.write"] = "write";
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        options.McpOAuthIssuers[0].ScopeGrants["custom.read"] = "admin";
        Assert.IsTrue(validator.Validate(null, options).Failed);
        options.McpOAuthIssuers[0].ScopeGrants["custom.read"] = "read";
        options.McpOAuthIssuers[0].ScopeGrants["bad scope"] = "read";
        Assert.IsTrue(validator.Validate(null, options).Failed);
        options.McpOAuthIssuers[0].ScopeGrants.Remove("bad scope");
        options.McpOAuthIssuers[0].ScopeGrants["travel:read"] = "write";
        Assert.IsTrue(validator.Validate(null, options).Failed);
        options.McpOAuthIssuers[0].ScopeGrants.Remove("travel:read");
        options.McpOAuthIssuers = [];
        Assert.IsTrue(validator.Validate(null, options).Failed);
        options.McpOAuthScopes = ["travel:read", "travel:write", "read", "write"];
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
    }

    [TestMethod]
    public void OAuth_scope_mapping_array_preserves_colons_in_configuration_values()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
            ["Travel:McpPublicOrigin"] = "https://travel.test",
            ["Travel:McpAuthorizationServers:0"] = "https://issuer.test/tenant",
            ["Travel:McpOAuthAudience"] = "https://travel.test/api/mcp",
            ["Travel:McpOAuthScopes:0"] = "api://11111111-2222-4333-8444-555555555555/read",
            ["Travel:McpOAuthIssuers:0:Issuer"] = "https://issuer.test/tenant",
            ["Travel:McpOAuthIssuers:0:ScopeMappings:0:Scope"] = "api://11111111-2222-4333-8444-555555555555/read",
            ["Travel:McpOAuthIssuers:0:ScopeMappings:0:Grant"] = "read"
        });
        var options = builder.Configuration.GetSection(TravelOptions.SectionName).Get<TravelOptions>()!;
        var validator = new TravelOptionsValidator(builder.Environment, builder.Configuration);
        Assert.IsTrue(validator.Validate(null, options).Succeeded);
        Assert.AreEqual("read", options.McpOAuthIssuers[0].EffectiveScopeGrants()["api://11111111-2222-4333-8444-555555555555/read"]);
        options.McpOAuthIssuers[0].ScopeGrants["api://11111111-2222-4333-8444-555555555555/read"] = "write";
        Assert.IsTrue(validator.Validate(null, options).Failed);
        Assert.AreEqual(0, options.McpOAuthIssuers[0].EffectiveScopeGrants().Count);
    }

    private static void AssertOutput(JsonElement schema, Response response)
    {
        Assert.AreEqual(HttpStatusCode.OK, response.Status);
        Assert.AreEqual(JsonValueKind.Object, response.Structured.ValueKind);
        var required = schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()).ToArray();
        CollectionAssert.AreEquivalent(required, response.Structured.EnumerateObject().Select(value => value.Name).ToArray());
        foreach (var field in response.Structured.EnumerateObject())
            Assert.IsTrue(schema.GetProperty("properties").TryGetProperty(field.Name, out _), field.Name);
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
    public async Task Authentication_classifies_methods_before_transport_checks()
    {
        using var telemetry = new McpTelemetry();
        await using var host = await Host.Start();
        host.Gateway.Statements.Clear();
        var methods = new (string Method, string Operation)[]
        {
            ("initialize", "mcp.initialize"), ("tools/list", "mcp.tools.list"), ("tools/call", "mcp.tools.call"),
            ("ping", "mcp.ping"), ("notifications/initialized", "mcp.initialized"), ("notifications/cancelled", "mcp.cancelled"),
            ("notifications/SENTINEL-METHOD", "mcp.notification"), ("unsafe/SENTINEL\nMETHOD", "mcp.unknown")
        };
        foreach (var (method, operation) in methods)
        {
            using var response = await host.Send("POST", "/mcp", null, new
            {
                jsonrpc = "2.0", id = 7, method,
                @params = new { name = "travel.get_trip", arguments = new { tripId = "SENTINEL-TRIP" } }
            }, contentType: "text/plain", accept: "text/plain");
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, method);
            Assert.AreEqual("Bearer", response.Headers.WwwAuthenticate.ToString());
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(7, error.GetProperty("id").GetInt32());
            Assert.AreEqual(-32001, error.GetProperty("error").GetProperty("code").GetInt32());
            Assert.IsTrue(telemetry.Calls.Contains((operation, "unauthorized")), method);
            Assert.IsTrue(telemetry.Activities.Contains((operation, "unauthorized")), method);
        }
        using var missing = await host.Send("POST", "/mcp", null, new { jsonrpc = "2.0", id = 8 }, accept: "text/plain");
        Assert.AreEqual(HttpStatusCode.Unauthorized, missing.StatusCode);
        using var nonString = await host.Send("POST", "/mcp", null, new { jsonrpc = "2.0", id = 9, method = 42 }, contentType: "text/plain");
        Assert.AreEqual(HttpStatusCode.Unauthorized, nonString.StatusCode);
        Assert.AreEqual(3, telemetry.Calls.Count(value => value == ("mcp.unknown", "unauthorized")));
        Assert.AreEqual(3, telemetry.Activities.Count(value => value == ("mcp.unknown", "unauthorized")));
        Assert.AreEqual(methods.Length + 2, telemetry.Calls.Count);
        Assert.AreEqual(methods.Length + 2, telemetry.Activities.Count);
        var operations = methods.Select(value => value.Operation).Distinct().ToArray();
        Assert.AreEqual(operations.Length, telemetry.Calls.Select(value => value.Operation).Distinct().Count());
        Assert.AreEqual(operations.Length, telemetry.Activities.Select(value => value.Operation).Distinct().Count());
        Assert.IsTrue(telemetry.Calls.Concat(telemetry.Activities).All(value => value.Outcome == "unauthorized" && operations.Contains(value.Operation)));
        Assert.AreEqual(0, host.Gateway.Statements.Count);
    }

    [TestMethod]
    public async Task Discovery_records_fixed_outcomes_without_querying_data()
    {
        using var telemetry = new McpTelemetry();
        await using var enabled = await Host.Start(oauth: true);
        enabled.Gateway.Statements.Clear();
        using var configured = await enabled.Send("GET", "/api/mcp/.well-known/oauth-protected-resource", null);
        Assert.AreEqual(HttpStatusCode.OK, configured.StatusCode);
        Assert.AreEqual("https://travel.test/api/mcp", (await configured.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("resource").GetString());
        Assert.AreEqual(0, enabled.Gateway.Statements.Count);
        await using var disabled = await Host.Start();
        disabled.Gateway.Statements.Clear();
        using var unconfigured = await disabled.Send("GET", "/.well-known/oauth-protected-resource/api/mcp", null);
        Assert.AreEqual(HttpStatusCode.NotFound, unconfigured.StatusCode);
        Assert.AreEqual(0, disabled.Gateway.Statements.Count);
        CollectionAssert.AreEquivalent(new[] { ("mcp.discovery", "ok"), ("mcp.discovery", "not_found") }, telemetry.Calls.ToArray());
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
    public async Task Security_gate_wrong_trip_and_wrong_subject_denials_do_not_disclose_trip_data()
    {
        const string path = "/api/mcp";
        await using var host = await Host.Start(oauth: true, external: true, audience: "https://travel.test/api/mcp", jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other");
        var crossTrip = await host.User("Cross-trip editor", "editor", owner, owner.Trip);
        var membership = await host.Send("POST", $"/api/v1/trips/{other}/members", owner, new { userId = crossTrip.UserId, role = "editor" });
        Assert.AreEqual(HttpStatusCode.Accepted, membership.StatusCode);
        var invitation = (await membership.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var accepted = await host.Send("POST", "/api/v1/auth/accept-invite", crossTrip, new { token = invitation });
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
        var outsider = await host.User("Outsider", "viewer", owner, owner.Trip);
        var grant = await host.Grant(owner, owner.Trip, "write", subject: "owner-subject");
        var token = host.OAuth.Jwt("owner-subject", "travel:write", audience: host.Audience);
        var wrongSubject = host.OAuth.Jwt("unbound-subject", "travel:write", audience: host.Audience);
        await host.Grant(crossTrip, other, "write", subject: "other-subject");
        var otherSubject = host.OAuth.Jwt("other-subject", "travel:write", audience: host.Audience);
        var crossTripAccess = await host.Grant(crossTrip, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(crossTripAccess, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        var read = await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip }, path);
        Assert.AreEqual(HttpStatusCode.OK, read.Status);
        Assert.AreEqual(owner.Trip, read.Structured.GetProperty("tripId").GetString());
        Assert.AreEqual("Owner trip", read.Structured.GetProperty("title").GetString());
        var temporary = await host.Grant(owner, owner.Trip, "write", subject: "unbound-subject");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(wrongSubject, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        var unbinding = await host.Send("DELETE", $"/mcp/authorizations/{temporary.Id}/binding", owner);
        Assert.AreEqual(HttpStatusCode.OK, unbinding.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(temporary, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        foreach (var auth in new object[] { grant, token })
        {
            var wrongRead = await host.Tool(auth, "travel.get_trip", new { tripId = other }, path);
            AssertRpcError(wrongRead, HttpStatusCode.Forbidden, -32003, "The MCP authorization does not cover this trip.");
            var wrongWrite = await host.Tool(auth, "travel.update_trip",
                new { tripId = other, title = "Not allowed", revision = 1, idempotencyKey = "wrong-trip" }, path);
            AssertRpcError(wrongWrite, HttpStatusCode.Forbidden, -32003, "The MCP authorization does not cover this trip.");
            foreach (var response in new[] { wrongRead, wrongWrite })
            {
                Assert.IsFalse(response.Body.GetRawText().Contains(other, StringComparison.Ordinal));
                Assert.IsFalse(response.Body.GetRawText().Contains("Not allowed", StringComparison.Ordinal));
            }
        }
        var outsiderGrant = await host.Grant(outsider, owner.Trip, "read");
        var inaccessible = await host.Tool(outsiderGrant, "travel.get_trip", new { tripId = other }, path);
        var unknown = await host.Tool(outsiderGrant, "travel.get_trip", new { tripId = Guid.NewGuid().ToString() }, path);
        AssertRpcError(inaccessible, HttpStatusCode.NotFound, -32004, "The trip was not found.");
        Assert.AreEqual(inaccessible.Body.GetProperty("error").GetRawText(), unknown.Body.GetProperty("error").GetRawText());
        var unbound = await host.Tool(wrongSubject, "travel.get_trip", new { tripId = owner.Trip }, path);
        AssertRpcError(unbound, HttpStatusCode.Unauthorized, -32001, "A valid session or MCP authorization is required.");
        var unboundWrite = await host.Tool(wrongSubject, "travel.update_trip",
            new { tripId = owner.Trip, title = "Not allowed", revision = 1, idempotencyKey = "wrong-subject" }, path);
        AssertRpcError(unboundWrite, HttpStatusCode.Unauthorized, -32001, "A valid session or MCP authorization is required.");
        var neverBound = host.OAuth.Jwt("never-bound-subject", "travel:write", audience: host.Audience);
        AssertRpcError(await host.Tool(neverBound, "travel.get_trip", new { tripId = owner.Trip }, path),
            HttpStatusCode.Unauthorized, -32001, "A valid session or MCP authorization is required.");
        AssertRpcError(await host.Tool(otherSubject, "travel.get_trip", new { tripId = owner.Trip }, path),
            HttpStatusCode.Forbidden, -32003, "The MCP authorization does not cover this trip.");
        AssertRpcError(await host.Tool(otherSubject, "travel.update_trip",
            new { tripId = owner.Trip, title = "Not allowed", revision = 1, idempotencyKey = "wrong-trip-subject" }, path),
            HttpStatusCode.Forbidden, -32003, "The MCP authorization does not cover this trip.");
        var otherRead = await host.Tool(otherSubject, "travel.get_trip", new { tripId = other }, path);
        Assert.AreEqual(HttpStatusCode.OK, otherRead.Status);
        Assert.AreEqual(other, otherRead.Structured.GetProperty("tripId").GetString());
        foreach (var response in new[] { unbound, unboundWrite })
        {
            Assert.IsFalse(response.Body.GetRawText().Contains(wrongSubject, StringComparison.Ordinal));
            Assert.IsFalse(response.Body.GetRawText().Contains("unbound-subject", StringComparison.Ordinal));
            Assert.IsFalse(response.Body.GetRawText().Contains(owner.Trip, StringComparison.Ordinal));
        }
        var unchanged = await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip }, path);
        Assert.AreEqual("Owner trip", unchanged.Structured.GetProperty("title").GetString());
        Assert.AreEqual(1, unchanged.Structured.GetProperty("revision").GetInt32());
        var otherTrip = await host.Send("GET", $"/api/v1/trips/{other}", owner);
        Assert.AreEqual(HttpStatusCode.OK, otherTrip.StatusCode);
        Assert.AreEqual("other", (await otherTrip.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
        Assert.AreEqual(0, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_commands WHERE trip_id IN (?,?)", [owner.Trip, other], default)).First!.Value.Number("n"));
        Assert.AreEqual(0, host.Fake.Calls);
    }

    [TestMethod]
    public async Task Security_gate_viewer_cannot_write_even_with_static_or_external_write_grants()
    {
        const string path = "/api/mcp";
        await using var host = await Host.Start(oauth: true, external: true, audience: "https://travel.test/api/mcp", jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var grant = await host.Grant(viewer, owner.Trip, "write", subject: "viewer-subject");
        var token = host.OAuth.Jwt("viewer-subject", "travel:write", audience: host.Audience);
        foreach (var auth in new object[] { grant, token })
        {
            var read = await host.Tool(auth, "travel.get_trip", new { tripId = owner.Trip }, path);
            Assert.AreEqual(HttpStatusCode.OK, read.Status);
            Assert.AreEqual("viewer", read.Structured.GetProperty("role").GetString());
            var update = await host.Tool(auth, "travel.update_trip",
                new { tripId = owner.Trip, title = "Viewer mutation", revision = 1, idempotencyKey = "viewer-update" }, path);
            AssertRpcError(update, HttpStatusCode.Forbidden, -32003, "The trip role does not permit writes.");
            var approval = await host.Tool(auth, "travel.approve_action",
                new { tripId = owner.Trip, action = "booking", target = "hotel", idempotencyKey = "viewer-approval" }, path);
            AssertRpcError(approval, HttpStatusCode.Forbidden, -32003, "The trip role does not permit writes.");
            var external = await host.Tool(auth, "travel.external_action",
                new { tripId = owner.Trip, action = "booking", target = "hotel", approvalId = Guid.NewGuid().ToString(), idempotencyKey = "viewer-effect" }, path);
            AssertRpcError(external, HttpStatusCode.Forbidden, -32003, "The trip role does not permit writes.");
        }
        var unchanged = await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip }, path);
        Assert.AreEqual("Owner trip", unchanged.Structured.GetProperty("title").GetString());
        Assert.AreEqual(1, unchanged.Structured.GetProperty("revision").GetInt32());
        Assert.AreEqual(0, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_commands WHERE trip_id=?", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(0, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_approvals WHERE trip_id=?", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(0, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_effects WHERE trip_id=?", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(0, host.Fake.Calls);
    }

    [TestMethod]
    public async Task Security_gate_grant_revocation_denies_the_next_protected_request_for_static_and_external_tokens()
    {
        const string path = "/api/mcp";
        await using var host = await Host.Start(oauth: true, external: true, audience: "https://travel.test/api/mcp", jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "write", subject: "owner-subject");
        var token = host.OAuth.Jwt("owner-subject", "travel:write", audience: host.Audience);
        var args = new { tripId = owner.Trip, title = "Revoked mutation", revision = 1, idempotencyKey = "revoked-write" };
        var binding = $"/mcp/authorizations/{grant.Id}/binding";
        var independent = await host.Grant(owner, owner.Trip, "write");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(grant, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", binding, owner)).StatusCode);
        AssertRpcError(await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip }, path),
            HttpStatusCode.Unauthorized, -32001, "A valid session or MCP authorization is required.");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(grant, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        var rebound = await host.Send("PUT", binding, owner, new { issuer = "https://issuer.test/tenant", subject = "owner-subject", proof = token });
        Assert.AreEqual(HttpStatusCode.OK, rebound.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", binding, owner)).StatusCode);
        AssertRpcError(await host.Tool(token, "travel.update_trip", args, path),
            HttpStatusCode.Unauthorized, -32001, "A valid session or MCP authorization is required.");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(grant, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PUT", binding, owner,
            new { issuer = "https://issuer.test/tenant", subject = "owner-subject", proof = token })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/mcp/authorizations/{grant.Id}", owner)).StatusCode);
        foreach (var auth in new object[] { grant, token })
        {
            AssertRpcError(await host.Tool(auth, "travel.get_trip", new { tripId = owner.Trip }, path),
                HttpStatusCode.Unauthorized, -32001, "A valid session or MCP authorization is required.");
            AssertRpcError(await host.Tool(auth, "travel.update_trip", args, path),
                HttpStatusCode.Unauthorized, -32001, "A valid session or MCP authorization is required.");
        }
        var trip = await host.Send("GET", $"/api/v1/trips/{owner.Trip}", owner);
        Assert.AreEqual(HttpStatusCode.OK, trip.StatusCode);
        var unchanged = await trip.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("Owner trip", unchanged.GetProperty("title").GetString());
        Assert.AreEqual(1, unchanged.GetProperty("revision").GetInt32());
        Assert.AreEqual(0, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_commands WHERE trip_id=?", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(0, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='trip.edit'", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(independent, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        var fresh = await host.Grant(owner, owner.Trip, "write");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(fresh, "travel.get_trip", new { tripId = owner.Trip }, path)).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(fresh, "travel.update_trip", args, path)).Status);
    }

    [TestMethod]
    public async Task Security_gate_idempotency_keys_are_isolated_by_actor_and_trip()
    {
        const string path = "/api/mcp";
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other");
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var ownerGrant = await host.Grant(owner, owner.Trip, "write");
        var editorGrant = await host.Grant(editor, owner.Trip, "write");
        var otherGrant = await host.Grant(owner, other, "write");
        const string key = "shared";
        var ownerArgs = new { tripId = owner.Trip, title = "Owner edit", revision = 1, idempotencyKey = key };
        var editorArgs = new { tripId = owner.Trip, title = "Editor edit", revision = 2, idempotencyKey = key };
        var otherArgs = new { tripId = other, title = "Other edit", revision = 1, idempotencyKey = key };
        var ownerEdit = await host.Tool(ownerGrant, "travel.update_trip", ownerArgs, path);
        Assert.AreEqual(HttpStatusCode.OK, ownerEdit.Status);
        Assert.AreEqual(2, ownerEdit.Structured.GetProperty("revision").GetInt32());
        var editorEdit = await host.Tool(editorGrant, "travel.update_trip", editorArgs, path);
        Assert.AreEqual(HttpStatusCode.OK, editorEdit.Status);
        Assert.AreEqual("Editor edit", editorEdit.Structured.GetProperty("title").GetString());
        Assert.AreEqual(3, editorEdit.Structured.GetProperty("revision").GetInt32());
        var otherEdit = await host.Tool(otherGrant, "travel.update_trip", otherArgs, path);
        Assert.AreEqual(HttpStatusCode.OK, otherEdit.Status);
        Assert.AreEqual("Other edit", otherEdit.Structured.GetProperty("title").GetString());
        Assert.AreEqual(other, otherEdit.Structured.GetProperty("tripId").GetString());
        Assert.AreEqual(2, otherEdit.Structured.GetProperty("revision").GetInt32());
        var ownerReplay = await host.Tool(ownerGrant, "travel.update_trip", ownerArgs, path);
        var editorReplay = await host.Tool(editorGrant, "travel.update_trip", editorArgs, path);
        var otherReplay = await host.Tool(otherGrant, "travel.update_trip", otherArgs, path);
        Assert.AreEqual(HttpStatusCode.OK, ownerReplay.Status);
        Assert.AreEqual(HttpStatusCode.OK, editorReplay.Status);
        Assert.AreEqual(HttpStatusCode.OK, otherReplay.Status);
        Assert.AreEqual(ownerEdit.Structured.GetRawText(), ownerReplay.Structured.GetRawText());
        Assert.AreEqual(editorEdit.Structured.GetRawText(), editorReplay.Structured.GetRawText());
        Assert.AreEqual(otherEdit.Structured.GetRawText(), otherReplay.Structured.GetRawText());
        Assert.AreEqual(2, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_commands WHERE trip_id=? AND request_key=?", [owner.Trip, key], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_commands WHERE trip_id=? AND request_key=?", [other, key], default)).First!.Value.Number("n"));
        Assert.AreEqual(2, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='trip.edit'", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='trip.edit'", [other], default)).First!.Value.Number("n"));
        Assert.AreEqual(0, host.Fake.Calls);
    }

    [TestMethod]
    public async Task Security_gate_replay_preserves_results_and_never_duplicates_writes_or_effects()
    {
        const string path = "/api/mcp";
        await using var host = await Host.Start(oauth: true, external: true, audience: "https://travel.test/api/mcp", jwks: "https://issuer.test/keys");
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "write", subject: "owner-subject");
        var token = host.OAuth.Jwt("owner-subject", "travel:write", audience: host.Audience);
        var edit = new { tripId = owner.Trip, title = "Replayed title", revision = 1, idempotencyKey = "edit" };
        var first = await host.Tool(token, "travel.update_trip", edit, path);
        Assert.AreEqual(HttpStatusCode.OK, first.Status);
        Assert.AreEqual(2, first.Structured.GetProperty("revision").GetInt32());
        var replay = await host.Tool(grant, "travel.update_trip", edit, path);
        Assert.AreEqual(HttpStatusCode.OK, replay.Status);
        Assert.AreEqual(first.Structured.GetRawText(), replay.Structured.GetRawText());
        AssertRpcError(await host.Tool(token, "travel.update_trip",
            new { tripId = owner.Trip, title = "Different", revision = 1, idempotencyKey = "edit" }, path),
            HttpStatusCode.Conflict, -32009, "The idempotency key was used for a different request.");
        AssertRpcError(await host.Tool(grant, "travel.update_trip",
            new { tripId = owner.Trip, title = "Stale", revision = 1, idempotencyKey = "stale" }, path),
            HttpStatusCode.Conflict, -32009, "The operation conflicts with the current state.");
        var approvalArgs = new { tripId = owner.Trip, action = "booking", target = "hotel", idempotencyKey = "approval" };
        var approval = await host.Tool(token, "travel.approve_action", approvalArgs, path);
        Assert.AreEqual(HttpStatusCode.OK, approval.Status);
        var approvalId = approval.Structured.GetProperty("approvalId").GetString();
        var approvalReplay = await host.Tool(grant, "travel.approve_action", approvalArgs, path);
        Assert.AreEqual(HttpStatusCode.OK, approvalReplay.Status);
        Assert.AreEqual(owner.Trip, approvalReplay.Structured.GetProperty("tripId").GetString());
        Assert.AreEqual(approvalId, approvalReplay.Structured.GetProperty("approvalId").GetString());
        Assert.AreEqual(approval.Structured.GetRawText(), approvalReplay.Structured.GetRawText());
        var args = new { tripId = owner.Trip, action = "booking", target = "hotel", approvalId, idempotencyKey = "effect" };
        host.Fake.FailOnce = true;
        AssertRpcError(await host.Tool(token, "travel.external_action", args, path),
            HttpStatusCode.ServiceUnavailable, -32000, "The simulated action is durable; retry the same idempotency key.");
        var retry = await host.Tool(grant, "travel.external_action", args, path);
        Assert.AreEqual(HttpStatusCode.OK, retry.Status);
        Assert.IsTrue(retry.Structured.GetProperty("simulated").GetBoolean());
        var effectId = retry.Structured.GetProperty("effectId").GetString();
        var retryAgain = await host.Tool(token, "travel.external_action", args, path);
        Assert.AreEqual(HttpStatusCode.OK, retryAgain.Status);
        Assert.AreEqual(effectId, retryAgain.Structured.GetProperty("effectId").GetString());
        Assert.AreEqual(retry.Structured.GetRawText(), retryAgain.Structured.GetRawText());
        AssertRpcError(await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel", approvalId, idempotencyKey = "other-effect" }, path),
            HttpStatusCode.Forbidden, -32003, "An unconsumed exact approval from this actor is required.");
        var state = await host.Tool(token, "travel.get_trip", new { tripId = owner.Trip }, path);
        Assert.AreEqual("Replayed title", state.Structured.GetProperty("title").GetString());
        Assert.AreEqual(2, state.Structured.GetProperty("revision").GetInt32());
        Assert.AreEqual(3, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_commands WHERE trip_id=?", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_approvals WHERE trip_id=? AND consumed_at IS NOT NULL", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_effects WHERE trip_id=?", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='trip.edit'", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='mcp.external_action'", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, host.Fake.Calls);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/mcp/authorizations/{grant.Id}", owner)).StatusCode);
        foreach (var auth in new object[] { grant, token })
            AssertRpcError(await host.Tool(auth, "travel.external_action", args, path),
                HttpStatusCode.Unauthorized, -32001, "A valid session or MCP authorization is required.");
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM mcp_effects WHERE trip_id=?", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='mcp.external_action'", [owner.Trip], default)).First!.Value.Number("n"));
        Assert.AreEqual(1, host.Fake.Calls);
    }

    private static void AssertRpcError(Response response, HttpStatusCode status, int code, string message)
    {
        Assert.AreEqual(status, response.Status);
        Assert.AreEqual("2.0", response.Body.GetProperty("jsonrpc").GetString());
        Assert.AreEqual(1, response.Body.GetProperty("id").GetInt32());
        Assert.AreEqual(code, response.Body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.AreEqual(message, response.Body.GetProperty("error").GetProperty("message").GetString());
        Assert.IsFalse(response.Body.TryGetProperty("result", out _));
    }

    [TestMethod]
    public async Task Release_cookie_and_bearer_must_belong_to_the_same_session()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var viewer = await host.User("Synthetic viewer", "viewer", owner, owner.Trip);
        var ownerGrant = await host.Grant(owner, owner.Trip, "read");
        var viewerGrant = await host.Grant(viewer, owner.Trip, "read");
        var list = new { jsonrpc = "2.0", id = 1, method = "tools/list" };
        var denied = await host.Send("POST", "/api/mcp", viewer, list, authorization: $"Bearer {ownerGrant.Token}");
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        var allowed = await host.Send("POST", "/api/mcp", viewer, list, authorization: $"Bearer {viewerGrant.Token}");
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(viewerGrant, "travel.get_trip", new { tripId = owner.Trip })).Status);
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
    [DataRow(false)]
    [DataRow(true)]
    public async Task External_actions_need_exact_live_approval_and_retries_do_not_repeat_effect_or_audit(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var grant = await host.Grant(owner, owner.Trip, "write");
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var editorGrant = await host.Grant(editor, owner.Trip, "write");
        var args = new { tripId = owner.Trip, action = "booking", target = "hotel-A", approvalId = Guid.NewGuid().ToString(), idempotencyKey = "effect" };
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action", args)).Status);
        Assert.AreEqual(0, host.Fake.Calls);
        Assert.AreEqual(0, await host.Count("commands", owner.Trip, "travel.external_action"));
        Assert.AreEqual(0, await host.Count("effects", owner.Trip));
        Assert.AreEqual(0, await host.Count("audits", owner.Trip));
        var approval = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "booking", target = "hotel-B", idempotencyKey = "approve" });
        var id = approval.Structured.GetProperty("approvalId").GetString()!;
        Assert.AreEqual(1, await host.Count("pending-approvals", owner.Trip));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-A", approvalId = id, idempotencyKey = "effect" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "payment", target = "hotel-B", approvalId = id, idempotencyKey = "effect" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(editorGrant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-B", approvalId = id, idempotencyKey = "effect" })).Status);
        Assert.AreEqual(0, host.Fake.Calls);
        Assert.AreEqual(0, await host.Count("commands", owner.Trip, "travel.external_action"));
        Assert.AreEqual(0, await host.Count("effects", owner.Trip));
        Assert.AreEqual(0, await host.Count("audits", owner.Trip));
        Assert.AreEqual(0, await host.Count("consumed-approvals", owner.Trip));
        Assert.AreEqual(1, await host.Count("pending-approvals", owner.Trip));
        host.Fake.FailOnce = true;
        var exact = new { tripId = owner.Trip, action = "booking", target = "hotel-B", approvalId = id, idempotencyKey = "effect" };
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await host.Tool(grant, "travel.external_action", exact)).Status);
        var timedOutEffect = host.Fake.Effects.Single();
        Assert.AreEqual(1, await host.Count("commands", owner.Trip, "travel.external_action"));
        Assert.AreEqual(1, await host.Count("effects", owner.Trip));
        Assert.AreEqual(1, await host.Count("audits", owner.Trip));
        Assert.AreEqual(1, await host.Count("consumed-approvals", owner.Trip));
        Assert.AreEqual(0, await host.Count("pending-approvals", owner.Trip));
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-C", approvalId = id, idempotencyKey = "effect" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-B", approvalId = id, idempotencyKey = "after-timeout" })).Status);
        Assert.AreEqual(1, host.Fake.Calls);
        Assert.AreEqual(1, await host.Count("commands", owner.Trip, "travel.external_action"));
        Assert.AreEqual(1, await host.Count("effects", owner.Trip));
        Assert.AreEqual(1, await host.Count("audits", owner.Trip));
        Assert.AreEqual(1, await host.Count("consumed-approvals", owner.Trip));
        Assert.AreEqual(0, await host.Count("pending-approvals", owner.Trip));
        var retried = await host.Tool(grant, "travel.external_action", exact);
        Assert.AreEqual(HttpStatusCode.OK, retried.Status);
        Assert.IsTrue(retried.Structured.GetProperty("simulated").GetBoolean());
        Assert.AreEqual(timedOutEffect.Effect, retried.Structured.GetProperty("effectId").GetString());
        Assert.AreEqual((owner.Trip, "booking", "hotel-B", timedOutEffect.Effect), timedOutEffect);
        Assert.AreEqual(1, host.Fake.Calls);
        var replay = await host.Tool(grant, "travel.external_action", exact);
        Assert.AreEqual(HttpStatusCode.OK, replay.Status);
        Assert.AreEqual(retried.Structured.GetRawText(), replay.Structured.GetRawText());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-B", approvalId = id, idempotencyKey = "new-key" })).Status);
        Assert.AreEqual(1, host.Fake.Calls);
        Assert.AreEqual(1, await host.Count("commands", owner.Trip, "travel.external_action"));
        Assert.AreEqual(1, await host.Count("effects", owner.Trip));
        Assert.AreEqual(1, await host.Count("audits", owner.Trip));
        var expired = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "payment", target = "hotel-C", idempotencyKey = "expires" });
        host.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "payment", target = "hotel-C", approvalId = expired.Structured.GetProperty("approvalId").GetString(), idempotencyKey = "expired-effect" })).Status);
        Assert.AreEqual(1, host.Fake.Calls);
        Assert.AreEqual(1, await host.Count("commands", owner.Trip, "travel.external_action"));
        Assert.AreEqual(1, await host.Count("effects", owner.Trip));
        Assert.AreEqual(1, await host.Count("audits", owner.Trip));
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
    [DataRow(false)]
    [DataRow(true)]
    public async Task Consequential_denials_make_no_mutation_and_only_one_exact_action_can_win(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var otherTrip = await host.Create(owner, "other");
        var grant = await host.Grant(owner, owner.Trip, "write");
        var otherGrant = await host.Grant(owner, otherTrip, "write");
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var editorGrant = await host.Grant(editor, owner.Trip, "write");
        var approval = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "booking", target = "hotel-A", idempotencyKey = "pending" });
        Assert.AreEqual(HttpStatusCode.OK, approval.Status);
        var id = approval.Structured.GetProperty("approvalId").GetString()!;
        var attempts = new (object Auth, object Args, HttpStatusCode Status)[]
        {
            (grant, new { tripId = owner.Trip, action = "booking", target = "hotel-A", idempotencyKey = "missing" }, HttpStatusCode.BadRequest),
            (grant, new { tripId = owner.Trip, action = "booking", target = "hotel-A", approvalId = Guid.NewGuid().ToString(), idempotencyKey = "unknown" }, HttpStatusCode.Forbidden),
            (grant, new { tripId = owner.Trip, action = "booking", target = "hotel-B", approvalId = id, idempotencyKey = "wrong-target" }, HttpStatusCode.Forbidden),
            (grant, new { tripId = owner.Trip, action = "payment", target = "hotel-A", approvalId = id, idempotencyKey = "wrong-action" }, HttpStatusCode.Forbidden),
            (otherGrant, new { tripId = otherTrip, action = "booking", target = "hotel-A", approvalId = id, idempotencyKey = "wrong-trip" }, HttpStatusCode.Forbidden),
            (editorGrant, new { tripId = owner.Trip, action = "booking", target = "hotel-A", approvalId = id, idempotencyKey = "wrong-actor" }, HttpStatusCode.Forbidden)
        };
        foreach (var (auth, args, status) in attempts)
            Assert.AreEqual(status, (await host.Tool(auth, "travel.external_action", args)).Status);
        Assert.AreEqual(0, host.Fake.Calls);
        Assert.AreEqual(0, await host.Count("commands", owner.Trip, "travel.external_action"));
        Assert.AreEqual(0, await host.Count("commands", otherTrip, "travel.external_action"));
        Assert.AreEqual(0, await host.Count("effects", owner.Trip));
        Assert.AreEqual(0, await host.Count("audits", owner.Trip));
        Assert.AreEqual(1, (await host.Tool(grant, "travel.get_trip", new { tripId = owner.Trip })).Structured.GetProperty("revision").GetInt32());

        host.Cosmos?.HoldApprovalReads(id, 4);
        var race = await Task.WhenAll(Enumerable.Range(0, 4).Select(index => host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-A", approvalId = id, idempotencyKey = "race-" + index })));
        Assert.AreEqual(1, race.Count(result => result.Status == HttpStatusCode.OK));
        Assert.AreEqual(3, race.Count(result => result.Status == HttpStatusCode.Forbidden));
        if (host.Cosmos is not null) Assert.IsTrue(host.Cosmos.ApprovalReadsOverlapped);
        var winner = race.Single(result => result.Status == HttpStatusCode.OK);
        var winningKey = "race-" + Array.FindIndex(race, result => result.Status == HttpStatusCode.OK);
        var effect = winner.Structured.GetProperty("effectId").GetString();
        Assert.AreEqual(1, host.Fake.Calls);
        Assert.AreEqual((owner.Trip, "booking", "hotel-A", effect), host.Fake.Effects.Single());
        Assert.IsTrue(winner.Structured.GetProperty("simulated").GetBoolean());
        var replay = await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-A", approvalId = id, idempotencyKey = winningKey });
        Assert.AreEqual(HttpStatusCode.OK, replay.Status);
        Assert.AreEqual(effect, replay.Structured.GetProperty("effectId").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-B", approvalId = id, idempotencyKey = winningKey })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel-A", approvalId = id, idempotencyKey = "reuse" })).Status);
        Assert.AreEqual(1, host.Fake.Calls);
        Assert.AreEqual(1, await host.Count("commands", owner.Trip, "travel.external_action"));
        Assert.AreEqual(1, await host.Count("effects", owner.Trip));
        Assert.AreEqual(1, await host.Count("audits", owner.Trip));

        var rejected = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "seat_change", target = "seat-B", idempotencyKey = "reject-pending" });
        var rejectedId = rejected.Structured.GetProperty("approvalId").GetString()!;
        var rejection = await host.Tool(grant, "travel.approve_action", new { tripId = owner.Trip, action = "seat_change", target = "seat-B",
            decision = "reject", approvalId = rejectedId, idempotencyKey = "reject" });
        Assert.AreEqual(HttpStatusCode.OK, rejection.Status);
        foreach (var invalid in new[] { rejectedId, rejection.Structured.GetProperty("approvalId").GetString()! })
            Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(grant, "travel.external_action",
                new { tripId = owner.Trip, action = "seat_change", target = "seat-B", approvalId = invalid, idempotencyKey = "rejected-" + invalid })).Status);
        Assert.AreEqual(1, host.Fake.Calls);
        Assert.AreEqual(1, await host.Count("commands", owner.Trip, "travel.external_action"));
        Assert.AreEqual(1, await host.Count("effects", owner.Trip));
        Assert.AreEqual(1, await host.Count("audits", owner.Trip));
    }

    [TestMethod]
    public async Task Suggestion_query_uses_the_trip_index_before_limiting_results()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        foreach (var prompt in new string?[] { null, "optional" })
        {
            var plan = await host.Gateway.Query("EXPLAIN QUERY PLAN " + McpSqlText("Suggestions"), [owner.Trip, null, prompt], default);
            Assert.IsTrue(plan.Rows.Any(row => row.Text("detail").Contains("SEARCH i USING INDEX itinerary_by_trip_order (trip_id=?)", StringComparison.Ordinal)),
                string.Join(Environment.NewLine, plan.Rows.Select(row => row.Text("detail"))));
            Assert.IsFalse(plan.Rows.Any(row => row.Text("detail").Contains("TEMP B-TREE", StringComparison.Ordinal)));
        }
        var page = await host.Gateway.Query("EXPLAIN QUERY PLAN " + McpSqlText("SuggestionPage"), [owner.Trip, "optional", "optional", 1, "entry"], default);
        Assert.IsTrue(page.Rows.Any(row => row.Text("detail").Contains("SEARCH i USING INDEX itinerary_by_trip_order (trip_id=? AND (position,key)>(?,?))", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, page.Rows.Select(row => row.Text("detail"))));
        Assert.IsFalse(page.Rows.Any(row => row.Text("detail").Contains("TEMP B-TREE", StringComparison.Ordinal)));
        var snapshot = await host.Gateway.Query("EXPLAIN QUERY PLAN " + McpSqlText("SuggestionsSnapshot"), [owner.Trip, null, null], default);
        Assert.IsTrue(snapshot.Rows.Any(row => row.Text("detail").Contains("SEARCH i USING INDEX itinerary_by_trip_order (trip_id=?)", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, snapshot.Rows.Select(row => row.Text("detail"))));
        Assert.IsFalse(snapshot.Rows.Any(row => row.Text("detail").Contains("TEMP B-TREE", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_single_page_avoids_redundant_version_reads(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        var result = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip });
        Assert.AreEqual(HttpStatusCode.OK, result.Status);
        Assert.AreEqual("unverified", result.Structured.GetProperty("status").GetString());
        if (cosmos)
        {
            Assert.AreEqual(1, host.Cosmos!.EtagReads);
            Assert.AreEqual(1, host.Cosmos.CalendarPageListReads);
        }
        else
        {
            Assert.AreEqual(1, host.Gateway.Statements.Count(sql => sql == McpSqlText("SuggestionsSnapshot")));
            Assert.AreEqual(0, host.Gateway.Statements.Count(sql => sql == McpSqlText("SuggestionVersion")));
        }
    }

    [TestMethod]
    public async Task Cosmos_suggestion_retries_calendar_page_changes_without_reloading_packed_documents()
    {
        await using var host = await Host.Start(cosmos: true);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        var store = host.Cosmos!;
        var calendar = new CosmosItem(CosmosId("import-calendar", owner.Trip), "import-calendar", owner.Trip,
            JsonSerializer.SerializeToElement(new { sources = new[] { new { id = "source", key = "icalendar", reference = "tripit-calendar",
                type = "TripItCalendar", status = "suggested", checked_at = "2026-12-21T00:00:00Z" } } }));
        var page = new CosmosItem(CosmosId("import-calendar-page", owner.Trip, "0", "0"), "import-calendar-page", owner.Trip,
            JsonSerializer.SerializeToElement(new { shard = "0", page = 0, records = new Dictionary<string, object?>
            {
                ["calendar-entry"] = new { entry = new { id = "entry", key = "calendar-entry", title = "Initial calendar activity", position = 0,
                    source_id = "source", source_reference = "tripit-calendar" } }
            } }));
        Assert.IsTrue(await store.Commit([new(calendar), new(page)], default));
        var version = (await new CosmosGateway(store).Query(McpSqlText("SuggestionVersion"), [owner.Trip], default)).First!.Value.Text("version");
        Assert.AreEqual(0, store.CalendarPageListReads);
        var changes = 0;
        host.AfterSuggestionPage = async () =>
        {
            if (Interlocked.CompareExchange(ref changes, 1, 0) != 0) return;
            var current = store.Snapshot().Single(item => item.Id == page.Id);
            var data = JsonNode.Parse(current.Data.GetRawText())!;
            data["records"]!["calendar-entry"]!["entry"]!["title"] = "Updated calendar activity";
            Assert.IsTrue(await store.Commit([new(current with { Data = JsonSerializer.SerializeToElement(data) })], default));
        };
        var result = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "icalendar" });
        Assert.AreEqual(HttpStatusCode.OK, result.Status);
        var suggestions = result.Structured.GetProperty("suggestions");
        Assert.AreEqual(1, suggestions.GetArrayLength());
        Assert.AreEqual("Updated calendar activity", suggestions[0].GetProperty("title").GetString());
        Assert.AreEqual("suggested", suggestions[0].GetProperty("sourceStatus").GetString());
        Assert.AreEqual(1, changes);
        Assert.AreEqual(2, store.CalendarPageListReads);
        Assert.AreEqual(3, store.EtagReads);
        Assert.AreNotEqual(version, (await new CosmosGateway(store).Query(McpSqlText("SuggestionVersion"), [owner.Trip], default)).First!.Value.Text("version"));
        Assert.AreEqual(2, store.CalendarPageListReads);
        Assert.AreEqual(4, store.EtagReads);
    }

    [TestMethod]
    public async Task Cosmos_suggestion_version_tracks_legacy_calendar_and_new_pages_but_not_other_trips()
    {
        await using var host = await Host.Start(cosmos: true);
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other");
        var store = host.Cosmos!;
        var data = new CosmosGateway(store);
        async Task<string> Version() => (await data.Query(McpSqlText("SuggestionVersion"), [owner.Trip], default)).First!.Value.Text("version");
        var initial = await Version();
        var legacy = new CosmosItem(CosmosId("import-records", owner.Trip), "import-records", owner.Trip,
            JsonSerializer.SerializeToElement(new { records = new { } }));
        Assert.IsTrue(await store.Commit([new(legacy)], default));
        var withLegacy = await Version();
        Assert.AreNotEqual(initial, withLegacy);
        var unrelated = new CosmosItem(CosmosId("import-calendar-page", other, "0", "0"), "import-calendar-page", other,
            JsonSerializer.SerializeToElement(new { shard = "0", page = 0, records = new { } }));
        Assert.IsTrue(await store.Commit([new(unrelated)], default));
        Assert.AreEqual(withLegacy, await Version());
        var page = new CosmosItem(CosmosId("import-calendar-page", owner.Trip, "0", "0"), "import-calendar-page", owner.Trip,
            JsonSerializer.SerializeToElement(new { shard = "0", page = 0, records = new { } }));
        Assert.IsTrue(await store.Commit([new(page)], default));
        var withPage = await Version();
        Assert.AreNotEqual(withLegacy, withPage);
        var calendar = store.Snapshot().SingleOrDefault(item => item.Id == CosmosId("import-calendar", owner.Trip));
        if (calendar is null) calendar = new(CosmosId("import-calendar", owner.Trip), "import-calendar", owner.Trip,
            JsonSerializer.SerializeToElement(new { sources = Array.Empty<object>() }));
        else calendar = calendar with { Data = JsonSerializer.SerializeToElement(new { sources = Array.Empty<object>(), changed = true }) };
        Assert.IsTrue(await store.Commit([new(calendar)], default));
        Assert.AreNotEqual(withPage, await Version());
        Assert.AreEqual(0, store.CalendarPageListReads);
        Assert.AreEqual(5, store.EtagReads);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestions_preserve_provenance_freshness_and_viewer_denial_without_booking(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var read = await host.Grant(owner, owner.Trip, "read");
        var viewerGrant = await host.Grant(viewer, owner.Trip, "write");
        var empty = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip });
        Assert.AreEqual(HttpStatusCode.OK, empty.Status);
        Assert.AreEqual("unverified", empty.Structured.GetProperty("status").GetString());
        Assert.AreEqual(0, empty.Structured.GetProperty("suggestions").GetArrayLength());
        Assert.IsFalse(empty.Structured.GetProperty("confirmed").GetBoolean());
        Assert.AreEqual(HttpStatusCode.Created, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);

        var all = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip });
        Assert.AreEqual(HttpStatusCode.OK, all.Status);
        Assert.AreEqual("suggested", all.Structured.GetProperty("status").GetString());
        Assert.IsFalse(all.Structured.GetProperty("confirmed").GetBoolean());
        var items = all.Structured.GetProperty("suggestions").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(new[] { "Synthetic optional activity", "Synthetic unverified planning" }, items.Select(item => item.GetProperty("title").GetString()).ToArray());
        foreach (var item in items)
        {
            Assert.AreEqual("suggested", item.GetProperty("status").GetString());
            Assert.IsFalse(item.GetProperty("confirmed").GetBoolean());
            Assert.IsFalse(string.IsNullOrWhiteSpace(item.GetProperty("sourceId").GetString()));
            Assert.IsFalse(string.IsNullOrWhiteSpace(item.GetProperty("sourceReference").GetString()));
            Assert.AreEqual("2026-12-21T00:00:00Z", item.GetProperty("sourceCheckedAt").GetString());
        }
        Assert.AreEqual("suggested", items[0].GetProperty("sourceStatus").GetString());
        Assert.AreEqual("unverified", items[1].GetProperty("sourceStatus").GetString());

        var reservations = await host.Send("GET", $"/api/v1/trips/{owner.Trip}/reservations", owner);
        Assert.AreEqual(HttpStatusCode.OK, reservations.StatusCode);
        var bookings = (await reservations.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reservations");
        Assert.IsTrue(bookings.EnumerateArray().Any(item => item.GetProperty("status").GetString() == "confirmed"));
        var filtered = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "optional", prompt = "  OPTIONAL  " });
        Assert.AreEqual(1, filtered.Structured.GetProperty("suggestions").GetArrayLength());
        var wrongPrompt = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, prompt = "not present" });
        Assert.AreEqual("unverified", wrongPrompt.Structured.GetProperty("status").GetString());
        Assert.AreEqual(0, wrongPrompt.Structured.GetProperty("suggestions").GetArrayLength());
        var wrongSource = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "missing" });
        Assert.AreEqual("unverified", wrongSource.Structured.GetProperty("status").GetString());
        Assert.AreEqual(0, wrongSource.Structured.GetProperty("suggestions").GetArrayLength());
        var wrongSourcePrompt = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "research", prompt = "optional" });
        Assert.AreEqual(0, wrongSourcePrompt.Structured.GetProperty("suggestions").GetArrayLength());

        var freshness = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/freshness/optional", owner, new { stale = true, maxAgeSeconds = 60 });
        Assert.AreEqual(HttpStatusCode.OK, freshness.StatusCode);
        var stale = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "optional" });
        var staleItem = stale.Structured.GetProperty("suggestions")[0];
        Assert.AreEqual("stale", staleItem.GetProperty("sourceStatus").GetString());
        Assert.IsFalse(staleItem.GetProperty("confirmed").GetBoolean());
        Assert.AreEqual("2026-12-21T00:00:00Z", staleItem.GetProperty("sourceCheckedAt").GetString());
        var verified = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/freshness/optional", owner,
            new { checkedAt = "2026-12-21T12:00:00Z", stale = false });
        Assert.AreEqual(HttpStatusCode.OK, verified.StatusCode);
        var refreshed = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "optional" });
        Assert.AreEqual(TripImport.ToUtc("2026-12-21T12:00:00Z"),
            TripImport.ToUtc(refreshed.Structured.GetProperty("suggestions")[0].GetProperty("sourceCheckedAt").GetString()!));

        Assert.AreEqual(HttpStatusCode.OK, (await host.Tool(viewerGrant, "travel.suggest_itinerary", new { tripId = owner.Trip })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(viewerGrant, "travel.approve_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel", idempotencyKey = "viewer-approval" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(viewerGrant, "travel.update_trip",
            new { tripId = owner.Trip, title = "No", revision = 1, idempotencyKey = "viewer-write" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(read, "travel.update_trip",
            new { tripId = owner.Trip, title = "No", revision = 1, idempotencyKey = "read-write" })).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Tool(read, "travel.external_action",
            new { tripId = owner.Trip, action = "booking", target = "hotel", approvalId = Guid.NewGuid().ToString(), idempotencyKey = "read-booking" })).Status);

        await host.ChangeItineraryReference(owner.Trip, "optional", "");
        await host.ChangeItineraryReference(owner.Trip, "research", "wrong-reference");
        var broken = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip });
        Assert.AreEqual("unverified", broken.Structured.GetProperty("status").GetString());
        Assert.AreEqual(0, broken.Structured.GetProperty("suggestions").GetArrayLength());
        Assert.AreEqual(0, host.Fake.Calls);
        Assert.AreEqual(0, await host.Count("effects", owner.Trip));
        Assert.AreEqual(0, await host.Count("audits", owner.Trip));
        Assert.AreEqual(1, (await host.Tool(read, "travel.get_trip", new { tripId = owner.Trip })).Structured.GetProperty("revision").GetInt32());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_prompt_filters_before_the_twenty_item_limit(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        var settings = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { startDate = "2027-04-01", endDate = "2027-04-30", revision = 1 });
        Assert.AreEqual(HttpStatusCode.OK, settings.StatusCode);
        IWorkerGateway data = host.Cosmos is null ? host.Gateway : new CosmosGateway(host.Cosmos);
        await new TripTemplateItinerary(data).CopyAsync(owner.Trip, Enumerable.Range(1, 21)
            .Select(index => new TemplateEntry(index == 21 ? "Éclair plan" : $"Plan {index}", index - 1, index)).ToArray(), default);
        var all = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip });
        Assert.AreEqual(20, all.Structured.GetProperty("suggestions").GetArrayLength());
        var filtered = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "template", prompt = "éCLAIR" });
        var suggestions = filtered.Structured.GetProperty("suggestions");
        Assert.AreEqual(1, suggestions.GetArrayLength());
        Assert.AreEqual("Éclair plan", suggestions[0].GetProperty("title").GetString());
        Assert.AreEqual("template", suggestions[0].GetProperty("sourceReference").GetString());
        Assert.AreEqual("suggested", suggestions[0].GetProperty("sourceStatus").GetString());
        Assert.AreEqual(JsonValueKind.Null, suggestions[0].GetProperty("sourceCheckedAt").ValueKind);
        Assert.IsFalse(suggestions[0].GetProperty("confirmed").GetBoolean());
        Assert.AreEqual(0, host.Fake.Calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_prompt_paging_stops_after_twenty_matches(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { startDate = "2027-04-01", endDate = "2027-06-30", revision = 1 })).StatusCode);
        IWorkerGateway data = host.Cosmos is null ? host.Gateway : new CosmosGateway(host.Cosmos);
        await new TripTemplateItinerary(data).CopyAsync(owner.Trip, Enumerable.Range(1, 70)
            .Select(index => new TemplateEntry(index is >= 21 and <= 45 ? $"Match {index}" : $"Other {index}", index - 1, index)).ToArray(), default);
        var initial = (await data.Query(McpSqlText("Suggestions"), [owner.Trip, "template", "match"], default)).Rows;
        if (cosmos)
        {
            Assert.AreEqual(20, initial.Count);
            Assert.IsTrue(initial.All(row => row.Text("title").StartsWith("Match", StringComparison.Ordinal)));
        }
        else
        {
            Assert.AreEqual(70, initial.Count);
            Assert.IsTrue(initial.Take(20).All(row => row.Text("title").StartsWith("Other", StringComparison.Ordinal)));
            var page = (await data.Query(McpSqlText("SuggestionPage"), [owner.Trip, "template", "match", initial[19].Number("position"), initial[19].Text("key")], default)).Rows;
            Assert.AreEqual(50, page.Count);
            Assert.AreEqual("Match 21", page[0].Text("title"));
        }
        var initialCalls = host.Gateway.Statements.Count(sql => sql == McpSqlText("SuggestionsSnapshot"));
        var pageCalls = host.Gateway.Statements.Count(sql => sql == McpSqlText("SuggestionPage"));
        var result = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "template", prompt = "mAtCh" });
        var suggestions = result.Structured.GetProperty("suggestions").EnumerateArray().ToArray();
        Assert.AreEqual(20, suggestions.Length);
        Assert.AreEqual("Match 21", suggestions[0].GetProperty("title").GetString());
        Assert.AreEqual("Match 40", suggestions[^1].GetProperty("title").GetString());
        if (!cosmos)
        {
            Assert.AreEqual(initialCalls + 1, host.Gateway.Statements.Count(sql => sql == McpSqlText("SuggestionsSnapshot")));
            Assert.AreEqual(pageCalls, host.Gateway.Statements.Count(sql => sql == McpSqlText("SuggestionPage")));
        }
        var absent = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "template", prompt = "absent" });
        Assert.AreEqual("unverified", absent.Structured.GetProperty("status").GetString());
        Assert.AreEqual(0, absent.Structured.GetProperty("suggestions").GetArrayLength());
    }

    [TestMethod]
    public async Task Suggestion_snapshot_orders_unordered_D1_rows_before_selecting_matches_and_cursor()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { startDate = "2027-04-01", endDate = "2028-04-01", revision = 1 })).StatusCode);
        await new TripTemplateItinerary(host.Gateway).CopyAsync(owner.Trip, Enumerable.Range(1, 300)
            .Select(index => new TemplateEntry(index == 5 || index > 256 ? $"Match {index}" : $"Other {index}", index - 1, index)).ToArray(), default);
        await host.Gateway.Query("PRAGMA reverse_unordered_selects=ON", [], default);
        Assert.AreEqual(1, (await host.Gateway.Query("PRAGMA reverse_unordered_selects", [], default)).First!.Value.Number("reverse_unordered_selects"));
        var result = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "template", prompt = "match" });
        Assert.AreEqual(HttpStatusCode.OK, result.Status);
        var suggestions = result.Structured.GetProperty("suggestions").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(new[] { "Match 5" }.Concat(Enumerable.Range(257, 19).Select(index => $"Match {index}")).ToArray(),
            suggestions.Select(item => item.GetProperty("title").GetString()).ToArray());
        Assert.AreEqual(20, suggestions.Select(item => item.GetProperty("title").GetString()).Distinct().Count());
        Assert.IsFalse(result.Structured.GetProperty("confirmed").GetBoolean());
        Assert.AreEqual(0, host.Fake.Calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_no_match_paginates_equal_positions_without_repeating_rows(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { startDate = "2027-04-01", endDate = "2027-12-31", revision = 1 })).StatusCode);
        IWorkerGateway data = host.Cosmos is null ? host.Gateway : new CosmosGateway(host.Cosmos);
        await new TripTemplateItinerary(data).CopyAsync(owner.Trip, Enumerable.Range(1, 200)
            .Select(index => new TemplateEntry($"Other {index}", index - 1, 1)).ToArray(), default);
        if (!cosmos)
            Assert.AreEqual(200L, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM itinerary_entries WHERE trip_id=?", [owner.Trip], default)).First!.Value.Number("n"));
        var absent = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "template", prompt = "absent" });
        Assert.AreEqual("unverified", absent.Structured.GetProperty("status").GetString());
        Assert.AreEqual(0, absent.Structured.GetProperty("suggestions").GetArrayLength());
        if (!cosmos)
        {
            Assert.AreEqual(1, host.Gateway.Statements.Count(sql => sql == McpSqlText("SuggestionsSnapshot")));
            Assert.AreEqual(0, host.Gateway.Statements.Count(sql => sql == McpSqlText("SuggestionPage")));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_reorders_are_detected_and_retried_without_duplicate_or_missing_results(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { startDate = "2027-04-01", endDate = "2028-04-01", revision = 1 })).StatusCode);
        IWorkerGateway data = host.Cosmos is null ? host.Gateway : new CosmosGateway(host.Cosmos);
        await new TripTemplateItinerary(data).CopyAsync(owner.Trip, Enumerable.Range(1, 300)
            .Select(index => new TemplateEntry(index > 256 ? $"Match {index}" : $"Other {index}", index - 1, index)).ToArray(), default);
        var version = (await data.Query(McpSqlText("SuggestionVersion"), [owner.Trip], default)).First!.Value.Text("version");
        var changes = 0;
        using var telemetry = new McpTelemetry();
        host.AfterSuggestionPage = async () =>
        {
            if (Interlocked.CompareExchange(ref changes, 1, 0) != 0) return;
            await host.ChangeTemplatePosition(owner.Trip, "template-257", 1);
        };
        var result = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "template", prompt = "match" });
        Assert.AreEqual(HttpStatusCode.OK, result.Status);
        var suggestions = result.Structured.GetProperty("suggestions").EnumerateArray().ToArray();
        Assert.AreEqual(20, suggestions.Length);
        Assert.AreEqual("Match 257", suggestions[0].GetProperty("title").GetString());
        Assert.AreEqual(20, suggestions.Select(row => row.GetProperty("title").GetString()).Distinct().Count());
        Assert.AreEqual(1, changes);
        Assert.AreNotEqual(version, (await data.Query(McpSqlText("SuggestionVersion"), [owner.Trip], default)).First!.Value.Text("version"));
        CollectionAssert.AreEqual(new[] { "retry" }, telemetry.Retries.ToArray());
        Assert.IsFalse(telemetry.Calls.Contains(("travel.suggest_itinerary", "exhausted")));
        Assert.IsFalse(telemetry.Activities.Contains(("travel.suggest_itinerary", "exhausted")));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_source_freshness_between_pages_retries_without_mixed_metadata(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { startDate = "2027-04-01", endDate = "2028-04-01", revision = 1 })).StatusCode);
        IWorkerGateway data = host.Cosmos is null ? host.Gateway : new CosmosGateway(host.Cosmos);
        await new TripTemplateItinerary(data).CopyAsync(owner.Trip, Enumerable.Range(1, 300)
            .Select(index => new TemplateEntry(index <= 10 || index > 256 ? $"Match {index}" : $"Other {index}", index - 1, index)).ToArray(), default);
        var itineraryVersion = (await data.Query(McpSqlText("SuggestionVersion"), [owner.Trip], default)).First!.Value.Text("version");
        var old = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/freshness/template", owner, new { stale = true, maxAgeSeconds = 60 });
        Assert.AreEqual(HttpStatusCode.OK, old.StatusCode);
        var version = (await data.Query(McpSqlText("SuggestionVersion"), [owner.Trip], default)).First!.Value.Text("version");
        Assert.AreNotEqual(itineraryVersion, version);
        var changes = 0;
        host.AfterSuggestionPage = async () =>
        {
            if (Interlocked.CompareExchange(ref changes, 1, 0) != 0) return;
            var fresh = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/freshness/template", owner,
                new { stale = false, checkedAt = "2026-12-21T12:00:00Z" });
            Assert.AreEqual(HttpStatusCode.OK, fresh.StatusCode, await fresh.Content.ReadAsStringAsync());
        };
        var result = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "template", prompt = "match" });
        Assert.AreEqual(HttpStatusCode.OK, result.Status);
        var suggestions = result.Structured.GetProperty("suggestions").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(Enumerable.Range(1, 10).Concat(Enumerable.Range(257, 10)).Select(index => $"Match {index}").ToArray(),
            suggestions.Select(item => item.GetProperty("title").GetString()).ToArray());
        Assert.IsTrue(suggestions.All(item => item.GetProperty("sourceStatus").GetString() == "suggested" &&
            TripImport.ToUtc(item.GetProperty("sourceCheckedAt").GetString()!) == TripImport.ToUtc("2026-12-21T12:00:00Z")));
        Assert.AreEqual(1, changes);
        Assert.AreNotEqual(version, (await data.Query(McpSqlText("SuggestionVersion"), [owner.Trip], default)).First!.Value.Text("version"));
        if (!cosmos)
            Assert.IsTrue(host.Gateway.Statements.Count(sql => sql == McpSqlText("SuggestionPage")) >= 2);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_snapshot_exhaustion_retries_three_times_and_recovers_without_partial_data(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { startDate = "2027-04-01", endDate = "2028-04-01", revision = 1 })).StatusCode);
        IWorkerGateway data = host.Cosmos is null ? host.Gateway : new CosmosGateway(host.Cosmos);
        await new TripTemplateItinerary(data).CopyAsync(owner.Trip, Enumerable.Range(1, 300)
            .Select(index => new TemplateEntry(index > 256 ? $"Match {index}" : $"Other {index}", index - 1, index)).ToArray(), default);
        var attempts = 0;
        using var telemetry = new McpTelemetry();
        host.AfterSuggestionPage = async () =>
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt <= 3) await host.ChangeTemplatePosition(owner.Trip, "template-257", 500 + attempt);
        };
        var failed = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "template", prompt = "match" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.Status);
        Assert.AreEqual(-32000, failed.Body.GetProperty("error").GetProperty("code").GetInt32());
        Assert.IsFalse(failed.Body.TryGetProperty("result", out _));
        Assert.IsFalse(failed.Body.GetProperty("error").TryGetProperty("suggestions", out _));
        Assert.AreEqual(3, attempts);
        CollectionAssert.AreEqual(new[] { "retry", "retry", "exhausted" }, telemetry.Retries.ToArray());
        Assert.AreEqual(1, telemetry.Calls.Count(value => value == ("travel.suggest_itinerary", "exhausted")));
        Assert.AreEqual(1, telemetry.Activities.Count(value => value == ("travel.suggest_itinerary", "exhausted")));
        host.AfterSuggestionPage = null;
        var recovered = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "template", prompt = "match" });
        Assert.AreEqual(HttpStatusCode.OK, recovered.Status);
        Assert.AreEqual(20, recovered.Structured.GetProperty("suggestions").GetArrayLength());
        CollectionAssert.AreEqual(new[] { "retry", "retry", "exhausted" }, telemetry.Retries.ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_checked_at_rejects_invalid_offsets_and_future_dates(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.Created, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner, new { fixture = "SG-TEST" })).StatusCode);
        foreach (var timestamp in new[] { "2026-12-21T12:00:00", "invalid", "2027-01-01T12:00:00Z" })
        {
            await host.ChangeSourceCheckedAt(owner.Trip, "optional", timestamp);
            var response = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "optional" });
            Assert.AreEqual(HttpStatusCode.OK, response.Status);
            var item = response.Structured.GetProperty("suggestions")[0];
            Assert.AreEqual(JsonValueKind.Null, item.GetProperty("sourceCheckedAt").ValueKind);
            Assert.AreEqual("unverified", item.GetProperty("sourceStatus").GetString());
        }
        await host.ChangeSourceCheckedAt(owner.Trip, "optional", "2026-12-21T12:00:00+00:00");
        var valid = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "optional" });
        Assert.AreEqual("2026-12-21T12:00:00+00:00", valid.Structured.GetProperty("suggestions")[0].GetProperty("sourceCheckedAt").GetString());
    }

    [TestMethod]
    public async Task Cosmos_suggestion_version_ignores_unrelated_trip_edits()
    {
        await using var host = await Host.Start(cosmos: true);
        var owner = await host.Bootstrap();
        var data = new CosmosGateway(host.Cosmos!);
        var initial = (await data.Query(McpSqlText("SuggestionVersion"), [owner.Trip], default)).First!.Value.Text("version");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { title = "New trip title", revision = 1 })).StatusCode);
        Assert.AreEqual(initial, (await data.Query(McpSqlText("SuggestionVersion"), [owner.Trip], default)).First!.Value.Text("version"));
    }

    [TestMethod]
    public async Task Suggestion_snapshot_rolls_back_a_template_clone_after_copy_commit_failure()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var template = await host.Send("POST", "/api/v1/templates", owner, new { name = "Reusable",
            entries = new[] { new { title = "Museum", dayOffset = 0, sortOrder = 1 } } });
        Assert.AreEqual(HttpStatusCode.Created, template.StatusCode);
        var templateId = (await template.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var attempts = 0;
        host.AfterTemplateCopy = async () =>
        {
            if (Interlocked.CompareExchange(ref attempts, 1, 0) != 0) return;
            var trip = (await host.Gateway.Query("SELECT id FROM trips WHERE slug=?", ["retryable"], default)).First!.Value.Text("id");
            Assert.AreEqual(1L, (await host.Gateway.Query("SELECT revision FROM m05_suggestion_versions WHERE trip_id=?", [trip], default)).First!.Value.Number("revision"));
            Assert.AreEqual(1L, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM itinerary_entries WHERE trip_id=?", [trip], default)).First!.Value.Number("n"));
            Assert.AreEqual(1L, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='template.clone'", [trip], default)).First!.Value.Number("n"));
            throw new DataUnavailableException();
        };
        var failed = await host.Send("POST", $"/api/v1/templates/{templateId}/trips", owner,
            new { title = "Retryable", slug = "retryable", startDate = "2027-05-10", endDate = "2027-05-11" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode, await failed.Content.ReadAsStringAsync());
        Assert.AreEqual(1, attempts);
        Assert.AreEqual(0L, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM trips WHERE slug=?", ["retryable"], default)).First!.Value.Number("n"));
        Assert.AreEqual(0L, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM m05_suggestion_versions v LEFT JOIN trips t ON t.id=v.trip_id WHERE t.id IS NULL", [], default)).First!.Value.Number("n"));
        Assert.AreEqual(0L, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM itinerary_entries i LEFT JOIN trips t ON t.id=i.trip_id WHERE t.id IS NULL", [], default)).First!.Value.Number("n"));
        Assert.AreEqual(0L, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM sources s LEFT JOIN trips t ON t.id=s.trip_id WHERE t.id IS NULL", [], default)).First!.Value.Number("n"));
        Assert.AreEqual(0L, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events a LEFT JOIN trips t ON t.id=a.trip_id WHERE a.trip_id IS NOT NULL AND t.id IS NULL", [], default)).First!.Value.Number("n"));
        var retry = await host.Send("POST", $"/api/v1/templates/{templateId}/trips", owner,
            new { title = "Retryable", slug = "retryable", startDate = "2027-05-10", endDate = "2027-05-11" });
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode, await retry.Content.ReadAsStringAsync());
        var retriedTrip = (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        Assert.AreEqual(1L, (await host.Gateway.Query("SELECT revision FROM m05_suggestion_versions WHERE trip_id=?", [retriedTrip], default)).First!.Value.Number("revision"));
        Assert.AreEqual(1L, (await host.Gateway.Query("SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='template.clone'", [retriedTrip], default)).First!.Value.Number("n"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_page_cursor_excludes_lower_and_equal_keys_and_includes_later_positions(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/settings", owner,
            new { startDate = "2027-04-01", endDate = "2027-04-04", revision = 1 })).StatusCode);
        IWorkerGateway data = host.Cosmos is null ? host.Gateway : new CosmosGateway(host.Cosmos);
        await new TripTemplateItinerary(data).CopyAsync(owner.Trip,
            [new("A", 0, 1), new("B", 1, 2), new("C", 1, 2), new("D", 1, 2), new("E", 2, 3)], default);
        var initial = (await data.Query(McpSqlText("Suggestions"), [owner.Trip, "template", null], default)).Rows;
        CollectionAssert.AreEqual(new[] { "A", "B", "C", "D", "E" }, initial.Select(row => row.Text("title")).ToArray());
        Assert.AreEqual("template-3", initial[2].Text("key"));
        var page = (await data.Query(McpSqlText("SuggestionPage"), [owner.Trip, "template", null, 2, "template-3"], default)).Rows;
        CollectionAssert.AreEqual(new[] { "D", "E" }, page.Select(row => row.Text("title")).ToArray());
        CollectionAssert.AreEqual(new[] { "template-4", "template-5" }, page.Select(row => row.Text("key")).ToArray());
        var empty = (await data.Query(McpSqlText("SuggestionPage"), [owner.Trip, "template", null, 3, "template-5"], default)).Rows;
        Assert.AreEqual(0, empty.Count);
        if (cosmos)
        {
            var filtered = (await data.Query(McpSqlText("SuggestionPage"), [owner.Trip, "template", "d", 2, "template-2"], default)).Rows;
            CollectionAssert.AreEqual(new[] { "D" }, filtered.Select(row => row.Text("title")).ToArray());
        }
    }

    [TestMethod]
    [DataRow(false, "")]
    [DataRow(true, "")]
    [DataRow(false, "\t\u00a0")]
    [DataRow(true, "\t\u00a0")]
    public async Task Suggestion_sources_reject_blank_ids_before_paging(bool cosmos, string id)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.Created, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner,
            new { fixture = "SG-TEST" })).StatusCode);
        await host.ChangeItinerarySourceId(owner.Trip, "optional", id);
        IWorkerGateway data = host.Cosmos is null ? host.Gateway : new CosmosGateway(host.Cosmos);
        Assert.AreEqual(0, (await data.Query(McpSqlText("Suggestions"), [owner.Trip, "blank-source", null], default)).Rows.Count);
        var filtered = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "blank-source" });
        Assert.AreEqual("unverified", filtered.Structured.GetProperty("status").GetString());
        Assert.AreEqual(0, filtered.Structured.GetProperty("suggestions").GetArrayLength());
        var all = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip });
        Assert.AreEqual(1, all.Structured.GetProperty("suggestions").GetArrayLength());
        Assert.AreEqual("Synthetic unverified planning", all.Structured.GetProperty("suggestions")[0].GetProperty("title").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_missing_source_is_excluded_without_booking(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.Created, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner,
            new { fixture = "SG-TEST" })).StatusCode);
        await host.ChangeItinerarySourceId(owner.Trip, "optional", Guid.NewGuid().ToString(), source: false);
        var filtered = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "optional" });
        Assert.AreEqual(HttpStatusCode.OK, filtered.Status);
        Assert.AreEqual("unverified", filtered.Structured.GetProperty("status").GetString());
        Assert.AreEqual(0, filtered.Structured.GetProperty("suggestions").GetArrayLength());
        var all = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip });
        var suggestions = all.Structured.GetProperty("suggestions");
        Assert.AreEqual(1, suggestions.GetArrayLength());
        Assert.AreEqual("Synthetic unverified planning", suggestions[0].GetProperty("title").GetString());
        Assert.AreEqual("suggested", suggestions[0].GetProperty("status").GetString());
        Assert.IsFalse(suggestions[0].GetProperty("confirmed").GetBoolean());
        Assert.AreEqual(0, host.Fake.Calls);
        Assert.AreEqual(0, await host.Count("effects", owner.Trip));
        Assert.AreEqual(1, (await host.Tool(read, "travel.get_trip", new { tripId = owner.Trip })).Structured.GetProperty("revision").GetInt32());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Suggestion_sources_reject_unicode_whitespace_provenance_on_both_backends(bool cosmos)
    {
        await using var host = await Host.Start(cosmos: cosmos);
        var owner = await host.Bootstrap();
        var read = await host.Grant(owner, owner.Trip, "read");
        Assert.AreEqual(HttpStatusCode.Created, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/import", owner,
            new { fixture = "SG-TEST" })).StatusCode);
        IWorkerGateway data = host.Cosmos is null ? host.Gateway : new CosmosGateway(host.Cosmos);
        foreach (var reference in new[] { "\t", "\u0085", "\u00a0", "\u2003", "\u2028", " \t\u0085\u00a0\u2003\u2028\u202f\u205f\u3000 " })
        {
            await host.ChangeItineraryReference(owner.Trip, "optional", reference, true);
            Assert.AreEqual(0, (await data.Query(McpSqlText("Suggestions"), [owner.Trip, "optional", null], default)).Rows.Count, reference);
            var filtered = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "optional" });
            Assert.AreEqual(HttpStatusCode.OK, filtered.Status);
            Assert.AreEqual("unverified", filtered.Structured.GetProperty("status").GetString());
            Assert.AreEqual(0, filtered.Structured.GetProperty("suggestions").GetArrayLength());
            var all = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip });
            Assert.AreEqual("Synthetic unverified planning", all.Structured.GetProperty("suggestions")[0].GetProperty("title").GetString());
        }
        const string valid = " \tSG-TEST:optional\u00a0";
        await host.ChangeItineraryReference(owner.Trip, "optional", valid, true);
        var restored = await host.Tool(read, "travel.suggest_itinerary", new { tripId = owner.Trip, sourceKey = "optional" });
        Assert.AreEqual(HttpStatusCode.OK, restored.Status);
        Assert.AreEqual(valid, restored.Structured.GetProperty("suggestions")[0].GetProperty("sourceReference").GetString());
        Assert.AreEqual(0, host.Fake.Calls);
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

    private sealed class McpTelemetry : IDisposable
    {
        private readonly MeterListener meter = new();
        private readonly ActivityListener listener;
        public ConcurrentBag<(string? Operation, string? Outcome)> Calls { get; } = [];
        public ConcurrentBag<(string? Operation, string? Outcome)> Activities { get; } = [];
        public ConcurrentQueue<string?> Retries { get; } = new();

        public McpTelemetry()
        {
            meter.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == Observability.Source && instrument.Name is "travel.mcp.count" or "travel.mcp.suggestion.retry.count")
                    listener.EnableMeasurementEvents(instrument);
            };
            meter.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
            {
                if (instrument.Name == "travel.mcp.suggestion.retry.count")
                {
                    foreach (var tag in tags)
                        if (tag.Key == "outcome")
                            for (var index = 0; index < value; index++) Retries.Enqueue(tag.Value?.ToString());
                    return;
                }
                string? operation = null, outcome = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "operation") operation = tag.Value?.ToString();
                    if (tag.Key == "outcome") outcome = tag.Value?.ToString();
                }
                Calls.Add((operation, outcome));
            });
            meter.Start();
            listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == Observability.Source,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.OperationName == "mcp.request")
                        Activities.Add((activity.GetTagItem("operation")?.ToString(), activity.GetTagItem("outcome")?.ToString()));
                }
            };
            ActivitySource.AddActivityListener(listener);
        }

        public void Dispose()
        {
            meter.Dispose();
            listener.Dispose();
        }
    }

    private sealed class Fake : IMcpExternalAction
    {
        private int calls;
        public int Calls => calls;
        public ConcurrentBag<(string Trip, string Action, string Target, string Effect)> Effects { get; } = [];
        public bool FailOnce { get; set; }
        public Task ExecuteAsync(string tripId, string action, string target, string effectId, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            Effects.Add((tripId, action, target, effectId));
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
        public OAuthHandler? OAuth { get; set; }
        public HttpClient CreateClient(string name) => new(name == "mcp-jwks" && OAuth is not null ? OAuth : handler, disposeHandler: false);
    }

    private sealed class OAuthHandler : HttpMessageHandler
    {
        private readonly RSA key = RSA.Create(2048);
        public List<string> Calls { get; } = [];
        public string Kid { get; } = "key-1";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!.AbsoluteUri; Calls.Add(uri);
            if (uri.EndsWith("/keys", StringComparison.Ordinal))
            {
                var rsa = key.ExportParameters(false);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { keys = new[] { new
                { kty = "RSA", kid = Kid, alg = "RS256", use = "sig", n = Encode(rsa.Modulus!), e = Encode(rsa.Exponent!) } } }) });
            }
            if (uri.Contains("/.well-known/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { issuer = "https://issuer.test/tenant", jwks_uri = "https://issuer.test/keys" }) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
        public string Jwt(string subject, string? scope, string issuer = "https://issuer.test/tenant", string audience = "https://travel.test",
            long? expiry = null, long? nbf = null, string algorithm = "RS256", string? kid = null, bool wrongSignature = false,
            Dictionary<string, object?>? headers = null, Dictionary<string, object?>? claims = null)
        {
            var head = new Dictionary<string, object?> { ["alg"] = algorithm, ["kid"] = kid ?? Kid, ["typ"] = "JWT" };
            if (headers is not null) foreach (var pair in headers) head[pair.Key] = pair.Value;
            var body = new Dictionary<string, object?> { ["iss"] = issuer, ["sub"] = subject, ["aud"] = audience,
                ["exp"] = expiry ?? new DateTimeOffset(2026, 12, 21, 12, 10, 0, TimeSpan.Zero).ToUnixTimeSeconds() };
            if (scope is not null) body["scope"] = scope;
            if (nbf.HasValue) body["nbf"] = nbf.Value;
            if (claims is not null) foreach (var pair in claims) body[pair.Key] = pair.Value;
            var data = Encode(JsonSerializer.SerializeToUtf8Bytes(head)) + "." + Encode(JsonSerializer.SerializeToUtf8Bytes(body));
            var signing = wrongSignature ? RSA.Create(2048) : key;
            var signature = signing.SignData(Encoding.ASCII.GetBytes(data), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            if (wrongSignature) signing.Dispose();
            return data + "." + Encode(signature);
        }
        private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed record Session(string UserId, string Token, string Csrf, string Trip);
    private sealed record Grant(string Id, string Token);
    private static string CosmosId(string type, params string[] keys) =>
        type + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', keys)))).ToLowerInvariant();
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
        public OAuthHandler OAuth { get; }
        public CosmosGatewayTests.FakeCosmosStore? Cosmos { get; }
        public string Audience { get; }
        public string TokenAudience { get; }
        public Func<Task>? AfterSuggestionPage { get; set; }
        public Func<Task>? AfterTemplateCopy { get; set; }
        private Host(WebApplication app, TestGateway gateway, TestClock clock, Fake fake, FeedbackHandler feedback, OAuthHandler oauth, CosmosGatewayTests.FakeCosmosStore? cosmos, string audience, string tokenAudience)
        { this.app = app; client = app.GetTestClient(); Gateway = gateway; Clock = clock; Fake = fake; Feedback = feedback; OAuth = oauth; Cosmos = cosmos; Audience = audience; TokenAudience = tokenAudience; }

        public static async Task<Host> Start(bool feedback = false, bool oauth = false, bool external = false, string? audience = null, string? jwks = null,
            string? tokenAudience = null, bool cosmos = false, bool entraScopes = false)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
                ["Travel:AllowedOrigins:0"] = "https://travel.test",
                ["Travel:FeedbackGitHubToken"] = feedback ? "synthetic-github-feedback-token" : null
            });
            if (oauth)
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Travel:McpPublicOrigin"] = "https://travel.test",
                    ["Travel:McpAuthorizationServers:0"] = "https://issuer.test/tenant",
                    ["Travel:McpOAuthScopes:0"] = "travel:read",
                    ["Travel:McpOAuthScopes:1"] = "travel:write"
                });
            if (entraScopes)
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Travel:McpOAuthScopes:0"] = "api://11111111-2222-4333-8444-555555555555/read",
                    ["Travel:McpOAuthScopes:1"] = "api://11111111-2222-4333-8444-555555555555/write",
                    ["Travel:McpOAuthIssuers:0:ScopeMappings:0:Scope"] = "api://11111111-2222-4333-8444-555555555555/read",
                    ["Travel:McpOAuthIssuers:0:ScopeMappings:0:Grant"] = "read",
                    ["Travel:McpOAuthIssuers:0:ScopeMappings:1:Scope"] = "api://11111111-2222-4333-8444-555555555555/write",
                    ["Travel:McpOAuthIssuers:0:ScopeMappings:1:Grant"] = "write"
                });
            if (external)
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:McpOAuthAudience"] = audience ?? "https://travel.test" });
                if (jwks is not null || tokenAudience is not null)
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Travel:McpOAuthIssuers:0:Issuer"] = "https://issuer.test/tenant",
                        ["Travel:McpOAuthIssuers:0:JwksUri"] = jwks,
                        ["Travel:McpOAuthIssuers:0:TokenAudience"] = tokenAudience
                    });
            }
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.AddMcp();
            var gateway = new TestGateway();
            await gateway.Query(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "migrations", "0005_m05.sql")), [], default);
            var clock = new TestClock();
            var fake = new Fake();
            var feedbackHandler = new FeedbackHandler();
            var oauthHandler = new OAuthHandler();
            CosmosGatewayTests.FakeCosmosStore? store = cosmos ? new() : null;
            var gatewayHook = new SuggestionHookGateway(store is null ? gateway : new CosmosGateway(store));
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton<IWorkerGateway>(gatewayHook);
            builder.Services.RemoveAll<TimeProvider>(); builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.RemoveAll<IMcpExternalAction>(); builder.Services.AddSingleton<IMcpExternalAction>(fake);
            builder.Services.RemoveAll<IHttpClientFactory>(); builder.Services.AddSingleton<IHttpClientFactory>(new FeedbackClientFactory(feedbackHandler) { OAuth = oauthHandler });
            var app = builder.Build();
            app.UseTravelApi();
            app.MapMcp();
            await app.StartAsync();
            var host = new Host(app, gateway, clock, fake, feedbackHandler, oauthHandler, store, audience ?? "https://travel.test", tokenAudience ?? audience ?? "https://travel.test");
            gatewayHook.AfterPage = () => host.AfterSuggestionPage?.Invoke() ?? Task.CompletedTask;
            gatewayHook.AfterCopy = () => host.AfterTemplateCopy?.Invoke() ?? Task.CompletedTask;
            return host;
        }

        private sealed class SuggestionHookGateway(IWorkerGateway inner) : IWorkerGateway
        {
            private static readonly string TemplateCopy = (string)typeof(MultiTrip).Assembly.GetType("Travel.Api.TemplateItinerarySql")!.GetField("Copy",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
            public Func<Task> AfterPage { get; set; } = () => Task.CompletedTask;
            public Func<Task> AfterCopy { get; set; } = () => Task.CompletedTask;
            public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token)
            {
                var result = await inner.Query(sql, parameters, token);
                if (sql == McpSqlText("SuggestionsSnapshot")) await AfterPage();
                if (sql == TemplateCopy) await AfterCopy();
                return result;
            }
            public Task<bool> Health(CancellationToken token) => inner.Health(token);
            public Task<bool> DocumentExists(string key, CancellationToken token) => inner.DocumentExists(key, token);
            public Task<byte[]?> GetDocument(string key, CancellationToken token) => inner.GetDocument(key, token);
            public Task PutDocument(string key, byte[] content, CancellationToken token) => inner.PutDocument(key, content, token);
        }

        public async Task<int> Count(string kind, string trip, string? tool = null)
        {
            if (Cosmos is not null)
                return Cosmos.Snapshot().Count(item => item.TripId == trip && (kind switch
                {
                    "commands" => item.Type == "mcp" && (tool is null || item.Data.Text("tool") == tool),
                    "effects" => item.Type == "effect",
                    "audits" => item.Type == "audit" && item.Data.Text("action") == "mcp.external_action",
                    "pending-approvals" => item.Type == "approval" && item.Data.OptionalText("consumed_at") is null && item.Data.OptionalText("rejected_at") is null,
                    "consumed-approvals" => item.Type == "approval" && item.Data.OptionalText("consumed_at") is not null,
                    _ => throw new ArgumentOutOfRangeException(nameof(kind))
                }));
            var sql = kind switch
            {
                "commands" => "SELECT COUNT(*) AS n FROM mcp_commands WHERE trip_id=? AND (? IS NULL OR tool=?)",
                "effects" => "SELECT COUNT(*) AS n FROM mcp_effects WHERE trip_id=?",
                "audits" => "SELECT COUNT(*) AS n FROM audit_events WHERE trip_id=? AND action='mcp.external_action'",
                "pending-approvals" => "SELECT COUNT(*) AS n FROM mcp_approvals WHERE trip_id=? AND consumed_at IS NULL AND rejected_at IS NULL",
                "consumed-approvals" => "SELECT COUNT(*) AS n FROM mcp_approvals WHERE trip_id=? AND consumed_at IS NOT NULL",
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
            return (int)(await Gateway.Query(sql, kind == "commands" ? [trip, tool, tool] : [trip], default)).First!.Value.Number("n");
        }

        public async Task ChangeItineraryReference(string trip, string key, string reference, bool source = false)
        {
            if (Cosmos is null)
            {
                await Gateway.Query("UPDATE itinerary_entries SET source_reference=? WHERE trip_id=? AND key=?", [reference, trip, key], default);
                if (source) await Gateway.Query("UPDATE sources SET reference=? WHERE trip_id=? AND key=?", [reference, trip, key], default);
                return;
            }
            var item = Cosmos.Snapshot().Single(value => value.Type == "import" && value.TripId == trip);
            var data = JsonNode.Parse(item.Data.GetRawText())!;
            var entry = data["itinerary"]!.AsArray().Single(value => value!["key"]!.GetValue<string>() == key)!;
            entry["source_reference"] = reference;
            if (source) data["sources"]!.AsArray().Single(value => value!["key"]!.GetValue<string>() == key)!["reference"] = reference;
            Assert.IsTrue(await Cosmos.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
        }

        public async Task ChangeItinerarySourceId(string trip, string key, string id, bool source = true)
        {
            if (Cosmos is null)
            {
                if (source) await Gateway.Query("INSERT INTO sources(id,trip_id,key,reference,type,status) VALUES(?,?,'blank-source','SG-TEST:optional','synthetic-suggestion','suggested')",
                    [id, trip], default);
                if (!source) await Gateway.Query("PRAGMA foreign_keys=OFF", [], default);
                try { await Gateway.Query("UPDATE itinerary_entries SET source_id=? WHERE trip_id=? AND key=?", [id, trip, key], default); }
                finally { if (!source) await Gateway.Query("PRAGMA foreign_keys=ON", [], default); }
                return;
            }
            var item = Cosmos.Snapshot().Single(value => value.Type == "import" && value.TripId == trip);
            var data = JsonNode.Parse(item.Data.GetRawText())!;
            var entry = data["itinerary"]!.AsArray().Single(value => value!["key"]!.GetValue<string>() == key)!;
            var sourceId = entry["source_id"]!.GetValue<string>();
            entry["source_id"] = id;
            if (source)
            {
                var matched = data["sources"]!.AsArray().Single(value => value!["id"]!.GetValue<string>() == sourceId)!;
                matched["id"] = id; matched["key"] = "blank-source";
            }
            Assert.IsTrue(await Cosmos.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
        }

        public async Task ChangeTemplatePosition(string trip, string key, int position)
        {
            if (Cosmos is null)
            {
                await Gateway.Query("UPDATE itinerary_entries SET position=? WHERE trip_id=? AND key=?", [position, trip, key], default);
                return;
            }
            var item = Cosmos.Snapshot().Single(value => value.Type == "template-itinerary" && value.TripId == trip);
            var data = JsonNode.Parse(item.Data.GetRawText())!;
            var entry = data["entries"]!.AsArray().Single(value => value!["key"]!.GetValue<string>() == key)!;
            entry["position"] = position;
            Assert.IsTrue(await Cosmos.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
        }

        public async Task ChangeSourceCheckedAt(string trip, string key, string timestamp)
        {
            if (Cosmos is null)
            {
                await Gateway.Query("UPDATE sources SET checked_at=? WHERE trip_id=? AND key=?", [timestamp, trip, key], default);
                return;
            }
            var item = Cosmos.Snapshot().Single(value => value.Type == "import" && value.TripId == trip);
            var data = JsonNode.Parse(item.Data.GetRawText())!;
            data["sources"]!.AsArray().Single(value => value!["key"]!.GetValue<string>() == key)!["checked_at"] = timestamp;
            Assert.IsTrue(await Cosmos.Commit([new(item with { Data = JsonSerializer.SerializeToElement(data) })], default));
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

        public async Task<Grant> Grant(Session session, string trip, string scope, int? seconds = null, string? subject = null)
        {
            var response = await Send("POST", "/mcp/authorizations", session, new { tripId = trip, scope, expiresInSeconds = seconds,
                issuer = subject is null ? null : "https://issuer.test/tenant", subject,
                proof = subject is null ? null : OAuth.Jwt(subject, "travel:read", audience: TokenAudience) });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            return new(result.GetProperty("id").GetString()!, result.GetProperty("token").GetString()!);
        }

        public Task<Response> Tool(object? auth, string name, object args, string path = "/mcp", string? protocolVersion = null, string? accept = null) =>
            Rpc(auth, "tools/call", new { name, arguments = args }, path, protocolVersion: protocolVersion, accept: accept);

        public async Task<Response> Rpc(object? auth, string method, object parameters, string path = "/mcp", bool notification = false,
            string? protocolVersion = null, string? accept = null)
        {
            object request = notification ? new { jsonrpc = "2.0", method, @params = parameters } : new { jsonrpc = "2.0", id = 1, method, @params = parameters };
            using var response = await Send("POST", path, auth, request, accept: accept, protocolVersion: protocolVersion);
            if (response.StatusCode == HttpStatusCode.Accepted) return new(response.StatusCode, default);
            return new(response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }

        public async Task<HttpResponseMessage> Send(string method, string path, object? auth, object? body = null, bool bootstrap = false,
            string? contentType = null, string? accept = null, string? authorization = null, string? host = null, string? origin = "https://travel.test",
            string? protocolVersion = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null)
            {
                request.Content = contentType is null ? JsonContent.Create(body) : new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8);
                if (contentType is not null) request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
            }
            if (accept is not null) request.Headers.Add("Accept", accept);
            if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
            if (protocolVersion is not null) request.Headers.Add("MCP-Protocol-Version", protocolVersion);
            if (host is not null) request.Headers.Host = host;
            if (auth is Session session)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            if (auth is Grant grant) request.Headers.Add("Authorization", $"Bearer {grant.Token}");
            if (auth is string external) request.Headers.Add("Authorization", $"Bearer {external}");
            if (origin is not null) request.Headers.Add("Origin", origin);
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
