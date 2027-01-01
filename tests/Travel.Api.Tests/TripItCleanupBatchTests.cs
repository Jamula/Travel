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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItCleanupBatchTests
{
    private const string Origin = "https://travel.test";
    private const string Secret = "synthetic-cleanup-bootstrap-test-only";

    [TestMethod]
    public async Task Postcommit_cleanup_failure_preserves_membership_and_invite_session_cookie()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var next = await factory.Member(owner, "owner");
        for (var index = 0; index < 80; index++) await factory.Draft(owner, index);
        var invitation = await factory.Send("POST", "/api/v1/auth/invites", next,
            new { tripId = owner.Trip, role = "viewer", targetUserId = owner.User });
        Assert.AreEqual(HttpStatusCode.Created, invitation.StatusCode);
        var inviteToken = (await Body(invitation)).GetProperty("token").GetString();
        factory.Gateway.Fail = Statement("DeleteOwnerState");
        var accepted = await factory.Send("POST", "/api/v1/auth/accept-invite", owner, new { token = inviteToken });
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        var cookie = accepted.Headers.GetValues("Set-Cookie").Single(header => header.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal));
        Assert.AreEqual(owner.Token, cookie.Split(';')[0].Split('=', 2)[1]);
        var session = await factory.Send("GET", "/api/v1/auth/session", cookie: cookie.Split(';')[0]);
        Assert.AreEqual(HttpStatusCode.OK, session.StatusCode);
        Assert.AreEqual(owner.User, (await Body(session)).GetProperty("userId").GetString());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await factory.Send("POST", "/api/v1/auth/accept-invite", owner, new { token = inviteToken })).StatusCode);
        Assert.AreEqual("viewer", await factory.Role(owner.Trip, owner.User));
        Assert.AreEqual(1, await factory.Count("tripit_cleanup"));

        factory.Gateway.Fail = null;
        await TripItCleanupService.Drain(factory.Gateway, NullLogger.Instance, default);
        Assert.AreEqual(0, await factory.Count("tripit_cleanup"));
        Assert.AreEqual(0, await factory.Count("tripit_drafts"));
    }

    [TestMethod]
    public async Task Legacy_and_multitrip_membership_do_not_surface_postcommit_cleanup_errors()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        var member = await factory.Member(owner, "editor");
        factory.Gateway.Fail = Statement("DeleteOwnerState");
        var context = new DefaultHttpContext { RequestServices = factory.Services };
        context.Items[typeof(Principal)] = new Principal(owner.User, owner.SessionId, "", true);
        var service = factory.Services.GetRequiredService<AccessService>();
        var changed = await service.ChangeMember(owner.Trip, member.User, new MemberRequest("viewer"), context, default);
        await changed.ExecuteAsync(context);
        Assert.AreEqual(200, context.Response.StatusCode);
        Assert.AreEqual("viewer", await factory.Role(owner.Trip, member.User));
        var removed = new DefaultHttpContext { RequestServices = factory.Services };
        removed.Items[typeof(Principal)] = new Principal(owner.User, owner.SessionId, "", true);
        await (await service.RemoveMember(owner.Trip, member.User, removed, default)).ExecuteAsync(removed);
        Assert.AreEqual(200, removed.Response.StatusCode);
        Assert.AreEqual("", await factory.Role(owner.Trip, member.User));

        var another = await factory.Member(owner, "editor");
        var multi = await factory.Send("PUT", $"/api/v1/trips/{owner.Trip}/members/{another.User}", owner, new { role = "viewer" });
        Assert.AreEqual(HttpStatusCode.OK, multi.StatusCode, await multi.Content.ReadAsStringAsync());
        Assert.AreEqual("viewer", await factory.Role(owner.Trip, another.User));
        var multiRemove = await factory.Send("DELETE", $"/api/v1/trips/{owner.Trip}/members/{another.User}", owner);
        Assert.AreEqual(HttpStatusCode.OK, multiRemove.StatusCode, await multiRemove.Content.ReadAsStringAsync());
        Assert.AreEqual("", await factory.Role(owner.Trip, another.User));
    }

    [TestMethod]
    public async Task Cleanup_worker_bounds_each_owner_and_retries_failed_markers()
    {
        var gateway = new CleanupGateway();
        var owner = TokenService.NewId();
        var other = TokenService.NewId();
        gateway.Pending = [owner, other];
        gateway.Failing = owner;
        await TripItCleanupService.Drain(gateway, NullLogger.Instance, default);
        Assert.AreEqual(1, gateway.Calls[owner]);
        Assert.AreEqual(10, gateway.Calls[other]);

        gateway.Failing = null;
        gateway.Calls.Clear();
        gateway.Remaining[owner] = 2;
        gateway.Remaining[other] = 0;
        await TripItCleanupService.Drain(gateway, NullLogger.Instance, default);
        Assert.AreEqual(3, gateway.Calls[owner]);
        Assert.AreEqual(1, gateway.Calls[other]);
        CollectionAssert.AreEquivalent(new[] { owner, other }, gateway.Parameters.Select(value => value.Owner).Distinct().ToArray());
        Assert.IsTrue(gateway.Parameters.All(value => value.Trip == "trip" && value.Generation == 7));
    }

    [TestMethod]
    public async Task Drain_contains_unavailable_pending_cleanup_query_failure()
    {
        var gateway = new CleanupGateway { PendingException = new DataUnavailableException() };

        await TripItCleanupService.Drain(gateway, NullLogger.Instance, default);

        Assert.AreEqual(1, gateway.PendingQueryCount);
        Assert.AreEqual(0, gateway.Calls.Count);
    }

    [TestMethod]
    public async Task Drain_contains_unexpected_pending_cleanup_query_failure()
    {
        var gateway = new CleanupGateway { PendingException = new InvalidOperationException("synthetic query failure") };

        await TripItCleanupService.Drain(gateway, NullLogger.Instance, default);

        Assert.AreEqual(1, gateway.PendingQueryCount);
        Assert.AreEqual(0, gateway.Calls.Count);
    }

    [TestMethod]
    public async Task Drain_rethrows_cancellation_from_pending_cleanup_query()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var gateway = new CleanupGateway { CancelPendingQuery = true };

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() =>
            TripItCleanupService.Drain(gateway, NullLogger.Instance, cancellation.Token));

        Assert.AreEqual(1, gateway.PendingQueryCount);
        Assert.AreEqual(0, gateway.Calls.Count);
    }

    [TestMethod]
    public async Task Drain_stops_only_the_failing_owner_after_an_unexpected_cleanup_error()
    {
        var failed = TokenService.NewId();
        var succeeds = TokenService.NewId();
        var gateway = new CleanupGateway
        {
            Pending = [failed, succeeds],
            CleanupErrorOwner = failed,
            CleanupError = new InvalidOperationException("synthetic cleanup failure")
        };
        gateway.Remaining[succeeds] = 0;

        await TripItCleanupService.Drain(gateway, NullLogger.Instance, default);

        Assert.AreEqual(1, gateway.Calls[failed]);
        Assert.AreEqual(1, gateway.Calls[succeeds]);
        CollectionAssert.AreEqual(new[] { failed, succeeds }, gateway.Parameters.Select(value => value.Owner).ToArray());
    }

    [TestMethod]
    public async Task Cleanup_worker_without_scoped_services_drains_on_timer_tick()
    {
        var owner = TokenService.NewId();
        var gateway = new CleanupGateway { Pending = [owner] };
        gateway.Remaining[owner] = 0;
        var clock = new ManualClock();
        var options = Options.Create(new TravelOptions());
        using var service = new TripItCleanupService(gateway, options, NullLogger<TripItCleanupService>.Instance, clock);
        await service.StartAsync(default);

        try
        {
            await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Tick();
            await gateway.CleanupFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(1, gateway.PendingQueryCount);
            Assert.AreEqual(1, gateway.Calls[owner]);
        }
        finally
        {
            await service.StopAsync(default);
        }
    }

    [TestMethod]
    public async Task Revocation_drains_older_drafts_in_bounded_batches_and_preserves_the_marker()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        for (var index = 0; index < 130; index++) await factory.Draft(owner, index);
        var response = await factory.Send("DELETE", $"/api/v1/trips/{owner.Trip}/integrations/tripit/authorization", owner);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.IsTrue((await Body(response)).GetProperty("revoked").GetBoolean());
        Assert.AreEqual(30, await factory.Count("tripit_drafts"));
        Assert.AreEqual(1, await factory.Count("tripit_cleanup"));
        Assert.AreEqual(1L, (await factory.Query(Statement("Generation"), [owner.Trip, owner.User])).First!.Value.Number("generation"));

        await TripItCleanupService.Drain(factory.Gateway, NullLogger.Instance, default);
        Assert.AreEqual(0, await factory.Count("tripit_drafts"));
        Assert.AreEqual(0, await factory.Count("tripit_cleanup"));
    }

    [TestMethod]
    public async Task Draft_deletion_rejects_stale_ownership_generation_and_remains_idempotent()
    {
        await using var factory = await Factory.Start();
        var owner = await factory.Bootstrap();
        await factory.Draft(owner, 1);
        await factory.Query("INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES(?,?,1)", [owner.Trip, owner.User]);
        var stale = await factory.Query(Statement("DeleteDraft"), [owner.Trip, owner.User, "1", 0, owner.Trip, owner.User, owner.Trip, owner.User, 0]);
        Assert.AreEqual(0, stale.Rows.Count);
        Assert.AreEqual(1, await factory.Count("tripit_drafts"));
        var response = await factory.Send("DELETE", $"/api/v1/trips/{owner.Trip}/integrations/tripit/drafts/1", owner);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        var missing = await factory.Send("DELETE", $"/api/v1/trips/{owner.Trip}/integrations/tripit/drafts/999", owner);
        Assert.AreEqual(HttpStatusCode.OK, missing.StatusCode);
    }

    [TestMethod]
    public async Task Hosted_cleanup_retries_protected_provider_revocations_for_the_worker_gateway()
    {
        var gateway = new CleanupGateway();
        var clock = new ManualClock();
        var options = Options.Create(new TravelOptions
        {
            DataProvider = "worker",
            TripIt = new()
            {
                Enabled = true, ConsumerKey = "synthetic", ConsumerSecret = "synthetic-secret",
                TokenProtectionKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", RevocationUrl = "https://api.tripit.com/oauth/revoke"
            }
        });
        var protection = typeof(TripItClient).Assembly.GetType("Travel.Api.TripItProtection")!;
        var encrypt = protection.GetMethod("Encrypt", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var key = options.Value.TripIt.TokenProtectionKey!;
        gateway.Revocation = JsonSerializer.SerializeToElement(new
        {
            id = "retry", credential_id = "credential",
            token = (string)encrypt.Invoke(null, [key, "synthetic-token", "credential:token"])!,
            secret = (string)encrypt.Invoke(null, [key, "synthetic-secret", "credential:secret"])!
        });
        var handler = new RevocationHandler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var services = new ServiceCollection().AddSingleton(new TripItClient(client, options, clock)).BuildServiceProvider();
        using var service = new TripItCleanupService(gateway, options, NullLogger<TripItCleanupService>.Instance, clock,
            services.GetRequiredService<IServiceScopeFactory>());
        await service.StartAsync(default);
        try
        {
            await clock.Created.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Tick();
            await gateway.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual("retry", gateway.FinishedId);
            Assert.AreEqual("/oauth/revoke", handler.Path);
            Assert.IsTrue(handler.Authorization?.Contains("oauth_token=\"synthetic-token\"", StringComparison.Ordinal) == true);
            Assert.IsTrue(gateway.CleanupQueried);
        }
        finally { await service.StopAsync(default); }
    }

    private static string Statement(string name) => (string)typeof(TripItClient).Assembly.GetType("Travel.Api.Data.TripItSql")!
        .GetField(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetRawConstantValue()!;
    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed class Factory(WebApplication app, FaultGateway gateway, HttpClient client) : IAsyncDisposable
    {
        public FaultGateway Gateway => gateway;
        public IServiceProvider Services => app.Services;

        public static async Task<Factory> Start()
        {
            var gateway = new FaultGateway(new TestGateway());
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ApplicationName = typeof(Api).Assembly.GetName().Name });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Travel:BootstrapSecret"] = Secret, ["Travel:AllowedOrigins:0"] = Origin
            });
            builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
            builder.Services.RemoveAll<IWorkerGateway>();
            builder.Services.AddSingleton<IWorkerGateway>(gateway);
            var app = builder.Build();
            app.UseTravelApi();
            await app.StartAsync();
            return new(app, gateway, app.GetTestClient());
        }

        public async Task<Session> Bootstrap()
        {
            var response = await Send("POST", "/api/v1/auth/bootstrap",
                body: new { displayName = "Synthetic owner", tripTitle = "Synthetic trip", tripSlug = "synthetic" }, secret: Secret);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            return await Auth(response);
        }

        public async Task<Session> Member(Session owner, string role)
        {
            var invite = await Send("POST", "/api/v1/auth/invites", owner, new { tripId = owner.Trip, role });
            var redeemed = await Send("POST", "/api/v1/auth/accept-invite",
                body: new { token = (await Body(invite)).GetProperty("token").GetString(), displayName = "Synthetic " + role });
            return await Auth(redeemed);
        }

        public async Task<HttpResponseMessage> Send(string method, string path, Session? session = null, object? body = null, string? secret = null, string? cookie = null)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (session is not null)
            {
                request.Headers.Add("Origin", Origin);
                request.Headers.Add("Cookie", $"{Http.SessionCookie}={session.Token}; {Http.CsrfCookie}={session.Csrf}");
                request.Headers.Add(Http.CsrfHeader, session.Csrf);
            }
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (secret is not null) request.Headers.Add(Http.BootstrapHeader, secret);
            return await client.SendAsync(request);
        }

        public Task<QueryResult> Query(string sql, object?[] args) => gateway.Query(sql, args, default);
        public async Task<int> Count(string table) => (int)(await Query("SELECT COUNT(*) AS count FROM " + table, [])).First!.Value.Number("count");
        public async Task<string> Role(string trip, string user) => (await Query(Sql.Member, [trip, user])).First?.Text("role") ?? "";
        public Task Draft(Session owner, int index) => Query("INSERT INTO tripit_drafts(id,trip_id,owner_id,provider_trip_id,payload,created_at,updated_at,generation) VALUES(?,?,?,?,?,?,?,?)",
            ["draft-" + index, owner.Trip, owner.User, index.ToString(), "{}", "2026-12-21T00:00:00Z", "2026-12-21T00:00:00Z", 0]);

        private static async Task<Session> Auth(HttpResponseMessage response)
        {
            var body = await Body(response);
            return new(body.GetProperty("userId").GetString()!, body.GetProperty("sessionId").GetString()!, body.GetProperty("tripId").GetString()!,
                response.Headers.GetValues("Set-Cookie").Single(header => header.StartsWith(Http.SessionCookie + "=", StringComparison.Ordinal))
                    .Split(';')[0].Split('=', 2)[1], body.GetProperty("csrfToken").GetString()!);
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
            gateway.Dispose();
        }
    }

    private sealed record Session(string User, string SessionId, string Trip, string Token, string Csrf);

    private sealed class FaultGateway(TestGateway inner) : IWorkerGateway, IDisposable
    {
        public string? Fail { get; set; }
        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token) =>
            sql == Fail ? Task.FromException<QueryResult>(new DataUnavailableException()) : inner.Query(sql, parameters, token);
        public Task<bool> Health(CancellationToken token) => inner.Health(token);
        public Task<bool> DocumentExists(string key, CancellationToken token) => inner.DocumentExists(key, token);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => inner.GetDocument(key, token);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => inner.PutDocument(key, content, token);
        public void Dispose() => inner.Dispose();
    }

    private sealed class CleanupGateway : IWorkerGateway
    {
        public string[] Pending { get; set; } = [];
        public string? Failing { get; set; }
        public Exception? PendingException { get; set; }
        public bool CancelPendingQuery { get; set; }
        public int PendingQueryCount { get; private set; }
        public string? CleanupErrorOwner { get; set; }
        public Exception? CleanupError { get; set; }
        public Dictionary<string, int> Calls { get; } = [];
        public Dictionary<string, int> Remaining { get; } = [];
        public List<(string Trip, string Owner, long Generation)> Parameters { get; } = [];
        public JsonElement? Revocation { get; set; }
        public TaskCompletionSource CleanupFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? FinishedId { get; private set; }
        public bool CleanupQueried { get; private set; }
        public Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token)
        {
            if (sql == Statement("PendingCleanup"))
            {
                PendingQueryCount++;
                if (PendingException is not null) return Task.FromException<QueryResult>(PendingException);
                if (CancelPendingQuery) return Task.FromCanceled<QueryResult>(token);
                CleanupQueried = true;
                return Task.FromResult(new QueryResult(Pending.Select(owner => JsonSerializer.SerializeToElement(new { trip_id = "trip", owner_id = owner, generation = 7 })).ToArray()));
            }
            if (sql == Statement("PendingRevocations"))
                return Task.FromResult(new QueryResult(Revocation is { } row ? [row] : []));
            if (sql == Statement("FinishRevocation"))
            {
                FinishedId = (string)parameters[0]!;
                Finished.TrySetResult();
                return Task.FromResult(new QueryResult([]));
            }
            if (sql != Statement("CleanupOwner")) return Task.FromResult(new QueryResult([]));
            var target = (string)parameters[1]!;
            Calls[target] = Calls.GetValueOrDefault(target) + 1;
            Parameters.Add(((string)parameters[0]!, target, (long)parameters[2]!));
            if (target == CleanupErrorOwner && CleanupError is not null) throw CleanupError;
            if (target == Failing) throw new DataUnavailableException();
            var remaining = Remaining.GetValueOrDefault(target, 50);
            Remaining[target] = Math.Max(0, remaining - 1);
            CleanupFinished.TrySetResult();
            return Task.FromResult(new QueryResult(remaining == 0 ? [] : [JsonSerializer.SerializeToElement(new { id = "synthetic" })]));
        }
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<bool> DocumentExists(string key, CancellationToken token) => Task.FromResult(false);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => Task.FromResult<byte[]?>(null);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class RevocationHandler : HttpMessageHandler
    {
        public string? Path { get; private set; }
        public string? Authorization { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Path = request.RequestUri?.AbsolutePath;
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") });
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private ManualTimer? timer;
        public TaskCompletionSource Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Tick() => timer!.Fire();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            timer = new ManualTimer(callback, state);
            Created.TrySetResult();
            return timer;
        }
        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool disposed;
            public void Fire() { if (!disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !disposed;
            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
