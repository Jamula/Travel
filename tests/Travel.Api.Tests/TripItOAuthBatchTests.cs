using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItOAuthBatchTests
{
    private const string Protection = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    [TestMethod]
    public async Task Provider_stream_io_failure_is_sanitized()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new TravelOptions { TripIt = new() { Enabled = true, ConsumerKey = "consumer", ConsumerSecret = "secret" } });
        using var http = new HttpClient(new FailingStreamHandler());
        var client = new TripItClient(http, options, TimeProvider.System);
        var error = await Assert.ThrowsExactlyAsync<TripItException>(() => client.GetTrip("100", new("synthetic", "synthetic"), default));
        Assert.AreEqual(HttpStatusCode.BadGateway, error.Status);
        Assert.AreEqual("tripit_unavailable", error.Code);
    }

    private sealed class FailingStreamHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new FailingStream()) });
    }

    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("private-provider-sentinel");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("private-provider-sentinel");
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Ownership_loss_in_flight_retires_access_even_when_member_is_removed(bool remove)
    {
        await using var fixture = new Fixture();
        var binding = await fixture.Start();
        fixture.Handler.OnAccess = async () =>
        {
            if (remove) await fixture.Gateway.Query("DELETE FROM trip_members WHERE trip_id=? AND user_id=?", [fixture.Trip, fixture.Owner], default);
            else await fixture.Gateway.Query("UPDATE trip_members SET role='viewer' WHERE trip_id=? AND user_id=?", [fixture.Trip, fixture.Owner], default);
        };
        var result = await fixture.Callback(binding);
        Assert.AreEqual(409, result.Status);
        Assert.AreEqual(1, fixture.Handler.Revocations.Count);
        StringAssert.Contains(fixture.Handler.Revocations[0], "oauth_token=\"access-token\"");
        Assert.AreEqual(0, (await fixture.Gateway.Query(Statement("PendingRevocations"), [], default)).Rows.Count);
        Assert.AreEqual(0, (await fixture.Gateway.Query("SELECT id FROM tripit_state WHERE kind='access'", [], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Near_expiry_exchange_retires_newly_issued_access_when_completion_expires()
    {
        await using var fixture = new Fixture();
        var binding = await fixture.Start();
        fixture.Clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        fixture.Handler.OnAccess = () => { fixture.Clock.Advance(TimeSpan.FromSeconds(2)); return Task.CompletedTask; };
        var result = await fixture.Callback(binding);
        Assert.AreEqual(409, result.Status);
        Assert.AreEqual(1, fixture.Handler.Revocations.Count);
        StringAssert.Contains(fixture.Handler.Revocations[0], "oauth_token=\"access-token\"");
        Assert.AreEqual(0, (await fixture.Gateway.Query(Statement("PendingRevocations"), [], default)).Rows.Count);
        Assert.AreEqual(0, (await fixture.Gateway.Query("SELECT id FROM tripit_state WHERE kind='access'", [], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Revoke_uses_the_exact_credential_atomically_removed_not_a_prior_read()
    {
        await using var fixture = new Fixture();
        await fixture.Authorize();
        fixture.Wrapper.BeforeRevoke = async () =>
        {
            fixture.Handler.Access = "fresh-token";
            await fixture.Authorize();
        };
        var result = await fixture.Revoke();
        Assert.AreEqual(200, result.Status);
        Assert.AreEqual("revoked", result.Body.GetProperty("providerRevocation").GetString());
        Assert.AreEqual(1, fixture.Handler.Revocations.Count);
        StringAssert.Contains(fixture.Handler.Revocations[0], "oauth_token=\"fresh-token\"");
        Assert.IsFalse(fixture.Handler.Revocations[0].Contains("access-token", StringComparison.Ordinal));
        Assert.AreEqual(0, (await fixture.Gateway.Query(Statement("PendingRevocations"), [], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Post_revoke_cleanup_failure_and_provider_failure_leave_independent_protected_retry()
    {
        await using var fixture = new Fixture();
        await fixture.Authorize();
        fixture.Wrapper.FailCleanup = true;
        fixture.Handler.RevokeStatus = HttpStatusCode.ServiceUnavailable;
        var result = await fixture.Revoke();
        Assert.AreEqual(200, result.Status);
        Assert.AreEqual("failed", result.Body.GetProperty("providerRevocation").GetString());
        Assert.AreEqual(1, fixture.Handler.Revocations.Count);
        var pending = (await fixture.Gateway.Query(Statement("PendingRevocations"), [], default)).Rows;
        var all = (await fixture.Gateway.Query("SELECT id,credential_id,deferred,retry_at FROM tripit_revocations", [], default)).Rows;
        Assert.HasCount(1, all, string.Join(";", all.Select(row => row.GetRawText())));
        Assert.HasCount(1, pending);
        Assert.AreNotEqual("access-token", pending[0].Text("token"));
        Assert.AreNotEqual("access-secret", pending[0].Text("secret"));
        Assert.AreEqual(0, (await fixture.Gateway.Query("SELECT id FROM tripit_state WHERE kind='access'", [], default)).Rows.Count);

        fixture.Handler.RevokeStatus = HttpStatusCode.OK;
        await (Task)typeof(TripItService).GetMethod("RetryRevocations", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [fixture.Gateway, fixture.Client, fixture.Options, CancellationToken.None])!;
        Assert.AreEqual(2, fixture.Handler.Revocations.Count);
        StringAssert.Contains(fixture.Handler.Revocations[1], "oauth_token=\"access-token\"");
        Assert.AreEqual(0, (await fixture.Gateway.Query(Statement("PendingRevocations"), [], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Repeated_revoke_retries_pending_owner_work_without_reporting_not_authorized()
    {
        await using var fixture = new Fixture();
        await fixture.Authorize();
        fixture.Handler.RevokeStatus = HttpStatusCode.ServiceUnavailable;
        Assert.AreEqual("failed", (await fixture.Revoke()).Body.GetProperty("providerRevocation").GetString());
        fixture.Handler.RevokeStatus = HttpStatusCode.OK;
        var retry = await fixture.Revoke();
        Assert.AreEqual(200, retry.Status);
        Assert.AreEqual("revoked", retry.Body.GetProperty("providerRevocation").GetString());
        Assert.AreEqual(2, fixture.Handler.Revocations.Count);
        Assert.AreEqual(0, (await fixture.Gateway.Query(Statement("PendingRevocations"), [], default)).Rows.Count);
    }

    [TestMethod]
    public async Task Cosmos_revoke_returns_the_exact_snapshot_and_persists_it_in_the_same_transaction()
    {
        var store = new Store();
        var gateway = new CosmosGateway(store);
        var trip = TokenService.NewId();
        var owner = TokenService.NewId();
        const string now = "2026-12-21T12:00:00Z";
        const string future = "2027-01-01T00:00:00Z";
        store.Seed("member", [trip, owner], new { trip_id = trip, user_id = owner, role = "owner" }, trip);
        await gateway.Query(Statement("SaveState"), ["access", trip, owner, "access", "old-token", "old-secret", future, now, 0, null, null, trip, owner, trip, owner, 0], default);
        await gateway.Query(Statement("SaveState"), ["access", trip, owner, "access", "fresh-token", "fresh-secret", future, now, 0, null, null, trip, owner, trip, owner, 0], default);
        var revoked = (await gateway.Query(Statement("Revoke"), ["generation", "access", trip, owner, now, trip, owner], default)).First!.Value;
        Assert.AreEqual("fresh-token", revoked.Text("token"));
        Assert.AreEqual("fresh-secret", revoked.Text("secret"));
        Assert.IsTrue(revoked.Text("revocation_id").StartsWith("tripit:credential:", StringComparison.Ordinal));
        Assert.AreEqual(0, (await gateway.Query(Statement("State"), ["access"], default)).Rows.Count);
        var pending = (await gateway.Query(Statement("PendingOwnerRevocations"), ["access"], default)).Rows;
        Assert.HasCount(1, pending);
        Assert.AreEqual("fresh-token", pending[0].Text("token"));
        Assert.AreEqual("fresh-secret", pending[0].Text("secret"));
        await gateway.Query(Statement("FinishRevocation"), [pending[0].Text("id")], default);
        Assert.AreEqual(0, (await gateway.Query(Statement("PendingRevocations"), [], default)).Rows.Count);
    }

    [TestMethod]
    [DataRow("", false)]
    [DataRow("result=ok&provider=synthetic", false)]
    [DataRow("""{"Error":[]}""", false)]
    [DataRow("""{"Error":null}""", false)]
    [DataRow("""{"status":"ok"}""", false)]
    [DataRow("""{"Error":{"description":"private-provider-sentinel"}}""", true)]
    [DataRow("""{"Error":[{"description":"private-provider-sentinel"}]}""", true)]
    [DataRow("""{"Error":""", true)]
    public async Task Revocation_rejects_json_error_envelopes_but_allows_empty_and_form_success(string body, bool failure)
    {
        await using var fixture = new Fixture();
        fixture.Handler.RevokeBody = body;
        if (failure)
        {
            var error = await Assert.ThrowsExactlyAsync<TripItException>(() => fixture.Client.Revoke(new("token", "secret"), default));
            Assert.AreEqual(HttpStatusCode.BadGateway, error.Status);
            Assert.IsFalse(error.Message.Contains("private-provider-sentinel", StringComparison.Ordinal));
        }
        else await fixture.Client.Revoke(new("token", "secret"), default);
    }

    private static string Statement(string name) => (string)typeof(TripItClient).Assembly.GetType("Travel.Api.Data.TripItSql")!
        .GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;

    private sealed class Fixture : IAsyncDisposable
    {
        public string Trip { get; } = TokenService.NewId();
        public string Owner { get; } = TokenService.NewId();
        public string Session { get; } = TokenService.NewId();
        public TestClock Clock { get; } = new();
        public TestGateway Gateway { get; } = new();
        public InterceptGateway Wrapper { get; }
        public ProviderHandler Handler { get; } = new();
        public IOptions<TravelOptions> Options { get; } = Microsoft.Extensions.Options.Options.Create(new TravelOptions
        { TripIt = new() { Enabled = true, ConsumerKey = "consumer", ConsumerSecret = "consumer-secret",
            CallbackUrl = "https://travel.test/api/v1/integrations/tripit/callback", TokenProtectionKey = Protection,
            RevocationUrl = "https://api.tripit.com/oauth/revoke" } });
        public TripItClient Client { get; }
        public TripItService Service { get; }
        private readonly ServiceProvider services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();

        public Fixture()
        {
            Wrapper = new(Gateway);
            Client = new(new HttpClient(Handler), Options, Clock);
            Service = new(Wrapper, Client, Options, Clock);
            var now = Http.Stamp(Clock.GetUtcNow());
            var future = Http.Stamp(Clock.GetUtcNow().AddDays(1));
            Gateway.Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,1,?)", [Owner, "Synthetic owner", now], default).GetAwaiter().GetResult();
            Gateway.Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)", [Trip, "synthetic", "Synthetic", now, now], default).GetAwaiter().GetResult();
            Gateway.Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?, 'owner',?)", [Trip, Owner, now], default).GetAwaiter().GetResult();
            Gateway.Query("INSERT INTO sessions(id,user_id,token_hash,csrf_hash,expires_at,created_at) VALUES(?,?,?,?,?,?)",
                [Session, Owner, TokenService.Hash("session"), TokenService.Hash("csrf"), future, now], default).GetAwaiter().GetResult();
        }

        public async Task<(string State, string Cookie)> Start()
        {
            var context = Context();
            context.Items[typeof(Principal)] = new Principal(Owner, Session, TokenService.Hash("csrf"), true);
            var result = await Execute(await Service.Start(Trip, Owner, context, default), context);
            Assert.AreEqual(201, result.Status, result.Body.ToString());
            var authorization = new Uri(result.Body.GetProperty("authorizationUrl").GetString()!);
            var callback = new Uri(Query(authorization.Query, "oauth_callback"));
            var state = Query(callback.Query, "state");
            var cookie = context.Response.Headers.SetCookie.Single(value => value!.StartsWith(TripItRegistration.CookiePrefix, StringComparison.Ordinal))!;
            return (state, cookie.Split(';')[0]);
        }

        public async Task<Result> Callback((string State, string Cookie) binding)
        {
            var context = Context();
            context.Request.Headers.Cookie = binding.Cookie;
            return await Execute(await Service.Callback(binding.State, "request-token", context, default), context);
        }

        public async Task Authorize()
        {
            var result = await Callback(await Start());
            Assert.AreEqual(200, result.Status, result.Body.ToString());
        }

        public async Task<Result> Revoke()
        {
            var context = Context();
            return await Execute(await Service.Revoke(Trip, Owner, default), context);
        }

        private DefaultHttpContext Context() => new() { RequestServices = services };

        private static async Task<Result> Execute(IResult result, HttpContext context)
        {
            context.Response.Body = new MemoryStream();
            await result.ExecuteAsync(context);
            context.Response.Body.Position = 0;
            using var reader = new StreamReader(context.Response.Body);
            return new(context.Response.StatusCode, JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement.Clone());
        }

        private static string Query(string query, string key) =>
            Uri.UnescapeDataString(query.TrimStart('?').Split('&').Single(value => value.StartsWith(key + "=", StringComparison.Ordinal)).Split('=', 2)[1]);

        public ValueTask DisposeAsync() { services.Dispose(); Gateway.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed record Result(int Status, JsonElement Body);

    private sealed class Store : ICosmosStore
    {
        private readonly Dictionary<string, CosmosItem> items = new(StringComparer.Ordinal);
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> Get(string id, CancellationToken token) => Task.FromResult(items.GetValueOrDefault(id));
        public Task<CosmosItem?> GetStrong(string id, CancellationToken token) => Get(id, token);
        public Task<bool> Exists(string id, CancellationToken token) => Task.FromResult(items.ContainsKey(id));
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? tripId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == type && (tripId is null || item.TripId == tripId)).ToArray());
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == "member" &&
                item.Data.TryGetProperty("user_id", out var owner) && owner.GetString() == user).ToArray());
        public void Seed(string type, string[] keys, object data, string? trip = null)
        {
            var id = type + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', keys)))).ToLowerInvariant();
            items[id] = new(id, type, trip, JsonSerializer.SerializeToElement(data), Guid.NewGuid().ToString());
        }
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token)
        {
            if (writes.Any(write => items.TryGetValue(write.Item.Id, out var current) ? current.ETag != write.Item.ETag : write.Item.ETag is not null))
                return Task.FromResult(false);
            foreach (var write in writes)
            {
                if (write.Delete) items.Remove(write.Item.Id);
                else items[write.Item.Id] = write.Item with { ETag = Guid.NewGuid().ToString() };
            }
            return Task.FromResult(true);
        }
    }

    private sealed class InterceptGateway(TestGateway inner) : IWorkerGateway
    {
        public Func<Task>? BeforeRevoke { get; set; }
        public bool FailCleanup { get; set; }
        public async Task<QueryResult> Query(string sql, object?[] parameters, CancellationToken token)
        {
            if (sql == Statement("Revoke") && BeforeRevoke is { } action) { BeforeRevoke = null; await action(); }
            if (sql == Statement("DeleteRequests") && FailCleanup) throw new DataUnavailableException();
            return await inner.Query(sql, parameters, token);
        }
        public Task<bool> Health(CancellationToken token) => inner.Health(token);
        public Task<bool> DocumentExists(string key, CancellationToken token) => inner.DocumentExists(key, token);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => inner.GetDocument(key, token);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => inner.PutDocument(key, content, token);
    }

    private sealed class ProviderHandler : HttpMessageHandler
    {
        public string Access { get; set; } = "access-token";
        public string RevokeBody { get; set; } = "";
        public HttpStatusCode RevokeStatus { get; set; } = HttpStatusCode.OK;
        public Func<Task>? OnAccess { get; set; }
        public List<string> Revocations { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/oauth/request_token") return Text("oauth_token=request-token&oauth_token_secret=request-secret");
            if (path == "/oauth/access_token")
            {
                if (OnAccess is { } action) { OnAccess = null; await action(); }
                return Text("oauth_token=" + Access + "&oauth_token_secret=access-secret");
            }
            if (path == "/oauth/revoke")
            {
                Revocations.Add(request.Headers.Authorization!.ToString());
                return new(RevokeStatus) { Content = new StringContent(RevokeBody, Encoding.UTF8) };
            }
            return new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
