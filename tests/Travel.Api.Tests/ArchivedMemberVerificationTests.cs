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
public sealed class ArchivedMemberVerificationTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Archived_entries_are_member_scoped_and_owner_operations_are_not_granted_to_viewers(bool cosmos)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other-trip");
        var viewer = await host.User("Synthetic viewer", "viewer", owner, owner.Trip);
        var editor = await host.User("Synthetic editor", "editor", owner, owner.Trip);
        var outsider = await host.User("Synthetic outsider", "viewer", owner, other);
        await host.Denied("GET", $"{host.Path(owner.Trip)}/archive/memories", owner, HttpStatusCode.Conflict);
        await host.Denied("GET", $"{host.Path(owner.Trip)}/archive/lessons", viewer, HttpStatusCode.Conflict);
        var memory = await host.Entry(owner, owner.Trip, "memories", "Synthetic memory", "Shared memory fixture");
        var lesson = await host.Entry(editor, owner.Trip, "lessons", "Synthetic lesson", "Shared lesson fixture");
        await host.Entry(owner, other, "memories", "Other trip memory", "Other trip memory fixture");
        await host.Entry(owner, other, "lessons", "Other trip lesson", "Other trip lesson fixture");
        await host.Denied("POST", $"{host.Path(owner.Trip)}/archive", viewer, HttpStatusCode.Forbidden);
        await host.Denied("POST", $"{host.Path(owner.Trip)}/archive", editor, HttpStatusCode.Forbidden);
        await host.Denied("POST", $"{host.Path(owner.Trip)}/archive", outsider, HttpStatusCode.NotFound);
        await host.Denied("POST", $"{host.Path(owner.Trip)}/memories", viewer, HttpStatusCode.Forbidden, new { title = "Denied", body = "Denied" });
        await host.Denied("POST", $"{host.Path(owner.Trip)}/lessons", viewer, HttpStatusCode.Forbidden, new { title = "Denied", body = "Denied" });
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"{host.Path(owner.Trip)}/archive", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"{host.Path(other)}/archive", owner)).StatusCode);
        var archivedTrip = await host.Read(viewer, host.Path(owner.Trip));
        var archivedAt = archivedTrip.GetProperty("archivedAt").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(archivedAt));
        var renamed = await host.Read(editor, $"{host.Path(owner.Trip)}/collaboration", "PATCH",
            new { title = "Synthetic archived title", revision = archivedTrip.GetProperty("revision").GetInt64(), idempotencyKey = "synthetic-archive-title" });
        Assert.AreEqual(archivedAt, renamed.GetProperty("archivedAt").GetString());
        Assert.AreEqual(archivedAt, (await host.Read(viewer, host.Path(owner.Trip))).GetProperty("archivedAt").GetString());
        var content = await host.Read(editor, $"{host.Path(owner.Trip)}/content", "PATCH",
            new { title = "Synthetic archived content", revision = renamed.GetProperty("revision").GetInt64() });
        Assert.AreEqual(archivedAt, content.GetProperty("archivedAt").GetString());
        Assert.AreEqual(archivedAt, (await host.Read(viewer, $"{host.Path(owner.Trip)}/details")).GetProperty("archivedAt").GetString());

        foreach (var member in new[] { viewer, editor })
        {
            await host.AssertEntries(member, owner.Trip, "memories", memory);
            await host.AssertEntries(member, owner.Trip, "lessons", lesson);
            var archive = await host.Read(member, $"{host.Path(owner.Trip)}/archive");
            Assert.AreEqual(owner.Trip, archive.GetProperty("tripId").GetString());
            Assert.AreEqual(memory, archive.GetProperty("memories")[0].GetProperty("id").GetString());
            Assert.AreEqual(lesson, archive.GetProperty("lessons")[0].GetProperty("id").GetString());
            await host.Denied("GET", $"{host.Path(owner.Trip)}/archive/export", member, HttpStatusCode.Forbidden);
            await host.Denied("POST", $"{host.Path(owner.Trip)}/archive/restore", member, HttpStatusCode.Forbidden);
            await host.Denied("POST", $"{host.Path(owner.Trip)}/restore", member, HttpStatusCode.Forbidden);
            await host.Denied("POST", $"{host.Path(owner.Trip)}/archive", member, HttpStatusCode.Forbidden);
        }

        await host.Denied("GET", $"{host.Path(owner.Trip)}/archive", outsider, HttpStatusCode.NotFound);
        foreach (var suffix in new[] { "archive/memories", "archive/lessons", "archive/export", "memories", "lessons" })
            await host.Denied("GET", $"{host.Path(owner.Trip)}/{suffix}", outsider, HttpStatusCode.NotFound);
        await host.Denied("POST", $"{host.Path(owner.Trip)}/archive/restore", outsider, HttpStatusCode.NotFound);
        await host.Denied("POST", $"{host.Path(owner.Trip)}/restore", outsider, HttpStatusCode.NotFound);
        await host.Denied("GET", $"{host.Path(owner.Trip)}/archive/memories", null, HttpStatusCode.Unauthorized);

        var exported = await host.Read(owner, $"{host.Path(owner.Trip)}/archive/export");
        Assert.AreEqual("travel-trip-archive", exported.GetProperty("format").GetString());
        Assert.AreEqual(memory, exported.GetProperty("memories")[0].GetProperty("id").GetString());
        Assert.AreEqual(lesson, exported.GetProperty("lessons")[0].GetProperty("id").GetString());
        Assert.IsFalse(exported.GetRawText().Contains("Other trip", StringComparison.Ordinal));
        var otherExport = await host.Read(owner, $"{host.Path(other)}/archive/export");
        Assert.AreEqual("Other trip memory fixture", otherExport.GetProperty("memories")[0].GetProperty("body").GetString());
        Assert.AreEqual("Other trip lesson fixture", otherExport.GetProperty("lessons")[0].GetProperty("body").GetString());
        Assert.IsFalse(otherExport.GetRawText().Contains("Shared", StringComparison.Ordinal));
        var outsiderArchive = await host.Read(outsider, $"{host.Path(other)}/archive");
        Assert.AreEqual("Other trip memory fixture", outsiderArchive.GetProperty("memories")[0].GetProperty("body").GetString());
        await host.Denied("GET", $"{host.Path(other)}/archive/memories", viewer, HttpStatusCode.NotFound);

        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"{host.Path(owner.Trip)}/archive/restore", owner)).StatusCode);
        var restored = await host.Read(viewer, host.Path(owner.Trip));
        Assert.AreEqual(JsonValueKind.Null, restored.GetProperty("archivedAt").ValueKind);
        var restoredContent = await host.Read(editor, $"{host.Path(owner.Trip)}/content", "PATCH",
            new { title = "Synthetic restored content", revision = restored.GetProperty("revision").GetInt64() });
        Assert.AreEqual(JsonValueKind.Null, restoredContent.GetProperty("archivedAt").ValueKind);
        await host.AssertEntries(viewer, owner.Trip, "memories", memory, false);
        await host.AssertEntries(viewer, owner.Trip, "lessons", lesson, false);
        await host.Denied("GET", $"{host.Path(owner.Trip)}/archive/memories", viewer, HttpStatusCode.Conflict);
        await host.Denied("GET", $"{host.Path(owner.Trip)}/archive/lessons", viewer, HttpStatusCode.Conflict);
    }

    [TestMethod]
    [DataRow(false, "viewer")]
    [DataRow(true, "viewer")]
    [DataRow(false, "editor")]
    [DataRow(true, "editor")]
    public async Task Revoked_members_are_denied_on_the_next_request_without_losing_another_trip(bool cosmos, string role)
    {
        await using var host = await Host.Start(cosmos);
        var owner = await host.Bootstrap();
        var other = await host.Create(owner, "other-trip");
        var member = await host.User("Synthetic member", role, owner, owner.Trip);
        var memberOther = await host.Send("POST", $"{host.Path(other)}/members", owner, new { userId = member.UserId, role });
        Assert.AreEqual(HttpStatusCode.Accepted, memberOther.StatusCode, await memberOther.Content.ReadAsStringAsync());
        var invitation = (await memberOther.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        member = await host.Accept(member, invitation!);
        var memory = await host.Entry(role == "editor" ? member : owner, owner.Trip, "memories", "Synthetic memory", "Shared memory fixture");
        var lesson = await host.Entry(owner, owner.Trip, "lessons", "Synthetic lesson", "Shared lesson fixture");
        var otherMemory = await host.Entry(owner, other, "memories", "Other memory", "Other memory fixture");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"{host.Path(owner.Trip)}/archive", owner)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await host.Send("POST", $"{host.Path(other)}/archive", owner)).StatusCode);
        await host.AssertEntries(member, owner.Trip, "memories", memory);
        await host.AssertEntries(member, owner.Trip, "lessons", lesson);
        await host.AssertEntries(member, other, "memories", otherMemory);

        var removed = await host.Send("DELETE", $"{host.Path(owner.Trip)}/members/{member.UserId}", owner);
        Assert.AreEqual(HttpStatusCode.OK, removed.StatusCode, await removed.Content.ReadAsStringAsync());
        await host.Denied("GET", $"{host.Path(owner.Trip)}/archive/memories", member, HttpStatusCode.NotFound);
        await host.Denied("GET", $"{host.Path(owner.Trip)}/archive/lessons", member, HttpStatusCode.NotFound);
        await host.Denied("GET", $"{host.Path(owner.Trip)}/archive", member, HttpStatusCode.NotFound);
        await host.Denied("GET", $"{host.Path(owner.Trip)}/archive/export", member, HttpStatusCode.NotFound);
        await host.Denied("GET", $"{host.Path(owner.Trip)}/memories", member, HttpStatusCode.NotFound);
        await host.Denied("GET", $"{host.Path(owner.Trip)}/lessons", member, HttpStatusCode.NotFound);
        await host.Denied("POST", $"{host.Path(owner.Trip)}/archive", member, HttpStatusCode.NotFound);
        await host.Denied("POST", $"{host.Path(owner.Trip)}/archive/restore", member, HttpStatusCode.NotFound);
        await host.Denied("POST", $"{host.Path(owner.Trip)}/restore", member, HttpStatusCode.NotFound);
        await host.Denied("POST", $"{host.Path(owner.Trip)}/memories", member, HttpStatusCode.NotFound, new { title = "Denied", body = "Denied" });
        await host.Denied("POST", $"{host.Path(owner.Trip)}/lessons", member, HttpStatusCode.NotFound, new { title = "Denied", body = "Denied" });
        await host.AssertEntries(member, other, "memories", otherMemory);
        await host.AssertEntries(owner, owner.Trip, "memories", memory);
        await host.AssertEntries(owner, owner.Trip, "lessons", lesson);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpClient client;
        private readonly TestGateway? sqlite;
        private Host(WebApplication app, TestGateway? sqlite) { this.app = app; client = app.GetTestClient(); this.sqlite = sqlite; }

        public static async Task<Host> Start(bool cosmos)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = "synthetic-bootstrap-secret-for-test-only-0001",
                ["Travel:AllowedOrigins:0"] = "https://travel.test",
                ["Travel:ReminderSchedulingSeconds"] = "0"
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            TestGateway? sqlite = cosmos ? null : new TestGateway();
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(sqlite is not null ? sqlite : new CosmosGateway(new CosmosGatewayTests.FakeCosmosStore()));
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton<TimeProvider>(new TestClock());
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new Host(app, sqlite);
        }

        public string Path(string trip) => $"/api/v1/trips/{trip}";

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap", null, new { displayName = "Synthetic owner", tripSlug = "owner", tripTitle = "Owner trip" }, true);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }

        public async Task<string> Create(Session owner, string slug)
        {
            var response = await Send("POST", "/api/v1/trips", owner, new { title = slug, slug });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return (await Body(response)).GetProperty("id").GetString()!;
        }

        public async Task<Session> User(string name, string role, Session owner, string trip)
        {
            var invite = await Read(owner, "/api/v1/auth/invites", "POST", new { tripId = trip, role });
            var response = await Send("POST", "/api/v1/auth/accept-invite", null, new { token = invite.GetProperty("token").GetString(), displayName = name });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            return SessionFrom(await Body(response), response);
        }

        public async Task<Session> Accept(Session actor, string token)
        {
            var response = await Send("POST", "/api/v1/auth/accept-invite", actor, new { token, consent = true });
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var body = await Body(response);
            return response.Headers.Contains("Set-Cookie") ? SessionFrom(body, response) : actor;
        }

        public async Task<string> Entry(Session actor, string trip, string kind, string title, string body)
        {
            var response = await Send("POST", $"{Path(trip)}/{kind}", actor, new { title, body });
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            var entry = await Body(response);
            Assert.AreEqual(title, entry.GetProperty("title").GetString());
            Assert.AreEqual(body, entry.GetProperty("body").GetString());
            return entry.GetProperty("id").GetString()!;
        }

        public async Task<JsonElement> Read(Session actor, string path, string method = "GET", object? body = null)
        {
            var response = await Send(method, path, actor, body);
            Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await Body(response);
        }

        public async Task AssertEntries(Session actor, string trip, string kind, string id, bool archived = true)
        {
            var result = await Read(actor, $"{Path(trip)}/{(archived ? "archive/" : "")}{kind}");
            var entries = result.GetProperty(kind).EnumerateArray().ToArray();
            Assert.HasCount(1, entries);
            Assert.AreEqual(id, entries[0].GetProperty("id").GetString());
            Assert.AreEqual(kind == "memories" ? "memory" : "lesson", entries[0].GetProperty("kind").GetString());
            Assert.IsFalse(entries[0].TryGetProperty("tripId", out _));
        }

        public async Task Denied(string method, string path, Session? actor, HttpStatusCode expected, object? body = null)
        {
            var response = await Send(method, path, actor, body);
            Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync());
            var raw = await response.Content.ReadAsStringAsync();
            Assert.IsFalse(raw.Contains("Shared", StringComparison.Ordinal));
            Assert.IsFalse(raw.Contains("Other trip", StringComparison.Ordinal));
            if (expected is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized)
                Assert.AreEqual(expected == HttpStatusCode.Forbidden ? "forbidden" : expected == HttpStatusCode.NotFound ? "not_found" : "unauthorized",
                    JsonDocument.Parse(raw).RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? actor, object? body = null, bool bootstrap = false)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (actor is not null)
            {
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={actor.Token}; {Http.CsrfCookie}={actor.Csrf}");
                request.Headers.Add(Http.CsrfHeader, actor.Csrf);
            }
            request.Headers.Add("Origin", "https://travel.test");
            if (bootstrap) request.Headers.Add(Http.BootstrapHeader, "synthetic-bootstrap-secret-for-test-only-0001");
            return await client.SendAsync(request);
        }

        private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
        private static Session SessionFrom(JsonElement body, HttpResponseMessage response)
        {
            var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
            return new(body.GetProperty("userId").GetString()!, body.GetProperty("csrfToken").GetString()!, cookie.Split(';')[0].Split('=', 2)[1],
                body.TryGetProperty("tripId", out var trip) ? trip.GetString() ?? "" : "");
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            sqlite?.Dispose();
        }
    }

    private sealed record Session(string UserId, string Csrf, string Token, string Trip);
}
