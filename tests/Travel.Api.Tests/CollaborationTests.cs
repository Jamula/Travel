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
public sealed class CollaborationTests
{
    [TestMethod]
    public async Task Shared_messages_and_suggestions_are_private_audited_and_role_checked()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var viewer = await host.User("Viewer", "viewer", owner, owner.Trip);
        var outsider = await host.User("Outsider", "viewer", owner, (await host.Create(owner)));
        var sent = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/suggestions", editor, new { body = "Museum\noptional", kind = "suggestion", idempotencyKey = "suggestion-1" });
        Assert.AreEqual(HttpStatusCode.Created, sent.StatusCode, await sent.Content.ReadAsStringAsync());
        var suggestion = await Host.Body(sent);
        var id = suggestion.GetProperty("id").GetString()!;
        Assert.AreEqual("suggestion", suggestion.GetProperty("kind").GetString());
        Assert.AreEqual(1L, suggestion.GetProperty("revision").GetInt64());
        Assert.AreEqual("Museum\noptional", suggestion.GetProperty("body").GetString());
        var list = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages", viewer));
        Assert.AreEqual(id, list.GetProperty("messages")[0].GetProperty("id").GetString());
        var suggestions = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/suggestions", viewer));
        Assert.AreEqual(id, suggestions.GetProperty("suggestions")[0].GetProperty("id").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", viewer, new { body = "no" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages", outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/history", outsider)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = " " })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/suggestions", editor, new { kind = "message", body = "wrong route" })).StatusCode);
        var history = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/history", viewer));
        Assert.AreEqual(1, history.GetProperty("history").EnumerateArray().Count(item => item.GetProperty("action").GetString() == "collaboration.message.create"));
        Assert.IsFalse(history.GetRawText().Contains("Museum", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Replays_are_atomic_scoped_and_conflicts_never_overwrite()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var another = await host.User("Another", "editor", owner, owner.Trip);
        var request = new { title = "New title", revision = 1, idempotencyKey = "trip-edit" };
        var first = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", editor, request);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var repeated = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", editor, request);
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(2L, (await Host.Body(repeated)).GetProperty("revision").GetInt64());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", editor,
            new { title = "Different payload", revision = 1, idempotencyKey = "trip-edit" })).StatusCode);
        var conflict = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", another,
            new { title = "Stale", revision = 1, idempotencyKey = "stale" });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode, await conflict.Content.ReadAsStringAsync());
        var conflictData = (await Host.Body(conflict)).GetProperty("conflict");
        Assert.AreEqual(1L, conflictData.GetProperty("expectedRevision").GetInt64());
        Assert.AreEqual(2L, conflictData.GetProperty("currentRevision").GetInt64());
        var retry = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", another,
            new { title = "Stale", revision = 1, idempotencyKey = "stale" });
        Assert.AreEqual(conflictData.GetProperty("id").GetString(), (await Host.Body(retry)).GetProperty("conflict").GetProperty("id").GetString());
        Assert.AreEqual("New title", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", viewer: owner))).GetProperty("title").GetString());
        var history = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/audit", owner));
        Assert.AreEqual(1, history.GetProperty("history").EnumerateArray().Count(item => item.GetProperty("action").GetString() == "trip.edit"));
        var conflicts = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/conflicts", owner));
        Assert.AreEqual(1, conflicts.GetProperty("conflicts").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", another,
            new { title = "Explicit retry", revision = 2, idempotencyKey = "fresh" })).StatusCode);
    }

    [TestMethod]
    public async Task Message_replay_and_edits_preserve_revision_and_removed_members_cannot_replay()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var editor = await host.User("Editor", "editor", owner, owner.Trip);
        var key = "message-key";
        var sent = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = "queued", idempotencyKey = key });
        Assert.AreEqual(HttpStatusCode.Created, sent.StatusCode, await sent.Content.ReadAsStringAsync());
        var id = (await Host.Body(sent)).GetProperty("id").GetString()!;
        var again = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = "queued", idempotencyKey = key });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(id, (await Host.Body(again)).GetProperty("id").GetString());
        var changed = await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{id}", editor, new { body = "changed", revision = 1, idempotencyKey = "edit" });
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode, await changed.Content.ReadAsStringAsync());
        Assert.AreEqual(2L, (await Host.Body(changed)).GetProperty("revision").GetInt64());
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{id}", owner,
            new { body = "stale", revision = 1, idempotencyKey = "stale-edit" })).StatusCode);
        var history = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/history", owner));
        Assert.AreEqual(1, history.GetProperty("history").EnumerateArray().Count(item => item.GetProperty("action").GetString() == "collaboration.message.create"));
        Assert.AreEqual(1, history.GetProperty("history").EnumerateArray().Count(item => item.GetProperty("action").GetString() == "collaboration.message.edit"));
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{editor.UserId}", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = "queued", idempotencyKey = key })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/messages/{id}", editor, new { body = "changed", revision = 1, idempotencyKey = "edit" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages/{id}", editor)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/members", owner, new { userId = editor.UserId, role = "viewer" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", editor, new { body = "queued", idempotencyKey = key })).StatusCode);
        var list = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/messages", owner));
        Assert.AreEqual(1, list.GetProperty("messages").GetArrayLength());
        Assert.AreEqual("changed", list.GetProperty("messages")[0].GetProperty("body").GetString());
    }

    [TestMethod]
    public async Task Fake_external_identity_links_only_existing_accounts_and_never_grants_roles()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var member = await host.User("Member", "viewer", owner, owner.Trip);
        var second = await host.User("Second", "editor", owner, (await host.Create(owner)));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Send("POST", "/api/v1/auth/external-identities/link", null, new { provider = "fake", proof = "known" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("POST", "/api/v1/auth/external-identities/link", member, new { provider = "fake", proof = "invalid" })).StatusCode);
        var linked = await host.Send("POST", "/api/v1/auth/external-identities/link", member, new { provider = "fake", proof = "known" });
        Assert.AreEqual(HttpStatusCode.Created, linked.StatusCode, await linked.Content.ReadAsStringAsync());
        Assert.AreEqual(member.UserId, (await Host.Body(linked)).GetProperty("userId").GetString());
        var duplicate = await host.Send("POST", "/api/v1/auth/external-identities/link", member, new { provider = "fake", proof = "known" });
        Assert.AreEqual(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", "/api/v1/auth/external-identities/link", second, new { provider = "fake", proof = "known" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await host.Send("POST", "/api/v1/auth/external-identities/link", member, new { provider = "fake", proof = "different" })).StatusCode);
        var identities = await Host.Body(await host.Send("GET", "/api/v1/auth/external-identities", member));
        Assert.AreEqual("fake", identities.GetProperty("identities")[0].GetProperty("provider").GetString());
        Assert.IsFalse(identities.GetRawText().Contains("known", StringComparison.Ordinal));
        Assert.AreEqual("viewer", (await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", member))).GetProperty("role").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/collaboration", member, new { title = "no", revision = 1 })).StatusCode);
        var third = await host.User("Third", "viewer", owner, owner.Trip);
        Assert.AreEqual(HttpStatusCode.Created, (await host.Send("POST", "/api/v1/auth/external-identities/link", third, new { provider = "fake", proof = "new" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Send("GET", $"/api/v1/trips/{second.Trip}", third)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("DELETE", "/api/v1/auth/external-identities/fake", member)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("GET", $"/api/v1/trips/{owner.Trip}", member)).StatusCode);
        var audit = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/history", owner));
        Assert.IsFalse(audit.GetRawText().Contains("known", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Idempotency_header_and_replayed_conflict_are_visible_without_duplicate_audit()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var sent = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner, new { body = "header" }, "header-key");
        Assert.AreEqual(HttpStatusCode.Created, sent.StatusCode);
        var again = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner, new { body = "header" }, "header-key");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var mismatch = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner, new { body = "header", idempotencyKey = "other" }, "header-key");
        Assert.AreEqual(HttpStatusCode.BadRequest, mismatch.StatusCode);
        var conflict = await host.Send("POST", $"/api/v1/trips/{owner.Trip}/messages", owner, new { body = "header", revision = 9, idempotencyKey = "conflict" });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.AreEqual(1L, (await Host.Body(conflict)).GetProperty("conflict").GetProperty("currentRevision").GetInt64());
        var conflicts = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/conflicts", owner));
        Assert.AreEqual(1, conflicts.GetProperty("conflicts").GetArrayLength());
    }

    [TestMethod]
    public async Task Concurrent_edit_attempts_produce_exactly_one_winner_and_one_visible_conflict()
    {
        await using var host = await Host.Start();
        var owner = await host.Bootstrap();
        var first = await host.User("First", "editor", owner, owner.Trip);
        var second = await host.User("Second", "editor", owner, owner.Trip);
        var requests = await Task.WhenAll(
            host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/revision", first, new { title = "First", revision = 1, idempotencyKey = "concurrent" }),
            host.Send("PATCH", $"/api/v1/trips/{owner.Trip}/revision", second, new { title = "Second", revision = 1, idempotencyKey = "concurrent" }));
        Assert.AreEqual(1, requests.Count(item => item.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, requests.Count(item => item.StatusCode == HttpStatusCode.Conflict));
        var trip = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}", owner));
        Assert.AreEqual(2L, trip.GetProperty("revision").GetInt64());
        var winner = requests.Single(item => item.IsSuccessStatusCode);
        Assert.AreEqual((await Host.Body(winner)).GetProperty("title").GetString(), trip.GetProperty("title").GetString());
        var conflicts = await Host.Body(await host.Send("GET", $"/api/v1/trips/{owner.Trip}/collaboration/conflicts", owner));
        Assert.AreEqual(1, conflicts.GetProperty("conflicts").GetArrayLength());
    }

    private sealed class FakeIdentity : IExternalIdentityProvider
    {
        public Task<ExternalIdentity?> VerifyAsync(string provider, string proof, CancellationToken token) =>
            Task.FromResult(provider == "fake" && proof is "known" or "different" or "new" ? new ExternalIdentity(provider, "subject-" + proof) : null);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        private Host(WebApplication app) { this.app = app; client = app.GetTestClient(); }
        public static async Task<Host> Start()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001", ["Travel:AllowedOrigins:0"] = "https://travel.test" });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.AddSingleton<IExternalIdentityProvider, FakeIdentity>();
            var gateway = new TestGateway();
            await gateway.Query(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "migrations", "0004_m04.sql")), [], default);
            builder.Services.RemoveAll<IWorkerGateway>(); builder.Services.AddSingleton<IWorkerGateway>(gateway);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app);
        }
        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Owner", tripSlug = "owner", tripTitle = "Owner trip" }, bootstrap: true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }
        public async Task<Session> User(string name, string role, Session owner, string trip)
        {
            var invite = await Body(await Send("POST", "/api/v1/auth/invites", owner, new { tripId = trip, role }));
            var response = await Send("POST", "/api/v1/auth/accept-invite", null, new { token = invite.GetProperty("token").GetString(), displayName = name });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var session = SessionFrom(await Body(response), response);
            return session with { Trip = trip };
        }
        public async Task<string> Create(Session owner)
        {
            const string slug = "other-trip";
            var response = await Send("POST", "/api/v1/trips", owner, new { title = "Other trip", slug });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            return (await Body(response)).GetProperty("id").GetString()!;
        }
        public async Task<HttpResponseMessage> Send(string method, string path, Session? viewer = null, object? body = null, string? key = null, bool bootstrap = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (viewer is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={viewer.Token}; {Http.CsrfCookie}={viewer.Csrf}");
                request.Headers.Add(Http.CsrfHeader, viewer.Csrf);
            }
            if (key is not null) request.Headers.Add("Idempotency-Key", key);
            request.Headers.Add("Origin", "https://travel.test");
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-bootstrap-secret-for-test-only-0001");
            return await client.SendAsync(request);
        }
        public static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("userId").GetString()!, body.GetProperty("csrfToken").GetString()!,
                cookie.Split(';')[0].Split('=', 2)[1], body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }
        public async ValueTask DisposeAsync() { client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }
    private sealed record Session(string UserId, string Csrf, string Token, string Trip);
}
