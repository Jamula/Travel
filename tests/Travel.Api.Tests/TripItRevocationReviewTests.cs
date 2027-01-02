using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Travel.Api.Data;

namespace Travel.Api.Tests;

[TestClass]
public sealed class TripItRevocationReviewTests
{
    private const string Key = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private const string Old = "2026-12-21T12:00:00.0000000Z";
    private const string Future = "2027-01-01T00:00:00.0000000Z";

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Replacement_and_ownership_loss_queue_each_protected_credential(bool cosmos, bool remove)
    {
        await using var fixture = new Fixture(cosmos);
        await fixture.SeedAccess("old-token", "old-secret");
        var binding = await fixture.Start();
        fixture.Handler.Access = "new-token";
        var completed = await fixture.Callback(binding);
        Assert.AreEqual(200, completed.Status);
        var pending = (await fixture.Query(Sql("PendingRevocations"), [])).Rows;
        Assert.HasCount(1, pending);
        Assert.AreEqual(fixture.AccessId, pending[0].Text("credential_id"));
        Assert.AreEqual("old-token", fixture.Decrypt(pending[0], "token"));
        Assert.AreEqual("old-secret", fixture.Decrypt(pending[0], "secret"));
        Assert.AreNotEqual("old-token", pending[0].Text("token"));

        if (remove) await fixture.Remove();
        else await fixture.Demote();
        pending = (await fixture.Query(Sql("PendingRevocations"), [])).Rows;
        Assert.HasCount(2, pending);
        CollectionAssert.AreEquivalent(new[] { "old-token", "new-token" }, pending.Select(row => fixture.Decrypt(row, "token")).ToArray());
        Assert.IsTrue(pending.All(row => row.Text("credential_id") == fixture.AccessId));
        Assert.IsNull((await fixture.Query(Sql("State"), [fixture.AccessId])).First);
    }

    [TestMethod]
    [DataRow(false, "after")]
    [DataRow(true, "after")]
    [DataRow(false, "after-cancel")]
    [DataRow(true, "after-cancel")]
    public async Task Ambiguous_complete_committed_before_failure_does_not_revoke_active_access(bool cosmos, string failure)
    {
        await using var fixture = new Fixture(cosmos);
        var binding = await fixture.Start();
        fixture.Gateway.Complete = failure;
        var result = await fixture.Callback(binding);
        Assert.AreEqual(200, result.Status);
        Assert.HasCount(0, fixture.Handler.Revocations);
        Assert.HasCount(0, (await fixture.Query(Sql("PendingRevocations"), [])).Rows);
        Assert.AreEqual("access", (await fixture.Query(Sql("State"), [fixture.AccessId])).First!.Value.Text("kind"));
        Assert.IsTrue(fixture.Gateway.RecoveryTokens.All(value => value != CancellationToken.None && value.CanBeCanceled));
    }

    [TestMethod]
    [DataRow(false, "before")]
    [DataRow(true, "before")]
    [DataRow(false, "cancel")]
    [DataRow(true, "cancel")]
    public async Task Ambiguous_complete_uncommitted_retires_access_with_independent_bounded_token(bool cosmos, string failure)
    {
        await using var fixture = new Fixture(cosmos);
        var binding = await fixture.Start();
        fixture.Gateway.Complete = failure;
        var result = await fixture.Callback(binding);
        Assert.AreEqual(409, result.Status);
        Assert.HasCount(1, fixture.Handler.Revocations);
        Assert.IsTrue(fixture.Handler.Revocations[0].Contains("oauth_token=\"access-token\"", StringComparison.Ordinal));
        Assert.HasCount(0, (await fixture.Query(Sql("PendingRevocations"), [])).Rows);
        Assert.AreEqual("request", (await fixture.Query(Sql("State"), [TokenService.Hash("tripit:request:" + binding.State)])).First!.Value.Text("kind"));
        Assert.IsTrue(fixture.Gateway.RecoveryTokens.All(value => value != CancellationToken.None && value.CanBeCanceled));
        Assert.IsTrue(fixture.Handler.RevocationTokens.All(value => value != CancellationToken.None && value.CanBeCanceled));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Discarded_provider_failure_keeps_protected_retry_and_missing_retry_does_not_recreate_row(bool cosmos)
    {
        await using var fixture = new Fixture(cosmos);
        var binding = await fixture.Start();
        fixture.Gateway.Complete = "before";
        fixture.Handler.Fail = true;
        var result = await fixture.Callback(binding);
        Assert.AreEqual(502, result.Status);
        var rows = (await fixture.Query(Sql("PendingRevocations"), [])).Rows;
        Assert.HasCount(1, rows);
        Assert.AreEqual("access-token", fixture.Decrypt(rows[0], "token"));
        await fixture.Query(Sql("SaveRevocation"), ["missing", fixture.AccessId, "token", "secret", "retry"]);
        Assert.HasCount(1, (await fixture.Query(Sql("PendingRevocations"), [])).Rows);
        fixture.Handler.Fail = false;
        await fixture.Retry();
        Assert.HasCount(0, (await fixture.Query(Sql("PendingRevocations"), [])).Rows);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Ambiguous_complete_unknown_queues_but_does_not_revoke_potentially_active_credential(bool cosmos)
    {
        await using var fixture = new Fixture(cosmos);
        var binding = await fixture.Start();
        fixture.Gateway.Complete = "after";
        fixture.Gateway.FailState = true;
        await Assert.ThrowsExactlyAsync<DataUnavailableException>(() => fixture.Callback(binding));
        Assert.HasCount(0, fixture.Handler.Revocations);
        var rows = (await fixture.Query(Sql("PendingRevocations"), [])).Rows;
        Assert.HasCount(1, rows);
        Assert.AreEqual("access-token", fixture.Decrypt(rows[0], "token"));
        fixture.Gateway.FailState = false;
        await fixture.Retry();
        Assert.HasCount(0, fixture.Handler.Revocations);
        Assert.HasCount(0, (await fixture.Query(Sql("PendingRevocations"), [])).Rows);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Local_only_and_failed_decryption_rows_are_purged(bool cosmos)
    {
        await using var fixture = new Fixture(cosmos);
        fixture.Options.Value.TripIt.RevocationUrl = null;
        await fixture.SeedAccess("old-token", "old-secret");
        await fixture.Demote();
        Assert.HasCount(1, (await fixture.Query(Sql("PendingRevocations"), [])).Rows);
        await fixture.Retry();
        Assert.HasCount(0, (await fixture.Query(Sql("PendingRevocations"), [])).Rows);
        Assert.HasCount(0, fixture.Handler.Revocations);

        fixture.Options.Value.TripIt.RevocationUrl = "https://api.tripit.com/oauth/revoke";
        await fixture.Queue("broken", "broken", "broken", Old);
        await fixture.Retry();
        Assert.HasCount(0, (await fixture.Query(Sql("PendingRevocations"), [])).Rows);
        Assert.HasCount(0, fixture.Handler.Revocations);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Explicit_revoke_revokes_current_snapshot_and_defers_replaced_credential_for_worker(bool cosmos)
    {
        await using var fixture = new Fixture(cosmos);
        await fixture.SeedAccess("old-token", "old-secret");
        fixture.Handler.Access = "fresh-token";
        var binding = await fixture.Start();
        Assert.AreEqual(200, (await fixture.Callback(binding)).Status);
        var revoked = await fixture.Revoke();
        Assert.AreEqual("revoked", revoked.Body.GetProperty("providerRevocation").GetString());
        Assert.HasCount(1, fixture.Handler.Revocations);
        Assert.IsTrue(fixture.Handler.Revocations[0].Contains("oauth_token=\"fresh-token\"", StringComparison.Ordinal));
        Assert.HasCount(0, (await fixture.Query(Sql("PendingRevocations"), [])).Rows);
        var durable = (await fixture.Query(Sql("PendingOwnerRevocations"), [fixture.AccessId])).Rows;
        Assert.HasCount(1, durable);
        Assert.AreEqual("old-token", fixture.Decrypt(durable[0], "token"));
        fixture.Options.Value.TripIt.RevocationUrl = null;
        await fixture.Retry();
        Assert.HasCount(0, (await fixture.Query(Sql("PendingOwnerRevocations"), [fixture.AccessId])).Rows);
    }

    [TestMethod]
    [DataRow("demote", false, 403, "forbidden")]
    [DataRow("revoke", false, 409, "conflict")]
    [DataRow("revoke-after-generation", false, 409, "conflict")]
    [DataRow("replace", true, 409, "conflict")]
    public async Task Draft_pagination_stops_after_another_cosmos_client_changes_access(string change, bool select, int status, string code)
    {
        await using var fixture = new Fixture(true);
        await fixture.SeedDraftAccess();
        fixture.Handler.BeforeObjectPage = () => fixture.ChangeDraftAccess(change);
        var result = await fixture.ReadDraft(select);
        Assert.AreEqual(status, result.Status);
        Assert.AreEqual(code, result.Body.GetProperty("error").GetProperty("code").GetString());
        Assert.IsFalse(result.Body.TryGetProperty("items", out _));
        Assert.IsFalse(result.Body.TryGetProperty("draft", out _));
        Assert.AreEqual(1, fixture.Handler.ObjectPages);
        Assert.IsFalse(fixture.HasStoredDraft);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Draft_save_rejects_a_credential_replaced_after_the_final_access_check(bool cosmos)
    {
        await using var fixture = new Fixture(cosmos);
        await fixture.SeedAccess("synthetic-access", "synthetic-secret");
        fixture.Gateway.BeforeSaveDraft = () => fixture.SeedAccess("synthetic-new-access", "synthetic-new-secret");
        var result = await fixture.ReadDraft(true);
        Assert.AreEqual(409, result.Status);
        Assert.IsFalse(result.Body.TryGetProperty("draft", out _));
        Assert.AreEqual(0, (await fixture.Query(Sql("Draft"), [fixture.Trip, fixture.Owner, "100"])).Rows.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Failed_retries_rotate_so_fresh_rows_are_not_starved_by_oldest_twenty_five(bool cosmos)
    {
        await using var fixture = new Fixture(cosmos);
        for (var index = 0; index < 25; index++) await fixture.Queue($"old-{index:00}", $"old-{index:00}", $"secret-{index:00}", Old);
        fixture.Handler.Fail = true;
        await fixture.Retry();
        Assert.HasCount(25, fixture.Handler.Revocations);
        var rows = (await fixture.Query(Sql("PendingRevocations"), [])).Rows;
        Assert.HasCount(25, rows);
        Assert.IsTrue(rows.All(row => row.Number("attempts") == 1 && row.OptionalText("retry_at") is not null));

        await fixture.Queue("new", "new-token", "new-secret", Old);
        fixture.Handler.Fail = false;
        await fixture.Retry();
        Assert.HasCount(50, fixture.Handler.Revocations);
        Assert.IsTrue(fixture.Handler.Revocations[25].Contains("oauth_token=\"new-token\"", StringComparison.Ordinal));
        Assert.IsFalse((await fixture.Query(Sql("PendingRevocations"), [])).Rows.Any(row => row.Text("id") == "new"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Hosted_retry_backoff_skips_due_failures_without_blocking_fresh_rows(bool cosmos)
    {
        await using var fixture = new Fixture(cosmos);
        await fixture.Queue("old", "old", "secret", Old);
        fixture.Handler.Fail = true;
        await fixture.Retry();
        await fixture.Queue("new", "new-token", "new-secret", Old);
        fixture.Handler.Fail = false;
        await fixture.Retry(true);
        Assert.HasCount(2, fixture.Handler.Revocations);
        Assert.IsTrue(fixture.Handler.Revocations[1].Contains("oauth_token=\"new-token\"", StringComparison.Ordinal));
        var pending = (await fixture.Query(Sql("PendingRevocations"), [])).Rows;
        Assert.HasCount(1, pending);
        Assert.AreEqual("old", pending[0].Text("id"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Revocation_retries_are_bounded_and_terminal_failures_are_purged(bool cosmos)
    {
        await using var fixture = new Fixture(cosmos);
        await fixture.Queue("bounded", "bounded-token", "bounded-secret", Old);
        fixture.Handler.Fail = true;
        for (var attempt = 0; attempt < 6; attempt++) await fixture.Retry();
        Assert.HasCount(5, fixture.Handler.Revocations);
        Assert.HasCount(0, (await fixture.Query(Sql("PendingOwnerRevocations"), ["*"])).Rows);
        await fixture.Queue("terminal", "terminal-token", "terminal-secret", Old);
        fixture.Handler.Terminal = true;
        await fixture.Retry();
        Assert.HasCount(6, fixture.Handler.Revocations);
        Assert.HasCount(0, (await fixture.Query(Sql("PendingOwnerRevocations"), ["*"])).Rows);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Pending_revocation_claim_blocks_reissuing_the_same_credential(bool cosmos)
    {
        await using var fixture = new Fixture(cosmos);
        var initial = await fixture.Start();
        Assert.AreEqual(200, (await fixture.Callback(initial)).Status);
        fixture.Handler.Fail = true;
        await fixture.Revoke();
        Assert.HasCount(1, (await fixture.Query(Sql("PendingOwnerRevocations"), [fixture.AccessId])).Rows);
        fixture.Handler.Fail = false;
        var binding = await fixture.Start();
        var result = await fixture.Callback(binding);
        Assert.AreEqual(409, result.Status);
        Assert.HasCount(0, (await fixture.Query(Sql("PendingOwnerRevocations"), [fixture.AccessId])).Rows);
    }

    private static string Sql(string name) => (string)typeof(TripItClient).Assembly.GetType("Travel.Api.Data.TripItSql")!
        .GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;

    private sealed class Fixture : IAsyncDisposable
    {
        public string Trip { get; } = TokenService.NewId();
        public string Owner { get; } = TokenService.NewId();
        public string Other { get; } = TokenService.NewId();
        public string Session { get; } = TokenService.NewId();
        public string AccessId => TokenService.Hash("tripit:access:" + Trip + "\0" + Owner);
        public IOptions<TravelOptions> Options { get; } = Microsoft.Extensions.Options.Options.Create(new TravelOptions
        { TripIt = new() { Enabled = true, ConsumerKey = "consumer", ConsumerSecret = "consumer-secret", CallbackUrl = "https://travel.test/callback",
            TokenProtectionKey = Key, RevocationUrl = "https://api.tripit.com/oauth/revoke" } });
        public Provider Handler { get; } = new();
        public Intercept Gateway { get; }
        public TripItClient Client { get; }
        private readonly TestGateway? sqlite;
        private readonly Store? store;
        private readonly ServiceProvider services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        private readonly TripItService service;

        public Fixture(bool cosmos)
        {
            if (cosmos) store = new();
            else sqlite = new();
            Gateway = new(cosmos ? new CosmosGateway(store!) : sqlite!);
            Client = new(new HttpClient(Handler), Options, new TestClock());
            service = new(Gateway, Client, Options, new TestClock());
            if (cosmos)
            {
                store!.Seed("user", [Owner], new { id = Owner }, null);
                store.Seed("member", [Trip, Owner], new { trip_id = Trip, user_id = Owner, role = "owner" }, Trip);
                store.Seed("member", [Trip, Other], new { trip_id = Trip, user_id = Other, role = "owner" }, Trip);
                store.Seed("session", [Session], new { id = Session, user_id = Owner, expires_at = Future }, null);
            }
            else
            {
                Query("INSERT INTO users(id,display_name,is_owner,created_at) VALUES(?,?,1,?)", [Owner, "Synthetic owner", Old]).GetAwaiter().GetResult();
                Query("INSERT INTO trips(id,slug,title,created_at,updated_at) VALUES(?,?,?,?,?)", [Trip, "synthetic", "Synthetic", Old, Old]).GetAwaiter().GetResult();
                Query("INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(?,?, 'owner',?)", [Trip, Owner, Old]).GetAwaiter().GetResult();
                Query("INSERT INTO sessions(id,user_id,token_hash,csrf_hash,expires_at,created_at) VALUES(?,?,?,?,?,?)",
                    [Session, Owner, TokenService.Hash("session"), TokenService.Hash("csrf"), Future, Old]).GetAwaiter().GetResult();
            }
        }

        public Task<QueryResult> Query(string sql, object?[] args) => Gateway.Inner.Query(sql, args, default);
        public async Task SeedAccess(string token, string secret, IWorkerGateway? writer = null) =>
            Assert.HasCount(1, (await (writer ?? Gateway.Inner).Query(Sql("SaveState"),
                [AccessId, Trip, Owner, "access", Encrypt(token, "token"), Encrypt(secret, "secret"), Future, Old, 0, null, null, Trip, Owner, Trip, Owner, 0], default)).Rows);
        public async Task SeedDraftAccess()
        {
            store!.Seed("tripit-generation", [Trip, Owner], new { generation = 0 }, Trip);
            await SeedAccess("synthetic-access", "synthetic-secret");
        }
        public async Task<Result> ReadDraft(bool select) =>
            await Execute(select ? await service.Select(Trip, Owner, "100", default) :
                await service.Preview(Trip, Owner, "100", default), Context());
        public bool HasStoredDraft => store!.Snapshot().Values.Any(item => item.Type == "tripit-draft");
        public async Task ChangeDraftAccess(string change)
        {
            if (change == "revoke-after-generation")
            {
                Gateway.AfterGeneration = () => ChangeDraftAccess("revoke");
                return;
            }
            var backing = store!;
            var before = backing.Snapshot();
            var writer = new CosmosGateway(backing);
            if (change == "replace") await SeedAccess("synthetic-new-access", "synthetic-new-secret", writer);
            else
            {
                var result = change == "demote"
                    ? await writer.Query(SqlOther("ChangeMember"), [TokenService.NewId(), Owner, Trip, Owner, "viewer", Old, Trip, Other, Trip, Other, "viewer", Trip, Owner, Trip], default)
                    : await writer.Query(Sql("Revoke"), [TokenService.NewId(), AccessId, Trip, Owner, Old, Trip, Owner], default);
                Assert.HasCount(1, result.Rows);
            }
            backing.StalePointReads = before;
        }
        public async Task<(string State, string Cookie)> Start()
        {
            var context = Context();
            context.Items[typeof(Principal)] = new Principal(Owner, Session, TokenService.Hash("csrf"), true);
            var result = await Execute(await service.Start(Trip, Owner, context, default), context);
            Assert.AreEqual(201, result.Status);
            var url = new Uri(result.Body.GetProperty("authorizationUrl").GetString()!);
            var callback = new Uri(Uri.UnescapeDataString(url.Query.Split("oauth_callback=", 2)[1]));
            var state = callback.Query.Split("state=", 2)[1];
            return (state, context.Response.Headers.SetCookie.Single()!.Split(';')[0]);
        }
        public async Task<Result> Callback((string State, string Cookie) binding)
        {
            var context = Context();
            context.Request.Headers.Cookie = binding.Cookie;
            return await Execute(await service.Callback(binding.State, "request-token", context, Gateway.Cancel?.Token ?? default), context);
        }
        public async Task<Result> Revoke()
        {
            var context = Context();
            return await Execute(await service.Revoke(Trip, Owner, default), context);
        }
        public async Task Demote()
        {
            if (store is not null) await Query(SqlOther("ChangeMember"), [TokenService.NewId(), Owner, Trip, Owner, "viewer", Old, Trip, Other, Trip, Other, "viewer", Trip, Owner, Trip]);
            else await Query("UPDATE trip_members SET role='viewer' WHERE trip_id=? AND user_id=?", [Trip, Owner]);
        }
        public async Task Remove()
        {
            if (store is not null) await Query(SqlOther("RemoveMember"), [TokenService.NewId(), Owner, Trip, Owner, Old, Trip, Other, Trip, Other, Trip, Owner, Trip]);
            else await Query("DELETE FROM trip_members WHERE trip_id=? AND user_id=?", [Trip, Owner]);
        }
        public async Task Queue(string id, string token, string secret, string created)
        {
            var encrypted = token == "broken" ? token : Encrypt(token, "token");
            var encryptedSecret = secret == "broken" ? secret : Encrypt(secret, "secret");
            await Query(Sql("SaveRevocation"), [id, AccessId, encrypted, encryptedSecret, created]);
        }
        public Task Retry(bool hosted = false) => (Task)typeof(TripItService)
            .GetMethod(hosted ? "RetryRevocationsWithBackoff" : "RetryRevocations", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, hosted ? [Gateway, Client, Options, CancellationToken.None, true] : [Gateway, Client, Options, CancellationToken.None])!;
        public string Decrypt(JsonElement row, string field) => (string)Protection("Decrypt").Invoke(null, [Key, row.Text(field), AccessId + ":" + field])!;
        private string Encrypt(string value, string field) => (string)Protection("Encrypt").Invoke(null, [Key, value, AccessId + ":" + field])!;
        private static MethodInfo Protection(string name) => typeof(TripItClient).Assembly.GetType("Travel.Api.TripItProtection")!
            .GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;
        private static string SqlOther(string name) => (string)typeof(Sql).GetField(name, BindingFlags.Static | BindingFlags.Public)!.GetRawConstantValue()!;
        private DefaultHttpContext Context() => new() { RequestServices = services };
        private static async Task<Result> Execute(IResult result, HttpContext context)
        {
            context.Response.Body = new MemoryStream();
            await result.ExecuteAsync(context);
            context.Response.Body.Position = 0;
            using var reader = new StreamReader(context.Response.Body);
            return new(context.Response.StatusCode, JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement.Clone());
        }
        public ValueTask DisposeAsync() { sqlite?.Dispose(); services.Dispose(); Gateway.Cancel.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed record Result(int Status, JsonElement Body);

    private sealed class Intercept(IWorkerGateway inner) : IWorkerGateway
    {
        public IWorkerGateway Inner => inner;
        public string? Complete { get; set; }
        public bool FailState { get; set; }
        public Func<Task>? AfterGeneration { get; set; }
        public Func<Task>? BeforeSaveDraft { get; set; }
        private bool completeAttempted;
        public CancellationTokenSource Cancel { get; } = new();
        public List<CancellationToken> RecoveryTokens { get; } = [];
        public async Task<QueryResult> Query(string sql, object?[] args, CancellationToken token)
        {
            if (sql == Sql("Complete") && Complete is { } failure)
            {
                Complete = null;
                completeAttempted = true;
                if (failure is "after" or "after-cancel") await inner.Query(sql, args, token);
                if (failure is "cancel" or "after-cancel")
                {
                    Cancel.Cancel();
                    throw new OperationCanceledException(Cancel.Token);
                }
                throw new DataUnavailableException();
            }
            if (sql == Sql("State") && FailState && completeAttempted) throw new DataUnavailableException();
            if (sql != Sql("Complete") && token.CanBeCanceled) RecoveryTokens.Add(token);
            if (BeforeSaveDraft is { } before && sql == Sql("SaveDraft"))
            {
                BeforeSaveDraft = null;
                await before();
            }
            var result = await inner.Query(sql, args, token);
            if (AfterGeneration is { } after && sql == Sql("Generation"))
            {
                AfterGeneration = null;
                await after();
            }
            return result;
        }
        public Task<bool> Health(CancellationToken token) => inner.Health(token);
        public Task<bool> DocumentExists(string key, CancellationToken token) => inner.DocumentExists(key, token);
        public Task<byte[]?> GetDocument(string key, CancellationToken token) => inner.GetDocument(key, token);
        public Task PutDocument(string key, byte[] content, CancellationToken token) => inner.PutDocument(key, content, token);
    }

    private sealed class Provider : HttpMessageHandler
    {
        public string Access { get; set; } = "access-token";
        public bool Fail { get; set; }
        public bool Terminal { get; set; }
        public int ObjectPages { get; private set; }
        public Func<Task>? BeforeObjectPage { get; set; }
        public List<string> Revocations { get; } = [];
        public List<CancellationToken> RevocationTokens { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/oauth/request_token") return Text("oauth_token=request-token&oauth_token_secret=request-secret");
            if (path == "/oauth/access_token") return Text("oauth_token=" + Access + "&oauth_token_secret=access-secret");
            if (path == "/oauth/revoke")
            {
                Revocations.Add(request.Headers.Authorization!.ToString());
                RevocationTokens.Add(token);
                return new HttpResponseMessage(Terminal ? HttpStatusCode.Forbidden : Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new StringContent("") };
            }
            if (path.StartsWith("/v1/get/trip/", StringComparison.Ordinal))
                return Text("""{"Trip":{"id":"100","display_name":"Synthetic trip"}}""");
            if (path.StartsWith("/v1/list/object/", StringComparison.Ordinal))
            {
                ObjectPages++;
                if (ObjectPages == 1 && BeforeObjectPage is { } action) await action();
                return Text("""{"max_page":2,"NoteObject":{"id":"110","trip_id":"100"}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    }

    private sealed class Store : ICosmosStore
    {
        private readonly Dictionary<string, CosmosItem> items = new(StringComparer.Ordinal);
        public IReadOnlyDictionary<string, CosmosItem>? StalePointReads { get; set; }
        public IReadOnlyDictionary<string, CosmosItem> Snapshot() => new Dictionary<string, CosmosItem>(items, StringComparer.Ordinal);
        public Task<bool> Health(CancellationToken token) => Task.FromResult(true);
        public Task<CosmosItem?> Get(string id, CancellationToken token) =>
            Task.FromResult((StalePointReads ?? items).GetValueOrDefault(id));
        public Task<CosmosItem?> GetStrong(string id, CancellationToken token) => Task.FromResult(items.GetValueOrDefault(id));
        public Task<bool> Exists(string id, CancellationToken token) => Task.FromResult(items.ContainsKey(id));
        public Task<IReadOnlyList<CosmosItem>> List(string type, string? trip, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == type && (trip is null || item.TripId == trip)).ToArray());
        public Task<IReadOnlyList<CosmosItem>> Memberships(string user, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<CosmosItem>>(items.Values.Where(item => item.Type == "member" && item.Data.Text("user_id") == user).ToArray());
        public void Seed(string type, string[] keys, object data, string? trip)
        {
            var id = type + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', keys)))).ToLowerInvariant();
            items[id] = new(id, type, trip, JsonSerializer.SerializeToElement(data), Guid.NewGuid().ToString());
        }
        public Task<bool> Commit(IReadOnlyList<CosmosWrite> writes, CancellationToken token)
        {
            if (writes.Any(write => items.TryGetValue(write.Item.Id, out var current) ? current.ETag != write.Item.ETag : write.Item.ETag is not null))
                return Task.FromResult(false);
            foreach (var write in writes)
                if (write.Delete) items.Remove(write.Item.Id);
                else items[write.Item.Id] = write.Item with { ETag = Guid.NewGuid().ToString() };
            return Task.FromResult(true);
        }
    }
}
